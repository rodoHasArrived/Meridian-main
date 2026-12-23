// Synthetic account-activity records shaped like the server's camelCase JSON, for tests only.
import type {
  AccountActivityProfileRecord,
  AccountActivityRetentionReceipt,
  AccountActivityRollForwardReport,
  AccountActivityStage,
  ActivityJournalPreview,
  HoldingsStageSummary,
  StagedActivityRow
} from "@/lib/api/account-activity.api";

export const STAGE_ID = "a".repeat(32);
export const OPENING_ID = "b".repeat(32);
export const CLOSING_ID = "c".repeat(32);

export function activityProfile(overrides: Partial<AccountActivityProfileRecord["profile"]> = {}, revision = 1): AccountActivityProfileRecord {
  return {
    profile: {
      profileId: "custodian-monthly", sourceSystem: "custodian", cashSign: "OutflowPositive", dateFormat: "dd.MM.yyyy", decimalConvention: "Comma",
      delimiter: ";", columns: { activity_type: "Art", account_id: "Depot" }, constants: { currency: "EUR" }, activityTypeValues: { KAUF: "buy" }, ...overrides
    },
    revision, profileHash: "feed", savedBy: "ops@example.test", savedAtUtc: "2026-12-01T09:00:00Z"
  };
}

export function activityRow(overrides: Partial<StagedActivityRow> = {}): StagedActivityRow {
  return {
    rowNumber: 2, disposition: "Accepted", classification: "New", activityType: "Buy", accountId: "ACCT-001", tradeDate: "2026-12-02",
    settlementDate: null, instrumentIdType: "TICKER", instrumentId: "AAPL", quantity: 10, price: null, grossAmount: 100, fees: null,
    netCashAmount: -105, currency: "USD", sourceTransactionId: "R-1", sourceRevision: 1, supersedesContentHash: null, sourceValues: [], ...overrides
  };
}

export function journalPreview(overrides: Partial<ActivityJournalPreview> = {}): ActivityJournalPreview {
  return {
    classification: "bond-purchase", ruleId: "measured-bond-purchase", remainingCashDifference: 0, reviewReason: null, components: [],
    cash: { componentId: "cash", amount: -1017, currency: "USD", sourceField: "net_cash_amount", sourceTransactionId: "B-1", sourceRevision: 1 },
    journalLines: [
      { lineId: "principal", accountPath: "Assets/Bonds", side: "Debit", amount: 1017, currency: "USD", description: "principal", economicComponentId: "principal" },
      { lineId: "cash", accountPath: "Assets/Cash", side: "Credit", amount: 1017, currency: "USD", description: "net_cash_amount" }
    ],
    ...overrides
  };
}

export function activityStage(overrides: Partial<AccountActivityStage> = {}): AccountActivityStage {
  return {
    stageId: STAGE_ID, stageHash: "5ea1", profileId: "custodian-monthly", profileRevision: 1, sourceSystem: "custodian", sourceFileName: "december.csv",
    sourceBytes: 512, accountId: "ACCT-001", firstTradeDate: "2026-12-02", lastTradeDate: "2026-12-04", registerEntries: 0, stagedBy: "ops@example.test",
    stagedAtUtc: "2026-12-05T10:00:00Z", status: "ReadyWithExclusions", historyClaim: "SuppliedActivityOnly", sourceHeaders: [], unmappedColumns: ["Memo"],
    rows: [
      activityRow(),
      activityRow({ rowNumber: 3, activityType: "Deposit", instrumentIdType: null, instrumentId: null, quantity: null, grossAmount: null, netCashAmount: 1000, sourceTransactionId: "R-2" }),
      activityRow({ rowNumber: 4, disposition: "Rejected", classification: null, sourceTransactionId: null })
    ],
    diagnostics: [{ rowNumber: 4, field: "source_transaction_id", code: "RequiredField", severity: "Blocking", message: "A source transaction id is required." }],
    controlTotals: {
      rows: 2, rowsByType: { buy: 1, deposit: 1 }, instruments: [],
      currencies: [{ currency: "USD", cashRows: 2, inflows: 1000, outflows: 105, netCash: 895, knownFees: 0, unknownFeeRows: 1 }]
    },
    ...overrides
  };
}

export function retentionReceipt(overrides: Partial<AccountActivityRetentionReceipt> = {}): AccountActivityRetentionReceipt {
  return {
    stageId: STAGE_ID, stageHash: "5ea1", sourceSystem: "custodian", accountId: "ACCT-001", alreadyRetained: false, newTransactions: 2, revisions: 0, acknowledgedRevisions: 0, cancelled: 0,
    unchanged: 0, excluded: 1, headHash: "head", registerEntries: 2, retainedBy: "ops@example.test", retainedAtUtc: "2026-12-05T11:00:00Z", ...overrides
  };
}

export function snapshot(overrides: Partial<HoldingsStageSummary> = {}): HoldingsStageSummary {
  return {
    stageId: OPENING_ID, profileId: "p", profileRevision: 1, sourceSystem: "custodian", sourceFileName: "opening.csv", accountId: "ACCT-001",
    asOfDate: "2026-11-30", stagedBy: "ops@example.test", stagedAtUtc: "2026-12-05T08:00:00Z", status: "Ready", ...overrides
  };
}

export function rollForwardReport(overrides: Partial<AccountActivityRollForwardReport> = {}): AccountActivityRollForwardReport {
  return {
    openingLabel: "o", activityLabel: "activity-stage:december.csv", closingLabel: "c", accountId: "ACCT-001", openingAsOf: "2026-11-30", closingAsOf: "2026-12-09",
    cashDateBasis: "TradeDate", status: "Breaks", activityRowsInWindow: 2, activityRowsOutsideWindow: 1,
    instruments: [{ instrumentKey: "TICKER:AAPL:USD", opening: 100, activityDelta: 10, expectedClosing: 110, actualClosing: 110, difference: 0, status: "Matched" }],
    cash: [
      { currency: "USD", opening: 10000, activityNet: 895, activityRows: 2, expectedClosing: 10895, actualClosing: 10795, difference: -100, status: "Break", note: "USD cash differs by -100." },
      { currency: "EUR", opening: null, activityNet: 0, activityRows: 0, expectedClosing: null, actualClosing: 5, difference: null, status: "NotComparable", note: "A missing balance is not treated as zero." }
    ],
    notes: ["Differences are reported, never adjusted."], historyClaim: "ActivityBetweenSnapshots", identities: [], corporateActions: [], ...overrides
  };
}
