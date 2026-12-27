import { describe, expect, it } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  holdingsMigrationProfileEndpoint,
  holdingsMigrationReconciliationEndpoint,
  holdingsMigrationRunHoldingsExportEndpoint,
  holdingsMigrationStageAcceptEndpoint,
  holdingsMigrationStageHoldingsExportEndpoint,
  holdingsMigrationStageRejectionsCsvEndpoint,
  holdingsMigrationStageUploadEndpoint,
  portfolioImportRunEndpoint
} from "@/lib/workstation-endpoints";
import {
  buildAcceptRequest,
  buildProfileView,
  buildReconciliationView,
  buildRunView,
  buildStageView,
  describeHoldingsMigrationError,
  formatAsOfDate,
  isGuid,
  readHoldingsMigrationUrlState,
  validateAcceptForm,
  validateHoldingsFile,
  validateProfileId,
  validateReconciliationDestination,
  writeHoldingsMigrationUrlState
} from "@/screens/portfolio-holdings-migration.view-model";
import { ACCOUNT_ID, BOOK_ID, PERIOD_ID, RUN_ID, profileRecord, reportFixture, runFixture, stageFixture } from "@/screens/portfolio-holdings-migration.fixtures";

describe("holdings migration endpoints", () => {
  it("builds encoded routes and queries", () => {
    expect(holdingsMigrationProfileEndpoint("legacy-pms")).toBe("/api/portfolio/holdings-migrations/profiles/legacy-pms");
    expect(holdingsMigrationProfileEndpoint("legacy-pms", 2)).toBe("/api/portfolio/holdings-migrations/profiles/legacy-pms?revision=2");
    expect(holdingsMigrationStageUploadEndpoint("legacy-pms", "my file.csv")).toBe("/api/portfolio/holdings-migrations/stages?profileId=legacy-pms&fileName=my+file.csv");
    expect(holdingsMigrationStageRejectionsCsvEndpoint("s/1")).toBe("/api/portfolio/holdings-migrations/stages/s%2F1/rejections.csv");
    expect(holdingsMigrationStageHoldingsExportEndpoint("s1", "xlsx")).toBe("/api/portfolio/holdings-migrations/stages/s1/holdings.xlsx");
    expect(holdingsMigrationStageAcceptEndpoint("s1")).toBe("/api/portfolio/holdings-migrations/stages/s1/accept");
    expect(holdingsMigrationReconciliationEndpoint({ sourceStageId: "s1", destinationRunId: RUN_ID }))
      .toBe(`/api/portfolio/holdings-migrations/reconciliations?sourceStageId=s1&destinationRunId=${RUN_ID}`);
    expect(holdingsMigrationRunHoldingsExportEndpoint(RUN_ID, "csv")).toBe(`/api/portfolio/holdings-migrations/runs/${RUN_ID}/holdings.csv`);
    expect(portfolioImportRunEndpoint(RUN_ID)).toBe(`/api/portfolio/import-runs/${RUN_ID}`);
  });

  it("refuses blank identifiers", () => {
    expect(() => holdingsMigrationStageUploadEndpoint(" ", "a.csv")).toThrow(/profileId is required/);
    expect(() => holdingsMigrationReconciliationEndpoint({ sourceStageId: "" })).toThrow(/sourceStageId is required/);
  });
});

describe("describeHoldingsMigrationError", () => {
  const apiError = (status: number, detail?: string) => new ApiError({ path: "/x", status, detail });

  it("maps each status to an explicit state and keeps server problem detail", () => {
    expect(describeHoldingsMigrationError(apiError(403), "accept")).toMatchObject({ kind: "forbidden", title: "Permission required" });
    expect(describeHoldingsMigrationError(apiError(403), "accept").detail).toMatch(/human operator/);
    expect(describeHoldingsMigrationError(apiError(400, "Profile id must be 1-64 lowercase letters."), "profile"))
      .toMatchObject({ kind: "validation", detail: "Profile id must be 1-64 lowercase letters." });
    expect(describeHoldingsMigrationError(apiError(422, "The retained stage failed its content-hash check."), "loadStage"))
      .toMatchObject({ kind: "validation", detail: "The retained stage failed its content-hash check." });
    expect(describeHoldingsMigrationError(apiError(409, "Mapping profile legacy-pms changed."), "accept"))
      .toMatchObject({ kind: "conflict", detail: "Mapping profile legacy-pms changed." });
    expect(describeHoldingsMigrationError(apiError(404), "profile")).toMatchObject({ kind: "notFound", title: "Mapping profile not found" });
    expect(describeHoldingsMigrationError(new TypeError("Failed to fetch"), "stage")).toMatchObject({ kind: "unavailable", detail: "Failed to fetch" });
  });
});

