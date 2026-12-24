import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { ExerciseNotice, ExerciseNoticeWatch, RecordExerciseNoticeRequest } from "@/types/exercise-notices.types";

const forSecurity = (route: string, securityId: string) => route.replace("{securityId:guid}", encodeURIComponent(securityId));

/** Every retained notice of one security. The server refuses the whole list when a record cannot be read. */
export function listExerciseNotices(securityId: string, options: ApiRequestOptions = {}): Promise<ExerciseNotice[]> {
  return apiGetJson<ExerciseNotice[]>(forSecurity(UI_API_ROUTES.SecurityMasterExerciseNotices, securityId), { ...options, allowDevelopmentFallback: false });
}

/** Records what a source document says. Repeating the same request returns the retained notice. */
export function recordExerciseNotice(securityId: string, request: RecordExerciseNoticeRequest, options: ApiRequestOptions = {}): Promise<ExerciseNotice> {
  return apiPostJson<ExerciseNotice>(forSecurity(UI_API_ROUTES.SecurityMasterExerciseNotices, securityId), request, { ...options, allowDevelopmentFallback: false });
}

/** Approves or rejects a notice once. The server refuses the operator who recorded it. */
export function decideExerciseNotice(securityId: string, noticeId: string, decision: { approve: boolean; reason: string | null }, options: ApiRequestOptions = {}): Promise<ExerciseNotice> {
  const route = forSecurity(UI_API_ROUTES.SecurityMasterExerciseNoticeDecision, securityId).replace("{noticeId:guid}", encodeURIComponent(noticeId));
  return apiPostJson<ExerciseNotice>(route, decision, { ...options, allowDevelopmentFallback: false });
}

/** Notice windows the retained terms declare over the next year. Reading them records nothing. */
export function getExerciseNoticeWindows(securityId: string, options: ApiRequestOptions = {}): Promise<ExerciseNoticeWatch> {
  const query = new URLSearchParams({ asOf: new Date().toISOString(), horizonDays: "366" });
  return apiGetJson<ExerciseNoticeWatch>(`${forSecurity(UI_API_ROUTES.ReferenceDataBondExerciseNotices, securityId)}?${query.toString()}`, { ...options, allowDevelopmentFallback: false });
}
