/** Exact decimal text is the transport boundary; financial arithmetic remains server-owned. */
export interface AssetPositionMarketValuation {
  securityId: string;
  positionId: string;
  ledgerBookId: string;
  accountId: string;
  valuationDate: string;
  economicStateId: string;
  economicStateVersion: number;
  status: "Ready" | "Partial" | "Blocked";
  fundProfileId: string | null;
  positionVersion: number | null;
  currency: string;
  accountingBasis: string | null;
  positionSide: string | null;
  modelKey: string;
  modelVersion: string;
  calculationBasis: string;
  unrealizedPnlBasis: string;
  quantity: string | null;
  carryingAmount: string | null;
  price: string | null;
  priceUnit: "Unspecified" | "CurrencyPerUnit" | "PercentOfPar";
  marketValue: string | null;
  unrealizedPnl: string | null;
  observedAsOf: string | null;
  knowledgeAsOf: string | null;
  freshnessStatus: string;
  isStaleFallback: boolean | null;
  daysStale: number | null;
  selectedSource: string | null;
  selectionReceiptId: string | null;
  inputs: Array<{
    kind: string;
    reference: string;
    id?: string | null;
    version?: number | null;
    contentSha256?: string | null;
    asOf?: string | null;
    recordedAt?: string | null;
  }>;
  diagnostics: string[];
  blockers: Array<{ code: string; reason: string; metric: "All" | "UnrealizedPnl" | "MarketValue" }>;
  calculationId?: string | null;
  bondExplanation?: AssetPositionBondValuation | null;
}

export interface AssetPositionBondValuation {
  settlementDate: string;
  carryingAsOfDate: string;
  accrualStart: string | null;
  accrualEnd: string | null;
  nextPaymentDate: string | null;
  dayCountConvention: string | null;
  couponCashBasis: string | null;
  rounding: string;
  completeness: string;
  originalFace: string | null;
  annualCouponRate: string | null;
  accruedInterestPer100: string | null;
  cleanMarketValue: string | null;
  settlementAccruedInterest: string | null;
  dirtyMarketValue: string | null;
  principalCarryingAmount: string | null;
  accruedInterestCarryingAmount: string | null;
  comparableCarryingValue: string | null;
  marketOverBookDifference: string | null;
  quotation: {
    basis: "Unspecified" | "Clean" | "Dirty";
    convention: "Unspecified" | "Per100Face" | "CurrencyPerUnit";
    status: "Unspecified" | "Bid" | "Ask" | "Mid" | "Evaluated" | "Trade";
    settlementDate: string;
    settlementBasis: string;
  } | null;
  observationRevision: string | null;
  hierarchyAsOf: string | null;
  priceSelectionContentSha256: string | null;
  securityVersion: number;
  securityTermsContentSha256: string | null;
  accountingContributions: Array<{
    component: string;
    journalEntryId: string;
    entryId: string;
    periodId: string;
    globalSequence: number;
    effectiveDate: string;
    recordedAt: string;
    ledgerAccountName: string;
    currency: string;
    debit: string;
    credit: string;
    accountingPolicyId: string;
    accountingPolicyVersion: string;
    sourceContentSha256: string | null;
  }>;
  inputEvidence: unknown;
  accountingEvidence?: unknown;
}

export interface RetainedAssetPositionValuation {
  calculationId: string;
  vaultId: string;
  documentId: string;
  contentHashSha256: string;
  retainedAt: string;
  result: AssetPositionMarketValuation;
}
