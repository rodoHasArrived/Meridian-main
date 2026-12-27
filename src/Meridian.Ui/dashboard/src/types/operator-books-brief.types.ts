/** Mirror of `OperatorBooksBriefDto`: breaks and workbench corrections since an operator's last visit. */

/** Only "Read" supports "nothing changed". "Partial" lists rows and gives no total. */
export type BooksBriefSectionState = "Read" | "Partial" | "NotPermitted" | "Unavailable";
export type BooksBriefBreakChange = "Opened" | "Reopened" | "Resolved" | "Waived" | "Superseded" | "Dismissed";
export type BooksBriefCorrectionKind = "PriorPeriodAdjustment" | "Reversal" | "Rebook";

/** `valueExact` is decimal text. Never convert it to a number. */
export interface BooksBriefAmount {
  valueExact: string;
  currency: string;
}

export interface BooksBriefBreak {
  breakId: string;
  runId: string;
  fundAccountId: string | null;
  ledgerBookId: string | null;
  accountingPeriodId: string | null;
  title: string;
  change: BooksBriefBreakChange;
  alsoOpened: boolean;
  at: string;
  difference: BooksBriefAmount | null;
}

export interface BooksBriefBreakCounts {
  opened: number;
  reopened: number;
  resolved: number;
  waived: number;
  superseded: number;
  dismissed: number;
  /** Differences from before the visit that a later run gave a new case. Not in `opened`. */
  foundAgain: number;
}

export interface BooksBriefCorrection {
  journalEntryId: string;
  fundProfileId: string;
  ledgerBookId: string | null;
  kind: BooksBriefCorrectionKind;
  postedAt: string;
  amount: BooksBriefAmount | null;
}

interface BooksBriefSection<Row> {
  state: BooksBriefSectionState;
  reason: string | null;
  rows: Row[];
  hasMore: boolean;
}

export interface OperatorBooksBrief {
  since: string;
  asOf: string;
  breaks: BooksBriefSection<BooksBriefBreak> & { counts: BooksBriefBreakCounts | null };
  corrections: BooksBriefSection<BooksBriefCorrection> & { count: number | null };
}
