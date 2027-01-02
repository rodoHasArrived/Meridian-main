// Security Master passport-workbench and review-queue route helpers, split out of
// workstation-endpoints.ts to keep it under the 2,000-line ratchet. Re-exported from there.
import { UI_API_ROUTES } from "./ui-api-routes.generated";

/**
 * Passport Workbench governed-write routes. Each carries a `{securityId:guid}` path segment that is
 * authoritative server-side, so the helpers substitute it explicitly rather than relying on the body.
 */
function securityMasterWorkbenchPath(route: string, securityId: string): string {
  return route.replace("{securityId:guid}", encodeURIComponent(securityId));
}

export function securityMasterBondReadinessEndpoint(securityId: string, asOf: string, knownAt: string, fundProfileId: string | null): string {
  const query = new URLSearchParams({ asOf, knownAt });
  if (fundProfileId !== null) query.set("fundProfileId", fundProfileId);
  return securityMasterWorkbenchPath(UI_API_ROUTES.WorkstationSecurityMasterBondReadiness, securityId) + "?" + query.toString();
}

export function securityMasterAssetClassDefinitionEndpoint(assetClass: string): string {
  return UI_API_ROUTES.SecurityMasterAssetClassDefinition.replace("{assetClass}", encodeURIComponent(assetClass));
}

/** Every asset class with its term fields and whether a create form can be built from them. */
export function securityMasterAssetClassesEndpoint(): string {
  return UI_API_ROUTES.SecurityMasterAssetClasses;
}

/** Contract dates needing attention in the next `days`, optionally for one account's positions. */
export function securityMasterContractNoticesEndpoint(filter: { days?: number; accountId?: string | null } = {}): string {
  const query = new URLSearchParams();
  if (filter.days) query.set("days", String(filter.days));
  if (filter.accountId) query.set("accountId", filter.accountId);
  const suffix = query.toString();
  return suffix ? `${UI_API_ROUTES.SecurityMasterContractNotices}?${suffix}` : UI_API_ROUTES.SecurityMasterContractNotices;
}

/** Records that used one revision of a security. */
export function securityMasterRevisionUsageEndpoint(securityId: string, version: number): string {
  return UI_API_ROUTES.SecurityMasterRevisionUsage
    .replace("{securityId:guid}", encodeURIComponent(securityId))
    .replace("{version:long}", encodeURIComponent(String(version)));
}

/** Governed security creation (review Priority 3): stages a new security as a creation draft. */
export function securityMasterWorkbenchCreateEndpoint(): string {
  return UI_API_ROUTES.SecurityMasterWorkbenchCreate;
}

export function securityMasterWorkbenchFieldEndpoint(securityId: string): string {
  return securityMasterWorkbenchPath(UI_API_ROUTES.SecurityMasterWorkbenchField, securityId);
}

export function securityMasterWorkbenchHistoricalIdentifierWindowEndpoint(securityId: string): string {
  return securityMasterWorkbenchPath(UI_API_ROUTES.SecurityMasterWorkbenchHistoricalIdentifierWindow, securityId);
}

export function securityMasterWorkbenchResolveConflictEndpoint(securityId: string): string {
  return securityMasterWorkbenchPath(UI_API_ROUTES.SecurityMasterWorkbenchResolveConflict, securityId);
}

export function securityMasterWorkbenchSubmitEndpoint(securityId: string): string {
  return securityMasterWorkbenchPath(UI_API_ROUTES.SecurityMasterWorkbenchSubmit, securityId);
}

export function securityMasterWorkbenchApproveEndpoint(securityId: string): string {
  return securityMasterWorkbenchPath(UI_API_ROUTES.SecurityMasterWorkbenchApprove, securityId);
}

export function securityMasterWorkbenchPublishEndpoint(securityId: string): string {
  return securityMasterWorkbenchPath(UI_API_ROUTES.SecurityMasterWorkbenchPublish, securityId);
}

/** How long a proposed correction would govern before a later recorded change ends it (ADR-034). */
export function securityMasterWorkbenchCorrectionWindowEndpoint(securityId: string, revisionId: string): string {
  return securityMasterWorkbenchPath(UI_API_ROUTES.SecurityMasterWorkbenchCorrectionWindow, securityId)
    .replace("{revisionId:guid}", encodeURIComponent(revisionId));
}

export function securityMasterWorkbenchDiscardEndpoint(securityId: string): string {
  return securityMasterWorkbenchPath(UI_API_ROUTES.SecurityMasterWorkbenchDiscard, securityId);
}

/** Review inbox: revisions awaiting action across every security (review P5/D1), or one security's. */
export function securityMasterWorkbenchPendingRevisionsEndpoint(states?: readonly string[], securityId?: string | null): string {
  const route = UI_API_ROUTES.SecurityMasterWorkbenchPendingRevisions;
  const query: string[] = [];
  if (states && states.length > 0) query.push(`state=${encodeURIComponent(states.join(","))}`);
  if (securityId) query.push(`securityId=${encodeURIComponent(securityId)}`);
  return query.length > 0 ? `${route}?${query.join("&")}` : route;
}

/** Held amendments (review A2), optionally narrowed to one security and one status (default Held). */
export function securityMasterHeldAmendmentsEndpoint(filter: { securityId?: string | null; status?: string | null } = {}): string {
  const query = new URLSearchParams();
  if (filter.securityId) query.set("securityId", filter.securityId);
  if (filter.status) query.set("status", filter.status);
  const suffix = query.toString();
  return suffix ? `${UI_API_ROUTES.SecurityMasterHeldAmendments}?${suffix}` : UI_API_ROUTES.SecurityMasterHeldAmendments;
}

export function securityMasterHeldAmendmentDiscardEndpoint(heldAmendmentId: string): string {
  return UI_API_ROUTES.SecurityMasterHeldAmendmentDiscard.replace("{heldAmendmentId:guid}", encodeURIComponent(heldAmendmentId));
}

/** Global exception queue (review D2); the server defaults the status to Open. */
export function securityMasterExceptionCasesEndpoint(status?: string | null): string {
  return status
    ? `${UI_API_ROUTES.SecurityMasterExceptionCases}?status=${encodeURIComponent(status)}`
    : UI_API_ROUTES.SecurityMasterExceptionCases;
}

export function securityMasterExceptionCasesSyncEndpoint(): string {
  return UI_API_ROUTES.SecurityMasterExceptionCasesSync;
}

export function securityMasterChangeBacklogEndpoint(): string {
  return UI_API_ROUTES.SecurityMasterChangeBacklog;
}

export function securityMasterRestatementReviewEndpoint(caseId: string): string {
  return UI_API_ROUTES.SecurityMasterRestatementReview.replace("{caseId:guid}", encodeURIComponent(caseId));
}

export function securityMasterExceptionCaseAssignEndpoint(caseId: string): string {
  return UI_API_ROUTES.SecurityMasterExceptionCaseAssign.replace("{caseId:guid}", encodeURIComponent(caseId));
}
