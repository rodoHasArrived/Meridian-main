import type { ApiRequestOptions } from "@/lib/api/http-client";

/** Route of a holdings study for one account, or for the whole book. */
export const scopedToAccount = (route: string, fundAccountId: string | null) =>
  fundAccountId ? `${route}?fundAccountId=${encodeURIComponent(fundAccountId)}` : route;
export const forRecord = (route: string, recordId: string) => route.replace("{recordId}", encodeURIComponent(recordId));
/** These describe the caller's own holdings, so none falls back to development fixtures. */
export const withoutFixtures = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });
