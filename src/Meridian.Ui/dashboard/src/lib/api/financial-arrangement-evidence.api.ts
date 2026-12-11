import { apiPostBlob, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { FinancialArrangementPreviewRequest } from "@/types/financial-arrangement.types";
import type { FinancialArrangementEvidenceReplay } from "@/types/financial-arrangement-evidence.types";

/** Preserve all server-issued package bytes, including financial decimal precision. */
export function exportFinancialArrangementEvidence(request: FinancialArrangementPreviewRequest, options: ApiRequestOptions = {}): Promise<Blob> {
  return apiPostBlob(UI_API_ROUTES.FinancialArrangementEvidenceExport, request, { ...options, allowDevelopmentFallback: false });
}

/** Send imported JSON unchanged; only the server validates and reproduces its economics. */
export function replayFinancialArrangementEvidence(packageJson: string, options: ApiRequestOptions = {}): Promise<FinancialArrangementEvidenceReplay> {
  return apiPostJson<FinancialArrangementEvidenceReplay>(UI_API_ROUTES.FinancialArrangementEvidenceReplay, { packageJson }, { ...options, allowDevelopmentFallback: false });
}
