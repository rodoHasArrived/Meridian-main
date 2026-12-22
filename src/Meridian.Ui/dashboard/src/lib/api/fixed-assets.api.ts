// Client for the fixed-asset register and the month-end schedules that depreciate it
// (/api/ledger/fixed-assets). Runs create journal drafts for approval; nothing here posts.
import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { queryString } from "@/lib/endpoint-query-string";
import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export type DepreciationMethod = "StraightLine" | "DecliningBalance" | "UnitsOfProduction";
export type DepreciationCadence = "Monthly" | "Quarterly" | "SemiAnnually" | "Annually";

export interface FixedAssetBookScope { fundProfileId: string; ledgerBookId: string }

export interface FixedAssetPosition {
  assetId: string;
  displayName: string;
  currency: string;
  cost: number;
  salvageValue: number;
  inServiceDate: string;
  usefulLifeMonths: number;
  method: DepreciationMethod;
  decliningBalanceFactor: number;
  depreciatedThrough: string | null;
  retiredOn: string | null;
  recordedBefore: number;
  posted: number;
  awaitingPosting: number;
  withdrawn: number;
  netBookValue: number;
  remaining: number;
  chargedAfterRetirement: number;
  issue: string | null;
  registeredBy: string;
  registeredAtUtc: string;
  evidenceUri: string;
  revisions: { registeredBy: string; registeredAtUtc: string; evidenceUri: string; retiredOn: string | null; depreciatedThrough: string | null }[];
}

export interface DepreciationSchedule {
  scheduleId: string;
  version: number;
  entityId: string;
  cadence: DepreciationCadence;
  firstRunOn: string;
  endsOn: string | null;
  monthEnd: boolean;
  createdBy: string;
  createdAtUtc: string;
}

export interface DepreciationRun {
  occurrenceId: string;
  scheduleId: string;
  effectiveDate: string;
  state: string;
  amount: number;
  assetCount: number;
  journalEntryId: string | null;
  journalStatus: string | null;
  periodId: string | null;
  reason: string | null;
  lockOwner: string | null;
  reopenPath: string | null;
}

export interface FixedAssetWorkbench extends FixedAssetBookScope {
  currency: string;
  canManage: boolean;
  canSetUpScheduling: boolean;
  schedulingIssue: string | null;
  assets: FixedAssetPosition[];
  schedules: DepreciationSchedule[];
  runs: DepreciationRun[];
}

export interface RegisterFixedAssetRequest extends FixedAssetBookScope {
  asset: {
    assetId: string; displayName: string; currency: string; cost: number; salvageValue: number; inServiceDate: string;
    usefulLifeMonths: number; method: DepreciationMethod; decliningBalanceFactor: number;
  };
  evidenceUri: string;
  retiredOn?: string | null;
  depreciatedThrough?: string | null;
}

export interface DepreciationScheduleInput extends FixedAssetBookScope {
  entityId: string;
  cadence: DepreciationCadence;
  firstRunOn: string;
  endsOn: string | null;
  fundAccountId: string | null;
  evidence: Record<string, unknown>[];
}

export interface DepreciationPreviewRun {
  effectiveDate: string;
  windowStart: string | null;
  amount: number;
  earlierAmount: number;
  blocker: string | null;
  periodMissing: boolean;
  assets: { assetId: string; displayName: string; amount: number; earlierAmount: number; periods: number }[];
}

export interface DepreciationPreview { fingerprint: string; currency: string; scheduleId: string; runs: DepreciationPreviewRun[] }

const live = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });

export function getFixedAssets(scope: FixedAssetBookScope, options: ApiRequestOptions = {}) {
  return apiGetJson<FixedAssetWorkbench>(
    `${UI_API_ROUTES.LedgerFixedAssetDepreciation}${queryString({ fundProfileId: scope.fundProfileId, ledgerBookId: scope.ledgerBookId })}`, live(options));
}

/** Registers an asset, or records its retirement or earlier depreciation. Sending the same request again changes nothing. */
export function saveFixedAsset(request: RegisterFixedAssetRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<unknown>(UI_API_ROUTES.LedgerFixedAssetRegister, request, live(options));
}

export function previewDepreciationSchedule(input: DepreciationScheduleInput, options: ApiRequestOptions = {}) {
  return apiPostJson<DepreciationPreview>(UI_API_ROUTES.LedgerFixedAssetDepreciationPreview, input, live(options));
}

/** Retains exactly the reviewed schedule; the server refuses it when any reviewed amount has changed. */
export function retainDepreciationSchedule(input: DepreciationScheduleInput, previewFingerprint: string, options: ApiRequestOptions = {}) {
  return apiPostJson<DepreciationSchedule>(UI_API_ROUTES.LedgerFixedAssetDepreciationSchedules, { input, previewFingerprint }, live(options));
}

export function runDepreciationSchedule(schedule: DepreciationSchedule, scope: FixedAssetBookScope, options: ApiRequestOptions = {}) {
  return apiPostJson<{ state: string; summary: string }[]>(
    routeWithParam(UI_API_ROUTES.LedgerFixedAssetDepreciationRun, "scheduleId", schedule.scheduleId),
    { fundProfileId: scope.fundProfileId, ledgerBookId: scope.ledgerBookId, expectedVersion: schedule.version }, live(options));
}

/** One-time administrator setup. It refuses to replace recurring journals that existed and were lost. */
export function setUpRecurringJournals(options: ApiRequestOptions = {}) {
  return apiPostJson<unknown>(UI_API_ROUTES.LedgerJournalAutomationRecurringInitialize, {}, live(options));
}
