import { describe, expect, it } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  activityExchangeJournalPreviewEndpoint,
  activityExchangeRegisterExportEndpoint,
  activityExchangeRollForwardEndpoint,
  activityExchangeStageExportEndpoint,
  activityExchangeStageUploadEndpoint,
  holdingsMigrationStagesEndpoint
} from "@/lib/workstation-endpoints";
import { activityProfile, activityRow, activityStage, journalPreview, rollForwardReport, snapshot } from "@/screens/portfolio-account-activity.fixtures";
import {
  EMPTY_ACTIVITY_PROFILE_FORM,
  buildActivityStageView,
  buildRollForwardView,
  describeActivityError,
  eligibleSnapshots,
  formToProfile,
  journalEvaluationBlocker,
  profileToForm,
  readActivityUrlState,
  suggestHeaders,
  writeActivityUrlState
} from "@/screens/portfolio-account-activity.view-model";

describe("account-activity endpoints", () => {
  it("builds the server's routes with encoded identifiers and exactly one activity source", () => {
    expect(activityExchangeStageUploadEndpoint("custodian-monthly", "dec 1.csv")).toBe("/api/portfolio/activity-exchange/stages?profileId=custodian-monthly&fileName=dec+1.csv");
    expect(activityExchangeStageExportEndpoint("s1", "rejections")).toBe("/api/portfolio/activity-exchange/stages/s1/rejections.csv");
    expect(activityExchangeStageExportEndpoint("s1", "xlsx")).toBe("/api/portfolio/activity-exchange/stages/s1/activity.xlsx");
    expect(activityExchangeRegisterExportEndpoint("custodian", "A/1", "csv")).toBe("/api/portfolio/activity-exchange/registers/activity.csv?sourceSystem=custodian&accountId=A%2F1");
    expect(activityExchangeJournalPreviewEndpoint("s1", 4, { fundProfileId: "fund", ledgerBookId: "book" }))
      .toBe("/api/portfolio/activity-exchange/stages/s1/rows/4/journal-preview?fundProfileId=fund&ledgerBookId=book");
    expect(activityExchangeRollForwardEndpoint({ openingStageId: "o", closingStageId: "c", cashDateBasis: "SettlementDate", activitySourceSystem: "custodian" }))
      .toBe("/api/portfolio/activity-exchange/roll-forwards?openingStageId=o&closingStageId=c&cashDateBasis=SettlementDate&activitySourceSystem=custodian");
    expect(holdingsMigrationStagesEndpoint(100)).toBe("/api/portfolio/holdings-migrations/stages?limit=100");
  });
});

describe("mapping profile form", () => {
  it("round-trips a saved profile and leaves the cash sign unstated until the operator chooses", () => {
    const { profile } = activityProfile();
    expect(formToProfile(profileToForm(profile))).toEqual({ profile });
    const blank = formToProfile({ ...EMPTY_ACTIVITY_PROFILE_FORM, profileId: "p" });
    expect("profile" in blank && blank.profile.cashSign).toBeNull();
  });

  it("drops blank mappings and refuses malformed or repeated activity-code lines", () => {
    const form = { ...EMPTY_ACTIVITY_PROFILE_FORM, profileId: " p ", columns: { currency: " Ccy ", fees: " " }, activityCodes: "A=B = buy\n\n" };
    const result = formToProfile(form);
    expect(result).toMatchObject({ profile: { profileId: "p", columns: { currency: "Ccy" }, activityTypeValues: { "A=B": "buy" } } });
    expect(formToProfile({ ...form, activityCodes: "BOT" })).toEqual({ error: 'Write "BOT" as: source code = activity type.' });
    expect(formToProfile({ ...form, activityCodes: "BOT = buy\nBOT = sell" })).toEqual({ error: 'Source code "BOT" is listed twice.' });
  });

  it("suggests header names from the first line only", () => {
    expect(suggestHeaders('\uFEFFArt;"Depot; Nr";Art\r\nKAUF;1;2', ";")).toEqual(["Art", "Depot; Nr"]);
  });
});

describe("stage review", () => {
  it("counts rows by what retention would do and keeps unknown values unknown", () => {
    const view = buildActivityStageView(activityStage());
    expect(view).toMatchObject({ newRows: 2, corrections: 0, retainable: 2, excluded: 1, excludedLabel: "1 rejected, 0 duplicate, 0 conflicting, 0 stale" });
    expect(view.rows[0]).toMatchObject({ feesLabel: "Unknown", settlementDateLabel: "Unknown", netCashLabel: "-105.00 USD" });
    expect(view.rows[1]).toMatchObject({ quantityLabel: "n/a", netCashLabel: "+1,000.00 USD" });
    expect(view.currencies[0].feesLabel).toBe("0.00 USD known (1 row unknown)");
  });

  it("separates conflicts and stale rows from retainable ones", () => {
    const view = buildActivityStageView(activityStage({
      rows: [activityRow({ classification: "Conflict" }), activityRow({ classification: "Stale" }), activityRow({ classification: "Unchanged" }),
        activityRow({ classification: "Unchanged", supersedesContentHash: "x" }), activityRow({ classification: "Revision" })]
    }));
    expect(view).toMatchObject({ retainable: 2, excluded: 2, corrections: 1, acknowledged: 1, unchanged: 1 });
  });
});

