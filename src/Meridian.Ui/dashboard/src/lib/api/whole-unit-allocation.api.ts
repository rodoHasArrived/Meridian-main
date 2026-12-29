// Client for the whole-unit allocation preview. It sizes trades against cash, so it never falls back to development fixtures.
import { apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { WholeUnitAllocationPreviewRequest, WholeUnitAllocationPreviewResult } from "@/types/whole-unit-allocation";

export function previewWholeUnitAllocation(request: WholeUnitAllocationPreviewRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<WholeUnitAllocationPreviewResult>(UI_API_ROUTES.PortfolioWholeUnitAllocationPreview, request,
    { ...options, allowDevelopmentFallback: false });
}
