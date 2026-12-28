import { apiPostBlob, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { ArrangementValuation, ArrangementValuationRequest } from "@/types/financial-arrangement-financials.types";

export const saveValuationEvidence = (request: ArrangementValuationRequest, options: ApiRequestOptions = {}) =>
  apiPostBlob(UI_API_ROUTES.FinancialArrangementValuationExport, request, { ...options, allowDevelopmentFallback: false });

export const verifyValuationEvidence = (packageJson: string, options: ApiRequestOptions = {}) =>
  apiPostJson<{ content: { valuation: ArrangementValuation; methodVersion: string }; contentHash: string }>(
    UI_API_ROUTES.FinancialArrangementValuationReplay, { packageJson }, { ...options, allowDevelopmentFallback: false });
