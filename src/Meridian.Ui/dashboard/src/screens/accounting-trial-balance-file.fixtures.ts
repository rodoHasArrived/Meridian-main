// Synthetic trial-balance records shaped like the server's camelCase JSON, for tests only.
import type { TrialBalanceFilePreview, TrialBalanceFileReceipt, TrialBalanceFileRow } from "@/lib/api/trial-balance-file.api";
import type { AccountingSystemReconciliationRow, AccountingSystemReconciliationSummary, ExternalGlMappingProfile, LedgerBook, LedgerPeriod } from "@/types";

export const BOOK_ID = "11111111-1111-4111-8111-111111111111";

export const ledgerBook: LedgerBook = {
  ledgerBookId: BOOK_ID, fundProfileId: "fund-alpha", fundStructureNodeId: "node-1", fundStructureNodeKind: "Fund", displayName: "Alpha primary",
  baseCurrency: "USD", createdAt: "2026-01-01T00:00:00Z", updatedAt: "2026-01-01T00:00:00Z", accountingBasis: "Primary",
  accountingPolicyId: "policy", accountingPolicyVersion: "1"
};

export const ledgerPeriod: LedgerPeriod = {
  periodId: "period-11", ledgerBookId: BOOK_ID, fiscalYear: 2026, periodNo: 11, label: "November 2026", startDate: "2026-11-01", endDate: "2026-11-30",
  status: "Open", openedAt: "2026-11-01T00:00:00Z", closedAt: null, version: 1
};

export const fileRows: TrialBalanceFileRow[] = [
  { rowNumber: 2, externalAccountId: "gl-1010", accountCode: "1010", accountName: "Cash at bank", accountType: "Asset", currency: "USD", debit: 1000, credit: 0 },
  { rowNumber: 3, externalAccountId: "gl-3000", accountCode: "3000", accountName: "Partners capital", accountType: "Equity", currency: "USD", debit: 0, credit: 1000 }
];
const currencyTotals = [{ currency: "USD", rowCount: 2, debit: 1000, credit: 1000, difference: 0, balanced: true }];

export function preview(overrides: Partial<TrialBalanceFilePreview> = {}): TrialBalanceFilePreview {
  return {
    fundProfileId: "fund-alpha", ledgerBookId: BOOK_ID, periodStart: "2026-11-01", periodEnd: "2026-11-30", balanceScope: "PeriodActivity",
    signConvention: "DebitCreditColumns", contentSha256: "c0", previewToken: "token-1", canAccept: true, classification: "New",
    sourceRowCount: 2, rejectedRowCount: 0, rows: fileRows, currencyTotals, issues: [], ...overrides
  };
}

export function receipt(overrides: Partial<TrialBalanceFileReceipt> = {}): TrialBalanceFileReceipt {
  return {
    receiptId: "tbr-1", importId: "import-1", fundProfileId: "fund-alpha", ledgerBookId: BOOK_ID, periodStart: "2026-11-01", periodEnd: "2026-11-30",
    balanceScope: "PeriodActivity", signConvention: "DebitCreditColumns", fileName: "november.csv", sourceSystem: "sage", contentSha256: "c0",
    actor: "controller@example.test", acceptedAtUtc: "2026-12-01T09:00:00Z", classification: "New", supersedesContentSha256: null,
    rows: fileRows, currencyTotals, warnings: [], columnMap: { account_name: "Description" }, ...overrides
  };
}

export function comparisonRow(overrides: Partial<AccountingSystemReconciliationRow>): AccountingSystemReconciliationRow {
  return {
    rowId: "row", accountCode: "1010", accountName: "Cash at bank", currency: "USD", externalCurrency: "USD", meridianCurrency: "USD", status: "Matched",
    externalDebit: 0, externalCredit: 0, meridianDebit: 0, meridianCredit: 0, variance: 0, detail: "", evidenceRef: null, ...overrides
  };
}

/** Nothing shares a code, so each account is missing from the other side. */
export const unpairedRows = [
  comparisonRow({ rowId: "a", status: "MissingMeridian", externalDebit: 1000, variance: 1000, meridianCurrency: null }),
  comparisonRow({ rowId: "b", accountCode: "3000", accountName: "Partners capital", status: "MissingMeridian", externalCredit: 1000, variance: -1000, meridianCurrency: null }),
  comparisonRow({ rowId: "c", accountCode: "Cash", accountName: "Cash", status: "MissingExternal", meridianDebit: 1000, variance: -1000, externalCurrency: null }),
  comparisonRow({ rowId: "d", accountCode: "Partners Capital", accountName: "Partners Capital", status: "MissingExternal", meridianCredit: 1000, variance: 1000, externalCurrency: null })
];

export function reconciliation(rows: AccountingSystemReconciliationRow[], overrides: Partial<AccountingSystemReconciliationSummary> = {}): AccountingSystemReconciliationSummary {
  const matched = rows.filter((row) => row.status === "Matched").length;
  return {
    reconciliationId: "gl-recon-import-1", importId: "import-1", providerId: "trial-balance-file", fundProfileId: "fund-alpha", periodStart: "2026-11-01",
    periodEnd: "2026-11-30", generatedAtUtc: "2026-12-01T09:05:00Z", matchedCount: matched, breakCount: rows.length - matched, totalExternalDebits: 0,
    totalExternalCredits: 0, totalMeridianDebits: 0, totalMeridianCredits: 0, postingEnabled: false, postingDisabledReason: "", rows, evidenceReferences: [],
    appliedMappingProfileId: null, mappedAccountCount: 0, ...overrides
  };
}

export function mapping(accountMappings: Record<string, string>, overrides: Partial<ExternalGlMappingProfile> = {}): ExternalGlMappingProfile {
  return {
    profileId: "tb-map", providerId: "trial-balance-file", displayName: "Accounts", updatedAtUtc: "2026-12-01T09:04:00Z", dimensionMappings: [],
    accountMappings, certificationState: "Certified", ...overrides
  };
}
