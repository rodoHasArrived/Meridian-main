import type { AssetPositionMarketValuation, RetainedAssetPositionValuation } from "@/types/asset-market-valuation";
export const marketValuationQuery = {
  positionId: "position-1",
  ledgerBookId: "book-1",
  accountId: "account-1",
  valuationDate: "2026-11-20",
  economicStateId: "state-1",
  economicStateVersion: 2
};
export const marketValuationFixture: AssetPositionMarketValuation = {
  securityId: "sec-aapl",
  ...marketValuationQuery,
  status: "Ready",
  fundProfileId: "fund-1",
  positionVersion: 1,
  currency: "USD",
  accountingBasis: "Gaap",
  positionSide: "Long",
  modelKey: "quoted-price",
  modelVersion: "1",
  calculationBasis: "Retained share quantity × selected currency-per-unit price.",
  unrealizedPnlBasis:
    "Market value less retained carrying amount. This is a mark-to-carrying comparison, not total-return or tax-cost P/L.",
  quantity: "10",
  carryingAmount: "1234.50",
  price: "140.60",
  priceUnit: "CurrencyPerUnit",
  marketValue: "1406.00",
  unrealizedPnl: "171.50",
  observedAsOf: "2026-11-20T16:00:00Z",
  knowledgeAsOf: "2026-11-21T10:00:00Z",
  freshnessStatus: "Current",
  isStaleFallback: false,
  daysStale: 0,
  selectedSource: "Synthetic custodian",
  selectionReceiptId: "receipt-1",
  inputs: [{ kind: "PriceSelectionReceipt", reference: "receipt-1", contentSha256: "a".repeat(64) }],
  diagnostics: [],
  blockers: []
};

export const bondValuationQuery = { ...marketValuationQuery, accountId: "60000000-0000-0000-0000-000000000007", valuationDate: "2026-04-01", settlementDate: "2026-04-01" };
export const bondValuationFixture: AssetPositionMarketValuation = {
  ...marketValuationFixture,
  ...bondValuationQuery,
  calculationId: "a".repeat(64),
  quantity: "1000000.00",
  carryingAmount: "970000.00",
  price: "98.00",
  priceUnit: "PercentOfPar",
  marketValue: "995000.00",
  unrealizedPnl: "10000.00",
  modelKey: "positive-fixed-bullet",
  calculationBasis: "Clean value 1,000,000 × 98 / 100; accrued 1,000,000 × 0.06 × 90 / 360; dirty is clean plus settlement accrued interest.",
  unrealizedPnlBasis: "Dirty market value less compatible principal and recorded accrued carrying value. This unposted comparison is not dirty value less principal alone.",
  observedAsOf: "2026-04-01T16:00:00Z",
  knowledgeAsOf: "2026-04-01T18:00:00Z",
  bondExplanation: {
    settlementDate: "2026-04-01", carryingAsOfDate: "2026-04-01", accrualStart: "2026-01-01", accrualEnd: "2026-07-01", nextPaymentDate: "2026-07-01",
    dayCountConvention: "30E/360", couponCashBasis: "Level", rounding: "Currency minor units; midpoint away from zero; clean and accrued rounded separately.", completeness: "Complete",
    originalFace: "1000000.00", annualCouponRate: "0.06", accruedInterestPer100: "1.50", cleanMarketValue: "980000.00", settlementAccruedInterest: "15000.00",
    dirtyMarketValue: "995000.00", principalCarryingAmount: "970000.00", accruedInterestCarryingAmount: "15000.00", comparableCarryingValue: "985000.00", marketOverBookDifference: "10000.00",
    quotation: { basis: "Clean", convention: "Per100Face", status: "Evaluated", settlementDate: "2026-04-01", settlementBasis: "Explicit retained settlement" },
    observationRevision: null, hierarchyAsOf: "2026-01-01T00:00:00Z", priceSelectionContentSha256: "c".repeat(64),
    securityVersion: 3, securityTermsContentSha256: "d".repeat(64),
    accountingContributions: [
      { component: "Principal", journalEntryId: "journal-1", entryId: "line-1", periodId: "period-1", globalSequence: 1, effectiveDate: "2026-04-01", recordedAt: "2026-04-01T16:00:00Z", ledgerAccountName: "Bond principal", currency: "USD", debit: "970000.00", credit: "0.00", accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "1", sourceContentSha256: "e".repeat(64) },
      { component: "AccruedInterest", journalEntryId: "journal-2", entryId: "line-2", periodId: "period-1", globalSequence: 2, effectiveDate: "2026-04-01", recordedAt: "2026-04-01T17:00:00Z", ledgerAccountName: "Bond accrued interest", currency: "USD", debit: "15000.00", credit: "0.00", accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "1", sourceContentSha256: "f".repeat(64) }
    ],
    inputEvidence: { securityId: "sec-aapl", positionId: "position-1", face: "1000000.00", source: "Deterministic synthetic acceptance fixture" }
  }
};

export const retainedBondValuationFixture: RetainedAssetPositionValuation = {
  calculationId: bondValuationFixture.calculationId!, vaultId: "valuation-vault", documentId: "retained-bond-1", contentHashSha256: "b".repeat(64),
  retainedAt: "2026-04-01T18:01:00Z", result: bondValuationFixture
};
