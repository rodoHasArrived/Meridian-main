import type { LedgerPeriodStatus } from "@/types/workstation-6";

export type LedgerMonthCloseStatus = "NeedsWork" | "ReadyToLock" | "Locked";
export type LedgerMonthCloseCheckStatus = "Done" | "Open" | "NotChecked" | "NotNeeded";

export interface LedgerMonthClosePeriod {
  version?: string | null;
  periodId: string;
  label: string;
  startDate: string;
  endDate: string;
  status: LedgerPeriodStatus;
}

/** One thing the month needs. `count` can exceed the number of `items` listed. */
export interface LedgerMonthCloseCheck {
  key: string;
  status: LedgerMonthCloseCheckStatus;
  summary: string;
  count: number;
  items: string[];
}

export interface LedgerMonthCloseAccount {
  accountId: string;
  displayName: string;
  institution: string | null;
  entityId: string | null;
  checks: LedgerMonthCloseCheck[];
}

/** Amounts are plain decimal text and must stay exact. */
export interface LedgerMonthCloseTrialBalance {
  debits: string;
  credits: string;
  tied: boolean;
}

/** Everything one month of a ledger book still needs before it can be locked. */
export interface LedgerMonthClose {
  ledgerBookId: string;
  bookName: string;
  fundProfileId: string;
  currency: string;
  periods: LedgerMonthClosePeriod[];
  periodId: string | null;
  status: LedgerMonthCloseStatus;
  openChecks: number;
  accounts: LedgerMonthCloseAccount[];
  bookChecks: LedgerMonthCloseCheck[];
  trialBalance: LedgerMonthCloseTrialBalance | null;
  notes: string[];
  canManage: boolean;
}

export interface ExpectLedgerMonthStatementsRequest {
  accountId: string;
  periodId: string;
  datasets: string[];
}
