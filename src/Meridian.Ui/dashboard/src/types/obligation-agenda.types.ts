/**
 * Mirrors `FinancialObligationAgendaDto` in
 * `src/Meridian.Contracts/Operations/FinancialObligationAgendaDtos.cs`: dated expectations and
 * deadlines from several owning domains on one list. A null amount is "not established by the
 * source", never zero; a source that could not be read is listed in `sources`, never counted as zero.
 */
export type ObligationAgendaSourceStatus =
  | "Included" | "Partial" | "Unavailable" | "RequiresLedgerBook" | "NotAuthorized" | "NotConfigured"
  | "NoRetainedObservation" | "NoAuthority" | "ReadFailed" | (string & {});
export type ObligationAgendaAttention =
  | "PastDue" | "NeedsReview" | "DueToday" | "DueSoon" | "Covered" | "Scheduled" | "Elapsed" | (string & {});

export interface ObligationAgendaSource {
  source: string;
  label: string;
  status: ObligationAgendaSourceStatus;
  detail: string;
  itemCount: number;
  observedAsOf?: string | null;
  authority: string;
}

export interface ObligationAgendaItem {
  itemId: string;
  source: string;
  category: string;
  eventKind: string;
  subject: string;
  subjectId?: string | null;
  dueDate: string;
  dateKind: string;
  direction: "Receivable" | "Payable" | "None" | (string & {});
  currency?: string | null;
  expectedAmount?: number | null;
  settledAmount?: number | null;
  outstandingAmount?: number | null;
  amountBasis: string;
  sourceStatus: string;
  attention: ObligationAgendaAttention;
  detail: string;
  drillThrough?: string | null;
}

export interface ObligationAgendaTotal {
  category: string;
  currency: string;
  itemCount: number;
  expectedAmount: number;
  settledAmount: number;
  outstandingAmount: number;
  pastDueOutstandingAmount: number;
}

export interface ObligationAgenda {
  asOf: string;
  horizonDays: number;
  dueSoonDays: number;
  ledgerBookId?: string | null;
  status: "Current" | "Partial" | "Unavailable" | (string & {});
  statusDetail: string;
  sources: ObligationAgendaSource[];
  items: ObligationAgendaItem[];
  totals: ObligationAgendaTotal[];
  warnings: string[];
  generatedAt: string;
}
