import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  FinancialArrangementComparison,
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
