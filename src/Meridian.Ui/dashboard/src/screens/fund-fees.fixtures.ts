// Synthetic fund-fee records shaped like the server's camelCase JSON, for tests only.
import type { FundFeePreview, FundFeeRun, FundFeeSchedule, FundFeeWorkbench } from "@/lib/api/fund-fees.api";
import { BOOK_ID } from "@/screens/accounting-trial-balance-file.fixtures";

export const feeSchedule = (overrides: Partial<FundFeeSchedule> = {}): FundFeeSchedule => ({
  scheduleId: "fund-fee:1:management-fee-accrual:20261031:1", version: 1, kind: "management-fee-accrual", entityId: "entity-1", cadence: "Monthly", monthEnd: true,
  firstRunOn: "2026-10-31", lastRunOn: null, accrueFrom: null,
  terms: { ratePercent: 2, yearBasisDays: 365, highWaterMark: null, highWaterMarkDate: null, openingBalanceDate: null, hurdleAmount: null, crystallize: false, annualAmount: null, expenseId: null },
  createdBy: "controller", createdAtUtc: "2026-10-01T09:00:00Z", endedBy: null, endedAtUtc: null, endReason: null, ...overrides
});

export const performanceTerms: FundFeeSchedule["terms"] = {
  ...feeSchedule().terms, ratePercent: 20, yearBasisDays: null, highWaterMark: 10000000, highWaterMarkDate: "2025-12-31", openingBalanceDate: "2026-01-01", hurdleAmount: 0
};

export const feeRun = (overrides: Partial<FundFeeRun> = {}): FundFeeRun => ({
  occurrenceId: "occurrence-1", scheduleId: feeSchedule().scheduleId, kind: "management-fee-accrual", expenseId: null, effectiveDate: "2026-10-31", state: "Drafted",
  amount: 16986.3, reduces: false, basis: "rate 0.02 on net assets 10000000.00 at 2026-09-30", journalEntryId: "journal-1", journalStatus: "Draft",
  periodId: "period-10", reason: null, lockOwner: null, reopenPath: null, ...overrides
});

export const feeWorkbench = (overrides: Partial<FundFeeWorkbench> = {}): FundFeeWorkbench => ({
  fundProfileId: "fund-alpha", ledgerBookId: BOOK_ID, currency: "USD", canManage: true, canSetUpScheduling: false, schedulingIssue: null, schedules: [], runs: [], ...overrides
});

export const feePreview = (overrides: Partial<FundFeePreview["runs"][number]> = {}, warnings: string[] = []): FundFeePreview => ({
  fingerprint: "fingerprint-1", currency: "USD", warnings,
  runs: [
    { effectiveDate: "2026-10-31", windowStart: "2026-10-01", amount: 16986.3, reduces: false, certainty: "Exact", basis: "rate 0.02 on net assets", blocker: null, periodMissing: false, ...overrides },
    { effectiveDate: "2026-11-30", windowStart: "2026-11-01", amount: null, reduces: false, certainty: "AfterPreviousRun", basis: null, blocker: null, periodMissing: false }
  ]
});
