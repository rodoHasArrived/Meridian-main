import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  ArrangementCallScenarioRequest,
  ArrangementPrepaymentScenarioRequest,
  FinancialArrangementCallScenarios,
  FinancialArrangementComparison,
  FinancialArrangementFixingInventory,
  FinancialArrangementPrepaymentScenario,
  FinancialArrangementComparisonRequest,
  FinancialArrangementPreview,
  FinancialArrangementPreviewRequest,
  FinancialArrangementTemplate
} from "@/types/financial-arrangement.types";

/** Supported arrangement templates with their accepted components and stated limitations. */
export function listFinancialArrangementTemplates(options: ApiRequestOptions = {}): Promise<FinancialArrangementTemplate[]> {
  return apiGetJson<FinancialArrangementTemplate[]>(UI_API_ROUTES.FinancialArrangementTemplates, { ...options, allowDevelopmentFallback: false });
}

/** Hypothetical calculation through the shared contractual engine; never stores, posts or originates. */
export function previewFinancialArrangement(request: FinancialArrangementPreviewRequest, options: ApiRequestOptions = {}): Promise<FinancialArrangementPreview> {
  return apiPostJson<FinancialArrangementPreview>(UI_API_ROUTES.FinancialArrangementPreview, request, { ...options, allowDevelopmentFallback: false });
}

/** Same-currency analytical comparison; the discounted value is not fair value. */
export function compareFinancialArrangements(request: FinancialArrangementComparisonRequest, options: ApiRequestOptions = {}): Promise<FinancialArrangementComparison> {
  return apiPostJson<FinancialArrangementComparison>(UI_API_ROUTES.FinancialArrangementComparison, request, { ...options, allowDevelopmentFallback: false });
}

/** To-maturity projection beside each hypothetical call; never exercises, records or values the option. */
export function previewFinancialArrangementCallScenarios(request: ArrangementCallScenarioRequest, options: ApiRequestOptions = {}): Promise<FinancialArrangementCallScenarios> {
  return apiPostJson<FinancialArrangementCallScenarios>(UI_API_ROUTES.FinancialArrangementCallScenarios, request, { ...options, allowDevelopmentFallback: false });
}

/** Reference-rate observations a floating arrangement needs, and whether each is observed or curve-covered. */
export function listFinancialArrangementFixingRequirements(request: FinancialArrangementPreviewRequest, options: ApiRequestOptions = {}): Promise<FinancialArrangementFixingInventory> {
  return apiPostJson<FinancialArrangementFixingInventory>(UI_API_ROUTES.FinancialArrangementFixingRequirements, request, { ...options, allowDevelopmentFallback: false });
}

/** Contractual projection beside stated hypothetical prepayments; never prepays, records or settles anything. */
export function previewFinancialArrangementPrepaymentScenario(request: ArrangementPrepaymentScenarioRequest, options: ApiRequestOptions = {}): Promise<FinancialArrangementPrepaymentScenario> {
  return apiPostJson<FinancialArrangementPrepaymentScenario>(UI_API_ROUTES.FinancialArrangementPrepaymentScenario, request, { ...options, allowDevelopmentFallback: false });
}
