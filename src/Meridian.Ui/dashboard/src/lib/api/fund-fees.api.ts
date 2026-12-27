// Client for scheduled management fees, performance fees and fund expenses (/api/ledger/fund-fees).
// Runs create journal drafts for approval; nothing here posts.
import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import type { DepreciationCadence } from "@/lib/api/fixed-assets.api";
import { queryString } from "@/lib/endpoint-query-string";
import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export type FundFeeKind = "management-fee-accrual" | "performance-fee-accrual" | "fund-expense-accrual";
export interface FundFeeBookScope { fundProfileId: string; ledgerBookId: string }

export interface FundFeeTerms {
  ratePercent: number | null;
  yearBasisDays: number | null;
  highWaterMark: number | null;
  /** The close the mark was measured at. */
  highWaterMarkDate: string | null;
  /** The day the opening balance is posted, when the mark was measured before the books start. */
  openingBalanceDate: string | null;
  hurdleAmount: number | null;
  crystallize: boolean;
  annualAmount: number | null;
  expenseId: string | null;
}

export interface FundFeeSchedule {
  scheduleId: string;
  version: number;
  kind: FundFeeKind;
  entityId: string;
  /** Daily and Weekly exist only on schedules created through the API; this page does not offer them. */
  cadence: DepreciationCadence | "Daily" | "Weekly";
  monthEnd: boolean;
  firstRunOn: string;
  /** The last date it may run; before firstRunOn when it was ended before any run. */
  lastRunOn: string | null;
  accrueFrom: string | null;
  terms: FundFeeTerms;
  createdBy: string;
  createdAtUtc: string;
  endedBy: string | null;
  endedAtUtc: string | null;
  endReason: string | null;
}

export interface FundFeeRun {
  occurrenceId: string;
  scheduleId: string;
  kind: FundFeeKind;
  expenseId: string | null;
  effectiveDate: string;
  state: string;
  amount: number | null;
  reduces: boolean;
  basis: string | null;
  journalEntryId: string | null;
  journalStatus: string | null;
  periodId: string | null;
  reason: string | null;
  lockOwner: string | null;
  reopenPath: string | null;
}

export interface FundFeeWorkbench extends FundFeeBookScope {
  currency: string;
  canManage: boolean;
  canSetUpScheduling: boolean;
  schedulingIssue: string | null;
  schedules: FundFeeSchedule[];
  runs: FundFeeRun[];
}

export interface FundFeeScheduleInput extends FundFeeBookScope {
  entityId: string;
  kind: FundFeeKind;
  cadence: DepreciationCadence;
  firstRunOn: string;
  endsOn: string | null;
  accrueFrom: string | null;
  ratePercent: number | null;
  yearBasisDays: number | null;
  highWaterMark: number | null;
  /** The close the mark was measured at. */
  highWaterMarkDate: string | null;
  /** The day the opening balance is posted, when the mark was measured before the books start. */
  openingBalanceDate: string | null;
  hurdleAmount: number | null;
  crystallize: boolean;
  annualAmount: number | null;
  expenseId: string | null;
  fundAccountId: string | null;
  evidence: Record<string, unknown>[];
}

export interface FundFeePreviewRun {
  effectiveDate: string;
  windowStart: string | null;
  amount: number | null;
  reduces: boolean;
  certainty: "Exact" | "Estimate" | "AfterPreviousRun";
  basis: string | null;
  blocker: string | null;
  periodMissing: boolean;
}

export interface FundFeePreview { fingerprint: string; currency: string; warnings: string[]; runs: FundFeePreviewRun[] }

const live = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });
const scoped = (scope: FundFeeBookScope, schedule: FundFeeSchedule) =>
  ({ fundProfileId: scope.fundProfileId, ledgerBookId: scope.ledgerBookId, expectedVersion: schedule.version });

export function getFundFees(scope: FundFeeBookScope, options: ApiRequestOptions = {}) {
  return apiGetJson<FundFeeWorkbench>(
    `${UI_API_ROUTES.LedgerFundFees}${queryString({ fundProfileId: scope.fundProfileId, ledgerBookId: scope.ledgerBookId })}`, live(options));
}

export function previewFundFeeSchedule(input: FundFeeScheduleInput, options: ApiRequestOptions = {}) {
  return apiPostJson<FundFeePreview>(UI_API_ROUTES.LedgerFundFeePreview, input, live(options));
}

/** Retains exactly the reviewed schedule; the server refuses it when a reviewed amount has changed. */
export function retainFundFeeSchedule(input: FundFeeScheduleInput, previewFingerprint: string, options: ApiRequestOptions = {}) {
  return apiPostJson<FundFeeSchedule>(UI_API_ROUTES.LedgerFundFeeSchedules, { input, previewFingerprint }, live(options));
}

export function runFundFeeSchedule(schedule: FundFeeSchedule, scope: FundFeeBookScope, options: ApiRequestOptions = {}) {
  return apiPostJson<{ state: string; summary: string }[]>(
    routeWithParam(UI_API_ROUTES.LedgerFundFeeRun, "scheduleId", schedule.scheduleId), scoped(scope, schedule), live(options));
}

/** Keeps every run up to lastRunOn; null ends the schedule before any run. */
export function endFundFeeSchedule(schedule: FundFeeSchedule, scope: FundFeeBookScope, lastRunOn: string | null, reason: string, options: ApiRequestOptions = {}) {
  return apiPostJson<FundFeeSchedule>(
    routeWithParam(UI_API_ROUTES.LedgerFundFeeEnd, "scheduleId", schedule.scheduleId), { ...scoped(scope, schedule), lastRunOn, reason }, live(options));
}
