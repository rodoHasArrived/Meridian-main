/** Exact wire values from StatementHoldingPromotionDtos. Never parse the amounts as JS numbers. */
export interface StatementHoldingPosition {
  symbol: string;
  quantity: string;
  /** Never includes accrued interest. */
  marketValue: string;
  name?: string | null;
  assetClass?: string | null;
  contractMultiplier?: string | null;
  accruedInterest?: string | null;
}

export interface StatementHoldingPromotion {
  runId: string;
  fundAccountId: string;
  accountName: string;
  status: "Ready" | "Refused" | "Unfinished" | "Accepted";
  currency: string;
  asOfDate?: string | null;
  cash?: string | null;
  securities?: string | null;
  /** Part of the total and not of the securities. Null when not stated. */
  accruedInterest?: string | null;
  total?: string | null;
  statedEquity?: string | null;
  positions: StatementHoldingPosition[];
  refusals: string[];
  cautions: string[];
  current?: { asOfDate: string; source: string; currency: string; total: string } | null;
  change?: string | null;
  /** False when the account already has a newer balance, so accepting only adds history. */
  becomesCurrent: boolean;
  attestation: string;
  reviewToken?: string | null;
  acceptedBy?: string | null;
  acceptedAtUtc?: string | null;
  canAccept: boolean;
}
