/** Mirrors Meridian.Contracts.Workstation.CashTransferTraceStatus. */
export type CashTransferTraceStatus =
  | "Completed"
  | "InTransit"
  | "ReceivedAhead"
  | "AwaitingEvidence"
  | "NoCounterpartObserved"
  | "Ambiguous";

/** One observed cash movement on one account, signed as the institution reported it. */
export interface CashTransferLeg {
  fundAccountId: string;
  accountName: string;
  accountType: string;
  institution?: string | null;
  bookingDate: string;
  valueDate?: string | null;
  amount: number;
  source: string;
  /** True when the institution itself typed the movement as a deposit, withdrawal, transfer or journal. */
  declaredTransfer: boolean;
  typeLabel?: string | null;
  reference?: string | null;
  description?: string | null;
  evidence?: string | null;
}

/** One traced transfer; a leg is null when that side was not observed. `amount` is positive. */
export interface CashTransferTraceItem {
  transferKey: string;
  status: CashTransferTraceStatus;
  fundId: string;
  currency: string;
  amount: number;
  outflow?: CashTransferLeg | null;
  inflow?: CashTransferLeg | null;
  daysBetweenLegs?: number | null;
  referenceAgrees?: boolean | null;
  candidateCount?: number | null;
  note: string;
}

/** Cash between accounts for one fund in one currency. A null amount means none, not zero. */
export interface CashTransferCurrencyPosition {
  fundId: string;
  currency: string;
  inTransit?: number | null;
  inTransitCount: number;
  receivedAhead?: number | null;
  receivedAheadCount: number;
  unpairedOutflows?: number | null;
  unpairedOutflowCount: number;
  unpairedInflows?: number | null;
  unpairedInflowCount: number;
  awaitingEvidenceCount: number;
  ambiguousCount: number;
  completedCount: number;
}

/** What was available to trace from for one account; a null date means no retained cash evidence. */
export interface CashTransferAccountCoverage {
  fundAccountId: string;
  fundId: string;
  accountName: string;
  accountType: string;
  institution?: string | null;
  observedThrough?: string | null;
  movementSource?: string | null;
  movementCount: number;
  declaredTransferCount: number;
  /** Bank lines in the extended booking window, before movement deduplication. */
  bankStatementLineCount?: number | null;
  bankFeedLineCount?: number | null;
  excludedBankLineCount?: number | null;
}

/** First competing highest revision for an account. The trace withholds its entire fund. */
export interface CashTransferBankConflict {
  fundId: string;
  fundAccountId: string;
  accountName: string;
  statementDate: string;
  revision: number;
  batchIds: string[];
}

/** Transfers between a fund's own external accounts, traced from what each institution reported. */
export interface CashTransferTrace {
  generatedAtUtc: string;
  asOfDate: string;
  fromDate: string;
  windowDays: number;
  transfers: CashTransferTraceItem[];
  positions: CashTransferCurrencyPosition[];
  accounts: CashTransferAccountCoverage[];
  bankConflicts?: CashTransferBankConflict[] | null;
  movementsWithoutCurrency: number;
  unattributedEvidenceEvents: number;
  authorityNote: string;
  nextAction: string;
}

/** Mirrors Meridian.Contracts.Workstation.CashTransferCaseOutcome. */
export type CashTransferCaseOutcome = "Created" | "AlreadyRaised" | "NotRaised";

/** Names the traced transfers to raise as reconciliation cases; the server reads amounts from its own evidence. */
export interface CashTransferCaseRequest {
  asOfDate: string;
  transferKeys: string[];
  windowDays?: number | null;
  lookbackDays?: number | null;
}

export interface CashTransferCaseResultItem {
  transferKey: string;
  outcome: CashTransferCaseOutcome;
  breakId?: string | null;
  reason?: string | null;
}

export interface CashTransferCaseResult {
  asOfDate: string;
  cases: CashTransferCaseResultItem[];
}
