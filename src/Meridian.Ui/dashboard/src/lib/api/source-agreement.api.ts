/**
 * Client for `GET /api/quality/source-agreement/{symbol}`: what each streaming provider recorded
 * for one symbol on one UTC date and where simultaneous observations differed beyond tolerance.
 */
import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { qualitySourceAgreementEndpoint } from "@/lib/workstation-endpoints";
import type { SourceAgreementEventType, SourceAgreementResponse, SourceAgreementStatus } from "@/types/source-agreement.types";

const STATUSES: readonly SourceAgreementStatus[] = ["no-observations", "single-source", "no-concurrent-observations", "within-tolerance", "disagreement-recorded"];

/** Rejects answers for a different symbol, date or event type rather than showing them under this request. */
export async function getSourceAgreement(
  symbol: string, utcDate: string, eventType: SourceAgreementEventType, options: ApiRequestOptions = {}
): Promise<SourceAgreementResponse> {
  if (!symbol.trim()) throw new Error("A market-data symbol is required.");
  if (!/^\d{4}-\d{2}-\d{2}$/.test(utcDate)) throw new Error("The comparison date must use the yyyy-MM-dd format.");
  const response = await apiGetJson<SourceAgreementResponse>(
    qualitySourceAgreementEndpoint(symbol.trim(), utcDate, eventType), { ...options, allowDevelopmentFallback: false }
  );
  if (!response || response.symbol?.toUpperCase() !== symbol.trim().toUpperCase() || response.utcDate !== utcDate || response.eventType !== eventType) {
    throw new Error("The host answered for a different symbol, date or event type.");
  }
  if (!STATUSES.includes(response.status) || !Array.isArray(response.providers) || !Array.isArray(response.disagreements) || !response.method) {
    throw new Error("The host returned an incomplete source-agreement record.");
  }
  return response;
}
