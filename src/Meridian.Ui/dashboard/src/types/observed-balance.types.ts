/** Exact wire values from ObservedBalanceReviewDtos. Never parse the amounts as JS numbers. */
export interface ObservedPosition {
  symbol: string;
  quantity: string;
  /** Null when the provider gave no value in the account's currency. */
  marketValue?: string | null;
}

export interface ObservedBalanceReview {
  fundAccountId: string;
  accountName: string;
  providerId: string;
  status: "Ready" | "Refused" | "Accepted";
  currency: string;
  observedAtUtc: string;
  asOfDate: string;
  cash?: string | null;
  securities?: string | null;
  total?: string | null;
  positions: ObservedPosition[];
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
