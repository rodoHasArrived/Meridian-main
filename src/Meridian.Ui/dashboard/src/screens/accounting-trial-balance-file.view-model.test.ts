import { describe, expect, it } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { comparisonRow, fileRows, mapping, receipt, reconciliation, unpairedRows } from "@/screens/accounting-trial-balance-file.fixtures";
import {
  EMPTY_TRIAL_BALANCE_FORM, buildComparisonRow, buildComparisonView, buildPairingView, buildTrialBalanceRequest, columnMapFor, currentMapping,
  describeTrialBalanceError, fiscalYearWarning, formFromReceipt, mappingToCertify, pairsFromMapping, previewBlocker, readTrialBalanceFile, suggestPairs,
  type TrialBalanceForm
} from "@/screens/accounting-trial-balance-file.view-model";

const headers = ["account_code", "Description", "account_type", "currency", "debit", "credit", "as_of_date"];
const scope = { fundProfileId: "fund-alpha", ledgerBookId: "book-1" };
const form = (patch: Partial<TrialBalanceForm> = {}): TrialBalanceForm =>
  ({ ...EMPTY_TRIAL_BALANCE_FORM, periodStart: "2026-11-01", periodEnd: "2026-11-30", balanceScope: "PeriodActivity", columns: { account_name: "Description" }, ...patch });

describe("reading a trial-balance file", () => {
  it("asks for each missing decision in turn and never assumes what the balances measure", () => {
    expect(previewBlocker(form(), null)).toBe("Choose a trial-balance file.");
    expect(previewBlocker(form({ periodEnd: "" }), headers)).toBe("Enter the period start and end.");
    expect(previewBlocker(form({ balanceScope: "" }), headers)).toBe("State what the balances measure.");
    expect(previewBlocker(form({ balanceScope: "CumulativeBalances" }), headers)).toBe("Enter the fiscal-year start.");
    expect(previewBlocker(form({ columns: {} }), headers)).toBe("Match a source column to: account name.");
    expect(previewBlocker(form({ signConvention: "SignedBalanceDebitPositive" }), headers)).toBe("Match a source column to: balance.");
    expect(previewBlocker(form(), headers)).toBeNull();
  });

  it("sends only the columns of the chosen convention, and fiscal-year facts only for cumulative balances", () => {
    const columns = { account_name: "Description", balance: "Net", debit: "Dr" };
    expect(columnMapFor(form({ columns }))).toEqual({ account_name: "Description", debit: "Dr" });
    const stale = form({ fiscalYearStart: "2026-01-01", retainedEarningsAccountCode: "3900" });
    expect(buildTrialBalanceRequest(stale, scope, { name: "a.csv", content: "x" })).toMatchObject({ fiscalYearStart: null, retainedEarningsAccountCode: null });
    expect(buildTrialBalanceRequest({ ...stale, balanceScope: "CumulativeBalances" }, scope, { name: "a.csv", content: "x" }))
      .toMatchObject({ fiscalYearStart: "2026-01-01", retainedEarningsAccountCode: "3900" });
  });

  it("starts from the last accepted reading without reusing its period, and flags a fiscal year that has rolled over", () => {
    const next = formFromReceipt(receipt({ balanceScope: "CumulativeBalances", fiscalYearStart: "2026-01-01" }));
    expect(next).toMatchObject({ periodStart: "", periodEnd: "", sourceSystem: "sage", columns: { account_name: "Description" }, fiscalYearStart: "2026-01-01" });
    expect(fiscalYearWarning({ ...next, periodEnd: "2026-12-31" })).toBeNull();
    expect(fiscalYearWarning({ ...next, periodEnd: "2027-01-31" })).toContain("a year or more before");
    expect(formFromReceipt(receipt({ columnMap: null })).columns).toEqual({});
  });

  it("refuses files whose text would be misread", async () => {
    await expect(readTrialBalanceFile(new File(["x"], "tb.xls"))).resolves.toEqual({ error: expect.stringContaining("Save it as .xlsx or CSV") });
    await expect(readTrialBalanceFile(new File(["PK"], "tb.xlsx"))).resolves.toEqual({ content: "", workbookBase64: btoa("PK") });
    await expect(readTrialBalanceFile(new File([new Uint8Array([0x53, 0x6f, 0x63, 0xe9])], "tb.csv"))).resolves.toEqual({ error: expect.stringContaining("not UTF-8") });
    await expect(readTrialBalanceFile(new File(["  \n"], "tb.csv"))).resolves.toEqual({ error: "The file is empty." });
    await expect(readTrialBalanceFile(new File(["a,b"], "tb.csv"))).resolves.toEqual({ content: "a,b" });
  });
});

