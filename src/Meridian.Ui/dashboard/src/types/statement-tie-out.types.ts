/** Exact wire values from StatementTieOutDtos. Never parse the amounts as JS numbers. */
export type StatementTieOutStatus =
  "Matches" | "Differences" | "Incomplete" | "NothingToCompare" | "StatementMissing" | "CheckAgain";

export interface StatementTieOutRow {
  id: string;
  name: string;
  recorded?: string | null;
  stated?: string | null;
  difference?: string | null;
  result: "Matches" | "Differs" | "NotCompared";
  reason: string;
}

export interface StatementTieOut {
  fundAccountId: string;
  accountName: string;
  currency: string;
  /** Absent when the account has no accepted statement and no date was given. */
  statementDate?: string | null;
  status: StatementTieOutStatus;
  summary: string;
  rows: StatementTieOutRow[];
  notes: string[];
  statementDates: { date: string; hasSeparateBalance: boolean }[];
  lastRecorded?: { statementDate: string; status: StatementTieOutStatus; recordedAtUtc: string; recordedBy: string } | null;
  canRecord: boolean;
}