describe("corporate actions", () => {
  it("shows the signed change and ratio, and never reads absent cash as unknown", () => {
    const split = activityRow({ activityType: "CorporateAction", quantity: -67, grossAmount: null, netCashAmount: null, splitFrom: 3, splitTo: 1 });
    const cash = activityRow({ activityType: "CorporateAction", quantity: null, grossAmount: null, netCashAmount: 3.33 });
    const view = buildActivityStageView(activityStage({ rows: [split, cash, activityRow({ classification: "Cancelled" })] }));
    expect(view.rows[0]).toMatchObject({ typeLabel: "Corporate action", quantityLabel: "-67 (3 to 1)", grossLabel: "n/a", feesLabel: "n/a", netCashLabel: "n/a" });
    expect(view.rows[1]).toMatchObject({ quantityLabel: "n/a", netCashLabel: "+3.33 USD" });
    expect(view).toMatchObject({ excluded: 1, excludedLabel: "0 rejected, 0 duplicate, 0 conflicting, 0 stale, 1 retained as cancelled" });
  });
});

describe("roll-forward", () => {
  it("counts an unexplained ratio as a line the activity does not explain, and labels merged identifiers", () => {
    const report = rollForwardReport({ cash: [], corporateActions: [{
      instrumentKey: "k", sourceTransactionId: "S", tradeDate: "2026-12-05", unitsBefore: 100, splitFrom: 1, splitTo: 4, statedChange: 330, ratioChange: 300, status: "Break", note: null
    }] });
    report.instruments[0].sourceKeys = ["ISIN:X:USD", "TICKER:AAPL:USD"];
    const view = buildRollForwardView(report);
    expect(view.summary).toBe("1 line the supplied activity does not explain.");
    expect(view.instruments[0].label).toBe("ISIN:X:USD, TICKER:AAPL:USD");
  });

  it("offers only ready snapshots of the same account, oldest first", () => {
    const closing = snapshot({ stageId: "later", asOfDate: "2026-12-09" });
    expect(eligibleSnapshots([closing, snapshot(), snapshot({ status: "Blocked" }), snapshot({ accountId: "OTHER" })], "ACCT-001").map((s) => s.asOfDate))
      .toEqual(["2026-11-30", "2026-12-09"]);
  });

  it("never shows a missing balance as zero or a tiny break as none", () => {
    const view = buildRollForwardView(rollForwardReport());
    expect(view.summary).toBe("1 line the supplied activity does not explain; 1 line that cannot be compared.");
    expect(view.cash[1]).toMatchObject({ openingLabel: "Unknown", differenceLabel: "Not computed", status: { label: "Not comparable" } });
    const report = rollForwardReport();
    report.cash[0].difference = 0.00000001;
    expect(buildRollForwardView(report).cash[0].differenceLabel).toBe("+0.00000001 USD");
  });
});

describe("journal evaluation", () => {
  it("is open only for a new, balanced row of a current, unretained stage", () => {
    const row = activityRow({ journalPreview: journalPreview() });
    expect(journalEvaluationBlocker(row, "Open")).toBeNull();
    expect(journalEvaluationBlocker(row, "Retained")).toMatch(/before retention/);
    // The server clears the lines and states a reason for every row that is not new.
    const cleared = journalPreview({ journalLines: [], reviewReason: "Already retained." });
    expect(journalEvaluationBlocker({ ...row, classification: "Unchanged", journalPreview: cleared }, "Open")).toMatch(/already retained/);
    expect(journalEvaluationBlocker({ ...row, classification: "Revision", journalPreview: cleared }, "Open")).toMatch(/Only a new transaction/);
    expect(journalEvaluationBlocker({ ...row, journalPreview: journalPreview({ reviewReason: "x" }) }, "Open")).toMatch(/Resolve/);
  });
});

describe("errors and URL state", () => {
  it("shows the server's reason and names the permission that is missing", () => {
    expect(describeActivityError(new ApiError({ path: "/p", status: 400, detail: "State the net cash sign convention." }), "saveProfile"))
      .toMatchObject({ kind: "validation", detail: "State the net cash sign convention." });
    expect(describeActivityError(new ApiError({ path: "/p", status: 403 }), "retain").detail).toMatch(/Manage fund structure.*signed-in operator/);
    expect(describeActivityError(new ApiError({ path: "/s", status: 404 }), "stages").detail).toMatch(/host does not offer/);
    expect(describeActivityError(new ApiError({ path: "/s/1", status: 404 }), "loadStage").detail).toMatch(/no retained record with that id/);
    expect(describeActivityError(new Error("offline"), "stage")).toMatchObject({ kind: "unavailable", detail: "offline" });
  });

  it("restores read parameters and ignores values it does not know", () => {
    const search = writeActivityUrlState(new URLSearchParams("keep=1"), { stageId: "s", cashDateBasis: "TradeDate", activitySource: "register" });
    expect(search.get("keep")).toBe("1");
    expect(readActivityUrlState(search)).toMatchObject({ stageId: "s", cashDateBasis: "TradeDate", activitySource: "register", openingStageId: null });
    expect(readActivityUrlState(new URLSearchParams("cashDateBasis=Guess&identityBasis=Guess"))).toMatchObject({ cashDateBasis: null, identityBasis: null });
    expect(readActivityUrlState(new URLSearchParams("identityBasis=SecurityMasterAsOf")).identityBasis).toBe("SecurityMasterAsOf");
  });
});