describe("input validation", () => {
  it("validates profile ids, files and GUIDs", () => {
    expect(validateProfileId("meridian-holdings-snapshot-v1")).toBeNull();
    expect(validateProfileId("Legacy PMS")).toMatch(/lowercase/);
    expect(validateProfileId("  ")).toMatch(/Enter/);
    expect(validateHoldingsFile(null)).toMatch(/Choose/);
    expect(validateHoldingsFile({ name: "a.csv", size: 0 })).toMatch(/empty/);
    expect(validateHoldingsFile({ name: "a.csv", size: 16 * 1024 * 1024 + 1 })).toMatch(/limited to 16,777,216 bytes/);
    expect(validateHoldingsFile({ name: "a.csv", size: 10 })).toBeNull();
    expect(isGuid(ACCOUNT_ID)).toBe(true);
    expect(isGuid("00000000-0000-0000-0000-000000000000")).toBe(false);
    expect(isGuid("acct-1")).toBe(false);
  });

  it("requires explicit account, book and period and refuses opening balances when blocked", () => {
    const blocked = stageFixture({ openingBalanceBlockers: ["No cash balance was supplied."] });
    expect(validateAcceptForm({ financialAccountId: "", ledgerBookId: "x", periodId: PERIOD_ID, prepareOpeningBalances: true }, blocked))
      .toEqual({
        financialAccountId: expect.stringMatching(/financial account/),
        ledgerBookId: expect.stringMatching(/ledger book/),
        prepareOpeningBalances: expect.stringMatching(/cannot prepare opening balances/)
      });
    expect(validateAcceptForm({ financialAccountId: ACCOUNT_ID, ledgerBookId: BOOK_ID, periodId: PERIOD_ID, prepareOpeningBalances: true }, stageFixture())).toEqual({});
  });

  it("binds the accept command to the reviewed stage hash and the generated run id", () => {
    const request = buildAcceptRequest({ financialAccountId: ` ${ACCOUNT_ID} `, ledgerBookId: BOOK_ID, periodId: PERIOD_ID, prepareOpeningBalances: false }, stageFixture(), RUN_ID);
    expect(request).toEqual({
      runId: RUN_ID, expectedStageHash: "f00dbabe0123456789", financialAccountId: ACCOUNT_ID, ledgerBookId: BOOK_ID, periodId: PERIOD_ID,
      prepareOpeningBalances: false, subscribeTrades: false, subscribeDepth: false, createWatchlist: false
    });
  });

  it("validates reconciliation destinations", () => {
    expect(validateReconciliationDestination("stage", "", "s1")).toMatch(/stage id/);
    expect(validateReconciliationDestination("stage", "s1", "s1")).toMatch(/different stage/);
    expect(validateReconciliationDestination("run", "not-a-guid", "s1")).toMatch(/GUIDs/);
    expect(validateReconciliationDestination("run", RUN_ID, "s1")).toBeNull();
  });
});

describe("URL state", () => {
  it("restores only identifiers and drops a malformed run id", () => {
    expect(readHoldingsMigrationUrlState(new URLSearchParams(`profileId=legacy-pms&stageId=s1&runId=${RUN_ID}`)))
      .toEqual({ profileId: "legacy-pms", stageId: "s1", runId: RUN_ID });
    expect(readHoldingsMigrationUrlState(new URLSearchParams("runId=bad")).runId).toBeNull();
    expect(writeHoldingsMigrationUrlState(new URLSearchParams("a=1&runId=x"), { stageId: "s2", runId: null }).toString()).toBe("a=1&stageId=s2");
  });
});

describe("presentation", () => {
  it("formats a calendar as-of date without a time-zone shift", () => {
    expect(formatAsOfDate("2026-03-31")).toBe("Mar 31, 2026");
    expect(formatAsOfDate(null)).toBe("Unknown");
  });

  it("summarizes a profile", () => {
    const view = buildProfileView(profileRecord());
    expect(view).toMatchObject({ revisionLabel: "Revision 3", sourceSystem: "LegacyPMS", isCanonical: false, profileHashLabel: "abcdef012345…" });
    expect(view.columns.map((c) => c.field)).toEqual(["currency", "instrument_id", "quantity"]);
    expect(view.constants).toEqual([{ field: "account_id", value: "ACC-1" }]);
  });

  it("counts rows by disposition and never sums unknown values as zero", () => {
    const view = buildStageView(stageFixture());
    expect(view).toMatchObject({ acceptedRows: 3, rejectedRows: 1, duplicateRows: 1, excludedRows: 2, totalRows: 5, blockingCount: 0, warningCount: 1, canAccept: true, asOfDateLabel: "Mar 31, 2026", accountLabel: "ACC-1" });
    expect(view.currencies[0]).toMatchObject({ cashBalanceLabel: "1,500.25 USD", costBasisLabel: "9,000.00 USD known (1 unknown)", marketValueLabel: "Unknown" });
    expect(view.instruments[1]).toMatchObject({ quantityLabel: "-5", costBasisLabel: "Unknown" });
  });

  it("blocks acceptance for a blocked stage or a stage without one account and date", () => {
    expect(buildStageView(stageFixture({ status: "Blocked" }))).toMatchObject({ canAccept: false, acceptBlockedReason: expect.stringMatching(/blocking diagnostics/) });
    expect(buildStageView(stageFixture({ accountId: null }))).toMatchObject({ canAccept: false, accountLabel: "Unknown" });
  });

  it("describes the run and its opening-balance draft", () => {
    expect(buildRunView(runFixture())).toMatchObject({ runId: RUN_ID, statusLabel: "Succeeded", effectiveDateLabel: "Mar 31, 2026", openingBalancesLabel: expect.stringMatching(/queued for human approval/), plannedSymbolsLabel: "AAPL, MSFT", stageId: "stage-aaaa" });
    expect(buildRunView(runFixture({ request: { ...runFixture().request, prepareOpeningBalances: false }, openingJournalEntryId: null })).openingBalancesLabel).toBe("Not requested");
  });

  it("presents reconciliation breaks without inventing differences", () => {
    const view = buildReconciliationView(reportFixture());
    expect(view).toMatchObject({ statusLabel: "Breaks detected", recordCountsLabel: "Record counts differ", matchedInstrumentsLabel: "1" });
    expect(view.quantityBreaks[0]).toMatchObject({ sourceLabel: "-5", destinationLabel: "Absent", differenceLabel: "Not computed" });
    expect(view.monetaryBreaks[0]).toMatchObject({ differenceLabel: "-100.25 USD" });
  });
});
