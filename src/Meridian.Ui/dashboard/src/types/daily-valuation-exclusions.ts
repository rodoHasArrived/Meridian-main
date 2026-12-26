/** An audited decision that another method values one held security, so the daily mark skips it. */
export interface DailyValuationExclusion {
  securityId: string;
  financialAccountId?: string | null;
  rationale: string;
  evidenceReference: string;
  /** Stamped by the server. */
  authorizedBy?: string | null;
  authorizedAtUtc?: string | null;
}

/** The value another method gave an excluded holding for one run; it supports the close and posts nothing. */
export interface DailyValuationHoldingConfirmation {
  securityId: string;
  financialAccountId?: string | null;
  valuationDate: string;
  marketValue: number;
  currency: string;
  evidenceReference: string;
  /** Stamped by the server. */
  confirmedBy?: string | null;
  confirmedAtUtc?: string | null;
}

/** A holding the latest run left unmarked under an exclusion; while any exist the batch is partial. */
export interface DailyValuationExcludedHolding extends DailyValuationExclusion {
  symbol: string;
  assetClass?: string | null;
  quantity: number;
  reason: string;
  /** Absent while the close still waits for the holding's value. */
  confirmation?: DailyValuationHoldingConfirmation;
}
