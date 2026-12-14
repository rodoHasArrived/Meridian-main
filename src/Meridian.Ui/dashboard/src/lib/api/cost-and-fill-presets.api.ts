// Client for host-scoped cost and fill presets. Presets decide what simulated runs charge for
// commission, slippage and market impact, so reads never fall back to development fixtures.
import { ApiError } from "@/lib/api-errors";
import { apiGetJson, apiPostJson, apiPutJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  CostAndFillPreset,
  CostAndFillPresetCatalog,
  CreateCostAndFillPresetRequest,
  SetDefaultCostAndFillPresetRequest,
  UpdateCostAndFillPresetRequest
} from "@/types/cost-and-fill-presets";

export function getCostAndFillPresetCatalog(options: ApiRequestOptions = {}) {
  return apiGetJson<CostAndFillPresetCatalog>(UI_API_ROUTES.StrategyCostAndFillPresets,
    { ...options, allowDevelopmentFallback: false });
}

export function createCostAndFillPreset(request: CreateCostAndFillPresetRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<CostAndFillPreset>(UI_API_ROUTES.StrategyCostAndFillPresets, request, options);
}

export function updateCostAndFillPreset(
  presetId: string,
  request: UpdateCostAndFillPresetRequest,
  options: ApiRequestOptions = {}
) {
  const path = UI_API_ROUTES.StrategyCostAndFillPresetById.replace("{presetId}", encodeURIComponent(presetId));
  return apiPutJson<CostAndFillPreset>(path, request, options);
}

export function setDefaultCostAndFillPreset(request: SetDefaultCostAndFillPresetRequest, options: ApiRequestOptions = {}) {
  return apiPutJson<CostAndFillPreset>(UI_API_ROUTES.StrategyCostAndFillPresetDefault, request, options);
}

/** The store's refusal code (`stale_version`, `duplicate_name`, ...), when the error carries one. */
export function costAndFillPresetErrorCode(error: unknown): string | null {
  if (!(error instanceof ApiError) || !error.responseBody) return null;
  try {
    const body = JSON.parse(error.responseBody) as { code?: unknown };
    return typeof body.code === "string" ? body.code : null;
  } catch {
    return null;
  }
}
