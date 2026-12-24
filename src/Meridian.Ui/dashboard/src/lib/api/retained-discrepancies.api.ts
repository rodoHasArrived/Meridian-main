/**
 * Client for `GET /api/quality/comparison/retained/{symbol}`: live cross-provider discrepancies the
 * host persisted for one symbol and UTC day. Mirrors `RetainedProviderDiscrepanciesResponse` in
 * `Meridian.Contracts.DataQuality`. A record exists only where providers disagreed beyond tolerance;
 * an empty day never proves agreement.
 */
import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { qualityRetainedDiscrepanciesEndpoint } from "@/lib/workstation-endpoints";

export interface RetainedProviderDiscrepancy {
  symbol: string; eventType: string; field: string; discrepancyType: string;
  provider1: string; provider2: string; value1: string; value2: string;
  relativeDifferencePercent?: number | null; tolerancePercent?: number | null; assetClass?: string | null;
  isInformational: boolean; severity: string; observedAt: string;
}

export interface RetainedProviderDiscrepancies {
  symbol: string; utcDate: string; records: RetainedProviderDiscrepancy[];
  truncated: boolean; limit: number; retentionDays: number; retentionEnabled: boolean;
}

/** Rejects answers for a different symbol or day, or records outside that day, rather than showing them. */
export async function getRetainedDiscrepancies(
  symbol: string, utcDate: string, options: ApiRequestOptions = {}
): Promise<RetainedProviderDiscrepancies> {
  const trimmed = symbol.trim();
  if (!trimmed) throw new Error("A market-data symbol is required.");
  if (!/^\d{4}-\d{2}-\d{2}$/.test(utcDate)) throw new Error("The day must use the yyyy-MM-dd format.");
  const response = await apiGetJson<RetainedProviderDiscrepancies>(
    qualityRetainedDiscrepanciesEndpoint(trimmed, utcDate), { ...options, allowDevelopmentFallback: false });
  if (!response || response.symbol?.toUpperCase() !== trimmed.toUpperCase() || response.utcDate !== utcDate) {
    throw new Error("The host answered for a different symbol or day.");
  }
  if (!Array.isArray(response.records) || typeof response.truncated !== "boolean" || typeof response.retentionEnabled !== "boolean") {
    throw new Error("The host returned an incomplete retained-discrepancy record.");
  }
  if (response.records.some(record => !record || typeof record.isInformational !== "boolean" || !record.provider1 || !record.provider2
    || !Number.isFinite(Date.parse(record.observedAt)) || new Date(record.observedAt).toISOString().slice(0, 10) !== utcDate)) {
    throw new Error("Retained discrepancies conflict with the requested day.");
  }
  return response;
}

export type AgreementHourState = "disagreement" | "informational" | "none";

export interface AgreementHour { utcHour: number; state: AgreementHourState; alerts: number; informational: number }

/** Bins a day's retained discrepancies into 24 UTC hours. "none" means nothing retained, not agreement. */
export function agreementHours(records: readonly RetainedProviderDiscrepancy[]): AgreementHour[] {
  const hours: AgreementHour[] = Array.from({ length: 24 }, (_, utcHour) => ({ utcHour, state: "none", alerts: 0, informational: 0 }));
  for (const record of records) {
    const hour = hours[new Date(record.observedAt).getUTCHours()];
    if (record.isInformational) hour.informational += 1; else hour.alerts += 1;
  }
  for (const hour of hours) hour.state = hour.alerts > 0 ? "disagreement" : hour.informational > 0 ? "informational" : "none";
  return hours;
}