describe("comparison", () => {
  it("shows credits as negative and uses exact amounts beyond double precision", () => {
    const row = buildComparisonRow(comparisonRow({
      status: "Variance", externalDebit: 9.007199254740992e15, externalDebitExact: "9007199254740993.12", externalCreditExact: "0",
      meridianDebitExact: "0", meridianCreditExact: "5.00", varianceExact: "9007199254740998.12"
    }), 0);
    expect(row).toMatchObject({ external: "9,007,199,254,740,993.12 USD", meridian: "-5.00 USD", difference: "9,007,199,254,740,998.12 USD", agrees: false });
  });

  it("never shows a difference between two currencies", () => {
    const row = buildComparisonRow(comparisonRow({ status: "Variance", externalCurrency: "EUR", externalDebit: 100, meridianDebit: 100 }), 0);
    expect(row).toMatchObject({ external: "100.00 EUR", meridian: "100.00 USD", difference: "Not comparable", result: { label: "Different currency" } });
  });

  it("says which side is absent instead of showing zero, and says when nothing is posted", () => {
    const view = buildComparisonView(reconciliation(unpairedRows));
    expect(view.rows.map((row) => [row.external, row.meridian])).toEqual([
      ["1,000.00 USD", "Not in Meridian"], ["-1,000.00 USD", "Not in Meridian"], ["Not in the file", "1,000.00 USD"], ["Not in the file", "-1,000.00 USD"]
    ]);
    expect(view.agrees).toBe(false);
    expect(view.nothingPosted).toBe(false);
    expect(buildComparisonView(reconciliation(unpairedRows.slice(0, 2))).nothingPosted).toBe(true);
    // An empty comparison is not an agreement.
    expect(buildComparisonView(reconciliation([])).agrees).toBe(false);
  });
});

describe("account pairings", () => {
  it("offers only accounts missing from the other side and returns an unpaired account to the choices", () => {
    const result = reconciliation(unpairedRows);
    const open = buildPairingView(fileRows, result, {}, {});
    expect(open.unpaired.map((row) => row.accountCode)).toEqual(["1010", "3000"]);
    expect(open.candidates).toEqual(["Cash", "Partners Capital"]);

    const saved = { "gl-1010": "Cash", "gl-3000": "Partners Capital" };
    const matched = reconciliation([comparisonRow({ accountCode: "Cash" }), comparisonRow({ accountCode: "Partners Capital" })]);
    expect(buildPairingView(fileRows, matched, saved, saved)).toMatchObject({ unpaired: [], candidates: [] });
    const removed = buildPairingView(fileRows, matched, saved, { "gl-3000": "Partners Capital" });
    expect(removed.unpaired.map((row) => row.accountCode)).toEqual(["1010"]);
    expect(removed.candidates).toEqual(["Cash"]);
  });

  it("suggests a pair only for one identical name on each side", () => {
    expect(suggestPairs(fileRows, ["Cash", "Partners Capital"])).toEqual({ "gl-3000": "Partners Capital" });
    expect(suggestPairs([fileRows[1]!, { ...fileRows[1]!, externalAccountId: "gl-3001" }], ["Partners Capital"])).toEqual({});
  });

  it("certifies the whole set against evidence naming the profile, updating the profile the server applies", () => {
    const existing = currentMapping([
      mapping({}, { profileId: "newer-draft", certificationState: "Draft", updatedAtUtc: "2026-12-05T00:00:00Z" }), mapping({ Cash: "gl-1010" })
    ]);
    expect(existing?.profileId).toBe("tb-map");
    expect(pairsFromMapping(existing)).toEqual({ "gl-1010": "Cash" });
    const { profile, evidence } = mappingToCertify(scope, existing, { "gl-1010": "Cash", "gl-3000": "Partners Capital" }, " memo-7 ");
    expect(profile).toMatchObject({ profileId: "tb-map", certificationState: "Certified", accountMappings: { Cash: "gl-1010", "Partners Capital": "gl-3000" } });
    expect(evidence).toEqual(["memo-7", "approval:external-gl-mapping:tb-map"]);
    expect(mappingToCertify(scope, null, {}, "memo").profile.profileId).toBe("trial-balance-file-book-1");
  });
});

describe("failures", () => {
  it("names the permission for the action and does not claim an unanswered acceptance failed", () => {
    expect(describeTrialBalanceError(new ApiError({ path: "/", status: 403 }), "certify").detail).toContain("Admin maintenance permission");
    expect(describeTrialBalanceError(new ApiError({ path: "/", status: 409, detail: "Preview is stale." }), "accept")).toMatchObject({ detail: "Preview is stale.", retryable: false });
    expect(describeTrialBalanceError(new ApiError({ path: "/", status: 429 }), "certify").detail).toContain("wait a minute");
    expect(describeTrialBalanceError(new TypeError("network"), "accept").detail).toContain("may or may not have been accepted");
    expect(describeTrialBalanceError(new TypeError("network"), "compare").retryable).toBe(true);
  });
});
