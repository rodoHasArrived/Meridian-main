/**
 * Client for `GET /api/quality/source-agreement/{symbol}`: what each streaming provider recorded
 * for one symbol on one UTC date and where compared observations differed beyond tolerance.
 */
import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { qualitySourceAgreementEndpoint } from "@/lib/workstation-endpoints";
import type { SourceAgreementEventType, SourceAgreementInputs, SourceAgreementResponse, SourceAgreementStatus } from "@/types/source-agreement.types";

const STATUSES: readonly SourceAgreementStatus[] = ["no-observations", "single-source", "no-concurrent-observations", "within-tolerance", "disagreement-recorded"];

/** Rejects answers for a different symbol, date or event type rather than showing them under this request. */
export async function getSourceAgreement(
  symbol: string, utcDate: string, eventType: SourceAgreementEventType, options: ApiRequestOptions & { utcHour?: number } = {}
): Promise<SourceAgreementResponse> {
  if (!symbol.trim()) throw new Error("A market-data symbol is required.");
  if (!/^\d{4}-\d{2}-\d{2}$/.test(utcDate)) throw new Error("The comparison date must use the yyyy-MM-dd format.");
  const { utcHour, ...request } = options;
  const response = await apiGetJson<SourceAgreementResponse>(
    qualitySourceAgreementEndpoint(symbol.trim(), utcDate, eventType, utcHour), { ...request, allowDevelopmentFallback: false }
  );
  if (!response || response.symbol?.toUpperCase() !== symbol.trim().toUpperCase() || response.utcDate !== utcDate || response.eventType !== eventType) {
    throw new Error("The host answered for a different symbol, date or event type.");
  }
  if (!STATUSES.includes(response.status) || !Array.isArray(response.providers) || !Array.isArray(response.disagreements) || !response.method) {
    throw new Error("The host returned an incomplete source-agreement record.");
  }
  // A truncated or malformed response must not turn a subset into an exportable population.
  const counts = [response.comparisonsPerformed, response.alertingDisagreementCount, response.informationalDifferenceCount];
  if (counts.some(count => !Number.isSafeInteger(count) || count < 0)
    || response.disagreementsReturned !== response.disagreements.length
    || response.disagreements.some(row => typeof row?.informational !== "boolean" || !row.provider1 || !row.provider2 || !row.field)
    || !Number.isFinite(Date.parse(response.comparedAt))) {
    throw new Error("The host returned incomplete comparison evidence.");
  }
  if (response.disagreements.some(row => row.inputs != null && (!validInputs(row.inputs)
    || !validInstant(row.observedAt) || new Date(row.observedAt).toISOString().slice(0, 10) !== utcDate))) {
    throw new Error("The host returned incomplete observation inputs.");
  }
  const alerts = response.disagreements.filter(row => !row.informational).length;
  if (alerts > response.alertingDisagreementCount || response.disagreements.length - alerts > response.informationalDifferenceCount
    || (response.alertingDisagreementCount > 0) !== (response.status === "disagreement-recorded")
    || (response.status === "within-tolerance" && response.comparisonsPerformed === 0)) {
    throw new Error("Comparison counts conflict with the recorded evidence.");
  }
  validateHours(response, utcHour);
  return response;
}

// A server ignoring the query must never make a day sample look like a complete hour.
function validateHours(response: SourceAgreementResponse, requested?: number) {
  const { hours, utcHour, disagreements } = response;
  if ((utcHour ?? undefined) !== requested || (requested != null && !hours)) {
    throw new Error("The host did not confirm the requested UTC hour.");
  }
  if (hours === undefined) return;
  const count = (value: number) => Number.isSafeInteger(value) && value >= 0;
  if (!Array.isArray(hours) || hours.length > 24 || hours.some((bin, index) =>
    !bin || !count(bin.utcHour) || bin.utcHour > 23 || (index > 0 && hours[index - 1].utcHour >= bin.utcHour)
    || !count(bin.alertCount) || !count(bin.informationalCount))
    || hours.reduce((sum, bin) => sum + bin.alertCount, 0) !== response.alertingDisagreementCount
    || hours.reduce((sum, bin) => sum + bin.informationalCount, 0) !== response.informationalDifferenceCount) {
    throw new Error("Hourly counts conflict with the retained day.");
  }

  const remaining = new Map(hours.map(bin => [bin.utcHour, { ...bin }]));
  for (const row of disagreements) {
    const instant = new Date(row.observedAt);
    const hour = instant.getUTCHours();
    const bin = remaining.get(hour);
    if (!bin || !/(Z|[+-]\d\d:\d\d)$/i.test(row.observedAt) || instant.toISOString().slice(0, 10) !== response.utcDate
      || (requested != null && hour !== requested)
      || --bin[row.informational ? "informationalCount" : "alertCount"] < 0) {
      throw new Error("Difference details conflict with their UTC hour.");
    }
  }
  if (!disagreements.length && hours.some(bin => (requested == null || bin.utcHour === requested)
    && bin.alertCount + bin.informationalCount > 0)) {
    throw new Error("Recorded differences are missing from the response.");
  }
}

function validInputs(pair: SourceAgreementInputs) {
  const decimal = (value: string) => typeof value === "string" && /^\d+(?:\.\d+)?$/.test(value);
  return typeof pair.triggerProvider === "string" && pair.triggerProvider.trim().length > 0
    && validInstant(pair.firstAt) && validInstant(pair.secondAt)
    && [pair.firstValue, pair.secondValue, pair.absoluteDifference, pair.separationMilliseconds].every(decimal);
}

function validInstant(value: string) {
  return typeof value === "string" && /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d\d:\d\d)$/.test(value)
    && Number.isFinite(Date.parse(value));
}
