// Client for host-scoped statement reconciliation tolerance profiles. Profiles decide which statement
// differences become breaks, so reads never fall back to development fixtures.
import { ApiError } from "@/lib/api-errors";
import { apiGetJson, apiPostJson, apiPutJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  ApproveStatementToleranceRevisionRequest,
  CreateStatementToleranceProfileRequest,
  PreviewStatementToleranceProfileRequest,
  ReviseStatementToleranceProfileRequest,
  StatementToleranceImpactPreview,
  StatementToleranceProfile,
  StatementToleranceProfileCatalog,
  StatementToleranceProfileVersion,
  WithdrawStatementToleranceRevisionRequest
} from "@/types/statement-tolerance-profiles";

function profilePath(route: string, profileId: string) {
  return route.replace("{profileId}", encodeURIComponent(profileId));
}

export function getStatementToleranceProfileCatalog(options: ApiRequestOptions = {}) {
  return apiGetJson<StatementToleranceProfileCatalog>(UI_API_ROUTES.ReconciliationToleranceProfiles,
    { ...options, allowDevelopmentFallback: false });
}

export function getStatementToleranceProfileVersion(profileId: string, version: number, options: ApiRequestOptions = {}) {
  const path = profilePath(UI_API_ROUTES.ReconciliationToleranceProfileVersion, profileId)
    .replace("{version:int}", String(version));
  return apiGetJson<StatementToleranceProfileVersion>(path, { ...options, allowDevelopmentFallback: false });
}

export function createStatementToleranceProfile(request: CreateStatementToleranceProfileRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<StatementToleranceProfile>(UI_API_ROUTES.ReconciliationToleranceProfiles, request, options);
}

export function reviseStatementToleranceProfile(
  profileId: string,
  request: ReviseStatementToleranceProfileRequest,
  options: ApiRequestOptions = {}
) {
  return apiPutJson<StatementToleranceProfile>(profilePath(UI_API_ROUTES.ReconciliationToleranceProfileById, profileId), request, options);
}

export function previewStatementToleranceProfile(
  profileId: string,
  request: PreviewStatementToleranceProfileRequest,
  options: ApiRequestOptions = {}
) {
  return apiPostJson<StatementToleranceImpactPreview>(
    profilePath(UI_API_ROUTES.ReconciliationToleranceProfilePreview, profileId), request, options);
}

/** Approves the pending loosening; the approver must not be the person who proposed it. */
export function approveStatementToleranceRevision(
  profileId: string,
  request: ApproveStatementToleranceRevisionRequest,
  options: ApiRequestOptions = {}
) {
  return apiPostJson<StatementToleranceProfile>(
    profilePath(UI_API_ROUTES.ReconciliationToleranceProfileApprove, profileId), request, options);
}

/** Withdraws the pending loosening; the current version stays in use. */
export function withdrawStatementToleranceRevision(
  profileId: string,
  request: WithdrawStatementToleranceRevisionRequest,
  options: ApiRequestOptions = {}
) {
  return apiPostJson<StatementToleranceProfile>(
    profilePath(UI_API_ROUTES.ReconciliationToleranceProfileWithdraw, profileId), request, options);
}

/** The store's refusal code (`stale_version`, `loosening_not_acknowledged`, `self_approval`, ...), when the error carries one. */
export function statementToleranceProfileErrorCode(error: unknown): string | null {
  if (!(error instanceof ApiError) || !error.responseBody) return null;
  try {
    const body = JSON.parse(error.responseBody) as { code?: unknown };
    return typeof body.code === "string" ? body.code : null;
  } catch {
    return null;
  }
}
