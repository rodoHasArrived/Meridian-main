import type { LedgerAmountScope } from "./ledger-amount-proof";
import type { AmountPassportReference } from "./amount-passport";

/** Retained ReportLedgerAmountBindingDto, projected from the certified run checkpoint. */
export interface ReportLedgerAmountBinding {
  amountId: string;
  subjectId: string;
  label: string;
  amount: number;
  amountText?: string | null;
  currency: string;
  scope: LedgerAmountScope;
  journalEntryIds: string[];
  ledgerEntryIds: string[];
  sourceSnapshotHash: string;
  /** Server-owned: whether this caller may open the amount's proof. Absent means denied. */
  proofAvailable?: boolean;
  amountPassport?: AmountPassportReference | null;
  /** API-only: the statement row this amount reproduces. */
  statementRow?: ReportAmountStatementRow | null;
  /** API-only: the retained comparative prior-period amount for the same row and measure. */
  comparativeAmountId?: string | null;
}

export interface ReportAmountStatementRow {
  statement: string;
  rowKey: string;
  measure: string;
  comparisonPeriodId?: string | null;
  capitalInvestorId?: string | null;
}
