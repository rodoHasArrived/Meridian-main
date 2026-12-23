// Synthetic holdings-migration records shaped like the server's camelCase JSON, for tests only.
import type {
  HoldingsMigrationProfileRecord,
  HoldingsMigrationStage,
  HoldingsReconciliationReport,
  PortfolioImportRun
} from "@/lib/api/holdings-migration.api";

export const ACCOUNT_ID = "11111111-1111-4111-8111-111111111111";
export const BOOK_ID = "22222222-2222-4222-8222-222222222222";
export const PERIOD_ID = "33333333-3333-4333-8333-333333333333";
export const RUN_ID = "44444444-4444-4444-8444-444444444444";

export function profileRecord(): HoldingsMigrationProfileRecord {
  return {
    profile: {
      profileId: "legacy-pms",
      sourceSystem: "LegacyPMS",
      columns: { instrument_id: "Ticker", quantity: "Units", currency: "Ccy" },
      constants: { account_id: "ACC-1" },
      dateFormat: "yyyy-MM-dd",
      decimalConvention: "Point",
      quantityConvention: "Signed",
      delimiter: ","
    },
    revision: 3,
    profileHash: "abcdef0123456789abcdef",
    savedBy: "ops@example.test",
    savedAtUtc: "2026-12-01T09:00:00Z"
  };
}

function row(rowNumber: number, disposition: "Accepted" | "Rejected" | "Duplicate"): HoldingsMigrationStage["rows"][number] {
  return {
    rowNumber, disposition, recordType: null, accountId: null, asOfDate: null, instrumentIdType: null, instrumentId: null,
    assetClass: null, quantity: null, currency: null, costBasisPerUnit: null, marketValue: null, amount: null,
    sourceRecordId: null, sourceValues: []
  };
}

export function stageFixture(overrides: Partial<HoldingsMigrationStage> = {}): HoldingsMigrationStage {
  return {
    stageId: "stage-aaaa", stageHash: "f00dbabe0123456789", tenantId: "t", companyId: "c",
    schemaId: "meridian.holdings-snapshot", schemaVersion: 1, profileId: "legacy-pms", profileRevision: 3,
    profileHash: "abcdef0123456789abcdef", sourceSystem: "LegacyPMS", sourceFileName: "legacy.csv",
    sourceContentHash: "deadbeef", sourceBytes: 2048, accountId: "ACC-1", asOfDate: "2026-03-31",
    stagedBy: "ops@example.test", stagedAtUtc: "2026-12-02T10:00:00Z", status: "Ready", historyClaim: "OpeningStateOnly",
    sourceHeaders: ["Ticker", "Units", "Ccy", "Notes"], unmappedColumns: ["Notes"], profileConstantFields: ["account_id"],
    rows: [row(2, "Accepted"), row(3, "Accepted"), row(4, "Accepted"), row(5, "Rejected"), row(6, "Duplicate")],
    diagnostics: [
      { rowNumber: 5, field: "quantity", code: "InvalidDecimal", severity: "Warning", message: "Quantity 'abc' is not a number." }
    ],
    controlTotals: {
      positionRecords: 2,
      cashRecords: 1,
      currencies: [{
        currency: "USD", cashRecords: 1, cashBalance: 1500.25, positionRecords: 2, knownCostBasisTotal: 9000,
        unknownCostBasisCount: 1, knownMarketValueTotal: 0, unknownMarketValueCount: 2
      }],
      instruments: [
        { instrumentKey: "TICKER:AAPL:USD", instrumentIdType: "TICKER", instrumentId: "AAPL", currency: "USD", quantity: 100, costBasisTotal: 9000, marketValue: null },
        { instrumentKey: "TICKER:MSFT:USD", instrumentIdType: "TICKER", instrumentId: "MSFT", currency: "USD", quantity: -5, costBasisTotal: null, marketValue: null }
      ]
    },
    openingBalanceBlockers: [],
    ...overrides
  };
}

export function runFixture(overrides: Partial<PortfolioImportRun> = {}): PortfolioImportRun {
  return {
    request: {
      runId: RUN_ID, broker: "file", prepareOpeningBalances: true,
      scope: { financialAccountId: ACCOUNT_ID, ledgerBookId: BOOK_ID, periodId: PERIOD_ID, effectiveDate: "2026-03-31" },
      fileSource: { stageId: "stage-aaaa", stageHash: "f00dbabe0123456789", profileId: "legacy-pms", profileRevision: 3 }
    },
    commandHash: "cmd", status: "Succeeded", startedAtUtc: "2026-12-02T11:00:00Z", updatedAtUtc: "2026-12-02T11:00:05Z",
    openingJournalEntryId: "55555555-5555-4555-8555-555555555555", plannedSymbols: ["AAPL", "MSFT"],
    ...overrides
  };
}

export function reportFixture(overrides: Partial<HoldingsReconciliationReport> = {}): HoldingsReconciliationReport {
  return {
    sourceLabel: "stage:stage-aaaa", destinationLabel: `run:${RUN_ID} (file)`, sourceAsOfDate: "2026-03-31", destinationAsOfDate: "2026-03-31",
    status: "Breaks", recordCountsMatch: false, matchedInstruments: 1,
    quantityBreaks: [{ instrumentKey: "TICKER:MSFT:USD", sourceQuantity: -5, destinationQuantity: null, difference: null }],
    monetaryBreaks: [{ currency: "USD", measure: "Cash", source: 1500.25, destination: 1400, difference: -100.25, note: "USD cash balances differ." }],
    notes: ["Breaks are reported, never adjusted."], identities: [],
    ...overrides
  };
}
