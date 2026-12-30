/** The last account report a broker gave on one UTC day. A day without a report has no entry. */
export interface MarginLoanDay {
  date: string;
  /** Exact decimal text. Null when the report gave no usable loan figure; that is not zero. */
  loan: string | null;
  currency: string | null;
  reportedAt: string;
  reportCount: number;
  isComplete: boolean;
  completeUsdLoanBasis?: boolean;
  notes: string[];
}

export interface MarginLoanAccountHistory {
  fundAccountId: string;
  providerId: string;
  externalAccountId: string;
  environment: string;
  linkId?: string | null;
  firstRecordedDate: string | null;
  lastRecordedDate: string | null;
  daysRecorded: number;
  daysWithLoanFigure: number;
  /** Days checked: from the first recorded day, or from the start of the dates when an earlier record exists. */
  daysInWindow: number;
  longestGapDays: number;
  earlierRecordsExist: boolean;
  /** False when part of the record could not be read. Days without an entry are then unknown. */
  historyReadable: boolean;
  unreadableLineCount: number;
  days: MarginLoanDay[];
}

/** Loan balances brokers reported. There is no rate, average or total. */
export interface MarginLoanHistory {
  generatedAt: string;
  from: string;
  to: string;
  accounts: MarginLoanAccountHistory[];
  rateUnavailableReason: string;
  notes: string[];
}
