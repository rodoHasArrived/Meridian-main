import { apiGetJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { queryString } from "@/lib/endpoint-query-string";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { OperatorBooksBrief } from "@/types/operator-books-brief.types";

/** What changed in the books after `since`. Records no visit, and never served from a development fixture. */
export function getOperatorBooksBrief(since: string, fundAccountId: string | null | undefined, options: ApiRequestOptions = {}) {
  return apiGetJson<OperatorBooksBrief>(
    `${UI_API_ROUTES.WorkstationOperatorBooksBrief}${queryString({ since, fundAccountId: fundAccountId || undefined })}`,
    { ...options, allowDevelopmentFallback: false });
}
