import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { DefineSecurityCurveRequest, PublishSecurityCurveRequest, SecurityCurveDefinition, SecurityCurveVersion, SecurityCurveVersionSummary } from "@/types/security-curves.types";

const versionsPath = (id: string) => UI_API_ROUTES.SecurityMasterCurveVersions.replace("{curveId:guid}", encodeURIComponent(id));
export function listSecurityCurves(options: ApiRequestOptions = {}): Promise<SecurityCurveDefinition[]> {
  return apiGetJson(UI_API_ROUTES.SecurityMasterCurves, { ...options, allowDevelopmentFallback: false });
}
export function listSecurityCurveVersions(curveId: string, options: ApiRequestOptions = {}): Promise<SecurityCurveVersion[]> {
  return apiGetJson(versionsPath(curveId), { ...options, allowDevelopmentFallback: false });
}
export function defineSecurityCurve(request: DefineSecurityCurveRequest, options: ApiRequestOptions = {}): Promise<SecurityCurveDefinition> {
  return apiPostJson(UI_API_ROUTES.SecurityMasterCurves, request, { ...options, allowDevelopmentFallback: false });
}
export function publishSecurityCurve(request: PublishSecurityCurveRequest, options: ApiRequestOptions = {}): Promise<SecurityCurveVersion> {
  return apiPostJson(versionsPath(request.curveId), request, { ...options, allowDevelopmentFallback: false });
}
export function listSecurityCurveSummaries(curveId: string, options: ApiRequestOptions = {}): Promise<SecurityCurveVersionSummary[]> {
  return apiGetJson(versionsPath(curveId) + "?summaries=true", { ...options, allowDevelopmentFallback: false });
}
export async function getSecurityCurveVersion(summary: SecurityCurveVersionSummary, options: ApiRequestOptions = {}): Promise<SecurityCurveVersion> {
  const path = UI_API_ROUTES.SecurityMasterCurveVersion.replace("{curveId:guid}", encodeURIComponent(summary.curveId))
    .replace("{version:long}", String(summary.version));
  const row = await apiGetJson<SecurityCurveVersion>(path, { ...options, allowDevelopmentFallback: false });
  if (row.curveId !== summary.curveId || row.curveVersionId !== summary.curveVersionId ||
      row.version !== summary.version || row.contentSha256 !== summary.contentSha256 ||
      row.asOf !== summary.asOf || row.recordedAt !== summary.recordedAt || row.points.length !== summary.pointCount) {
    throw new Error("The retained version does not match the selected history. Reload curves.");
  }
  return row;
}
