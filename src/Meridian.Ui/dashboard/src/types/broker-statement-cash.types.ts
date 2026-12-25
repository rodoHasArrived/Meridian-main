/** Exact wire values from BrokerStatementCashDtos. Never parse statement amounts as JS numbers. */
export interface BrokerStatementCashLeg {
  transactionId?: string | null;
  activityType: string;
  currency: string;
  amount: string;
  date: string;
  symbol?: string | null;
  sourceRow?: number | null;
  settlementDate?: string | null;
  feesCommission?: string | null;
  postedAt?: string | null;
}

export interface BrokerStatementCashRow {
  rowId: string;
  classification: string;
  matchBasis: string;
  statement?: BrokerStatementCashLeg | null;
  broker?: BrokerStatementCashLeg | null;
  brokerMinusStatement?: string | null;
  nextAction: string;
  investigator?: string | null;
  claimedAtUtc?: string | null;
  /** The reconciliation case opened from this finding, as it stands now. */
  case?: {
    caseId: string;
    status: string;
    /** True when the case was opened from another review's reading of this entry. */
    findingDiffers?: boolean;
  } | null;
}

export interface BrokerStatementCashSummary {
  reviewId: string;
  createdAtUtc: string;
  brokerRetrievedAt: string;
  matchedCount: number;
  openCount: number;
}

export interface BrokerStatementCashReview {
  summary: BrokerStatementCashSummary;
  providerId: string;
  linkId: string;
  statementHash: string;
  brokerHash: string;
  brokerCapturedAt: string;
  warnings: string[];
  rows: BrokerStatementCashRow[];
}

export interface BrokerStatementCashQueue {
  runId: string;
  fundAccountId: string;
  periodStart: string;
  periodEnd: string;
  reviews: BrokerStatementCashSummary[];
  selected?: BrokerStatementCashReview | null;
  canInvestigate: boolean;
  /** Absent on hosts that cannot open a case from a finding. */
  canCreateCase?: boolean;
}
