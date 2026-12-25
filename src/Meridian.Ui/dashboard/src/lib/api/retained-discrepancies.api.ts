/**
 * Client for `GET /api/quality/comparison/retained/{symbol}`: live cross-provider discrepancies the
 * host persisted for one symbol and UTC day of receipt. Mirrors `RetainedProviderDiscrepanciesResponse`
 * in `Meridian.Contracts.DataQuality`. A record exists only where providers disagreed beyond tolerance;
 * an empty day never proves agreement, and an hour the store did not cover is "not covered".
 */
import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { qualityRetainedDiscrepanciesEndpoint } from "@/lib/workstation-endpoints";

export interface RetainedProviderDiscrepancy {
  symbol: string; eventType: string; field: string; discrepancyType: string;
  provider1: string; provider2: string; value1: string; value2: string;
  relativeDifferencePercent?: number | null; tolerancePercent?: number | null; assetClass?: string | null;
  isInformational: boolean; severity: string;
  /** Provider event time; evidence only. */
  observedAt: string;
  /** Host receipt time (one clock for day files, hours and coverage); absent on records retained before it was stamped. */
  recordedAt?: string | null;
}

/** Mirrors `RetainedDiscrepancyCoverage`: when the host was retaining this day, on its receipt clock. */
export interface RetainedDiscrepancyCoverage {
  known: boolean; firstCoveredAt?: string | null; lastCoveredAt?: string | null;
  intervals: Array<{ from: string; to: string }>;
  droppedCount: number; droppedHoursUtc: number[]; dayCapReached: boolean; dayCapReachedAt?: string | null;
}

export interface RetainedProviderDiscrepancies {
  symbol: string; utcDate: string; records: RetainedProviderDiscrepancy[];
  truncated: boolean; limit: number; retentionDays: number; retentionEnabled: boolean;
  /** Absent from hosts that predate coverage reporting. */
  coverage?: RetainedDiscrepancyCoverage | null;
}

/** The record's receipt time, falling back to its event time for records retained before receipt time was stamped. */
export function receivedAt(record: RetainedProviderDiscrepancy): string {
  return record.recordedAt ?? record.observedAt;
}

const isInstant = (value: unknown): value is string => typeof value === "string" && Number.isFinite(Date.parse(value));
const isOptionalInstant = (value: unknown) => value == null || isInstant(value);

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
    || !isInstant(record.observedAt) || (record.recordedAt != null && !isInstant(record.recordedAt))
    || new Date(receivedAt(record)).toISOString().slice(0, 10) !== utcDate)) {
    throw new Error("Retained discrepancies conflict with the requested day.");
  }
  const coverage = response.coverage;
  if (coverage != null && (typeof coverage.known !== "boolean" || !Array.isArray(coverage.intervals)
    || !Array.isArray(coverage.droppedHoursUtc) || typeof coverage.dayCapReached !== "boolean"
    || typeof coverage.droppedCount !== "number" || !Number.isFinite(coverage.droppedCount) || coverage.droppedCount < 0
    || !isOptionalInstant(coverage.firstCoveredAt) || !isOptionalInstant(coverage.lastCoveredAt) || !isOptionalInstant(coverage.dayCapReachedAt)
    || coverage.droppedHoursUtc.some(hour => !Number.isInteger(hour) || hour < 0 || hour > 23)
    || coverage.intervals.some(interval => !interval || !isInstant(interval.from) || !isInstant(interval.to)))) {
    throw new Error("The host returned an incomplete coverage record.");
  }
  return response;
}

/**
 * `none`: covered for the whole hour and nothing retained (still not proof of agreement).
 * `partial`: covered for part of the hour, or a discrepancy was dropped in it.
 * `uncovered`: the store was not retaining at all in that hour.
 * `truncated`: after the last record the host returned, so retained records there were not shown.
 */
export type AgreementHourState = "disagreement" | "informational" | "none" | "partial" | "uncovered" | "truncated";

export type AgreementHourCoverage = "full" | "partial" | "uncovered" | "unreported";

/**
 * `complete`: every retained record of the hour was returned. `cut`: the response ended inside the hour,
 * so its counts are a lower bound. `hidden`: the hour is after the cut-off, so none of its records were returned.
 */
export type AgreementHourTruncation = "complete" | "cut" | "hidden";

export interface AgreementHour {
  utcHour: number; state: AgreementHourState; alerts: number; informational: number; coverage: AgreementHourCoverage;
  /** True when the host reports that at least one discrepancy received in this hour was dropped, not kept. */
  dropped: boolean;
  truncation: AgreementHourTruncation;
}

const HOUR_MS = 3_600_000;

/** Covered milliseconds of each UTC hour of `utcDate`, with coverage cut off where the day cap first dropped a record. */
function coveredMilliseconds(utcDate: string, coverage: RetainedDiscrepancyCoverage): number[] {
  const dayStart = Date.parse(`${utcDate}T00:00:00Z`);
  const cap = coverage.dayCapReachedAt ? Date.parse(coverage.dayCapReachedAt) : Number.POSITIVE_INFINITY;
  const covered = Array.from({ length: 24 }, () => 0);
  for (const interval of coverage.intervals) {
    const from = Date.parse(interval.from);
    const to = Math.min(Date.parse(interval.to), cap);
    for (let hour = 0; hour < 24; hour += 1) {
      const start = dayStart + hour * HOUR_MS;
      const overlap = Math.min(to, start + HOUR_MS) - Math.max(from, start);
      if (overlap > 0) covered[hour] += overlap;
    }
  }
  return covered;
}

/**
 * The UTC hour in which a truncated response stopped: the latest receipt hour among the returned records
 * (the host returns the oldest records first). -1 when the response was truncated before any record.
 */
export function truncationHour(records: readonly RetainedProviderDiscrepancy[]): number {
  let latest = Number.NEGATIVE_INFINITY;
  for (const record of records) latest = Math.max(latest, Date.parse(receivedAt(record)));
  return Number.isFinite(latest) ? new Date(latest).getUTCHours() : -1;
}

/**
 * Bins a day's retained discrepancies into 24 UTC hours of receipt. Without coverage (an older host)
 * empty hours are `none`, as before; with coverage, empty hours the store did not watch are `uncovered`
 * and hours it watched only in part, or dropped records in, are `partial`. When the response was
 * `truncated`, hours after the last returned record are `truncated` (their records were not shown) and the
 * hour the response stopped in is marked `cut`, whatever the coverage says.
 */
export function agreementHours(
  records: readonly RetainedProviderDiscrepancy[], coverage?: RetainedDiscrepancyCoverage | null, utcDate?: string, truncated = false
): AgreementHour[] {
  const hours: AgreementHour[] = Array.from({ length: 24 }, (_, utcHour) => ({
    utcHour, state: "none", alerts: 0, informational: 0, coverage: "unreported", dropped: false, truncation: "complete"
  }));
  for (const record of records) {
    const hour = hours[new Date(receivedAt(record)).getUTCHours()];
    if (record.isInformational) hour.informational += 1; else hour.alerts += 1;
  }
  if (coverage && utcDate) {
    const covered = coverage.known ? coveredMilliseconds(utcDate, coverage) : Array.from({ length: 24 }, () => 0);
    const dropped = new Set(coverage.known ? coverage.droppedHoursUtc : []);
    for (const hour of hours) {
      const share = covered[hour.utcHour];
      hour.dropped = dropped.has(hour.utcHour);
      hour.coverage = share <= 0 ? "uncovered" : share >= HOUR_MS && !hour.dropped ? "full" : "partial";
      if (hour.coverage === "uncovered" && hour.dropped) hour.coverage = "partial";
    }
  }
  if (truncated) {
    const cut = truncationHour(records);
    for (const hour of hours) hour.truncation = hour.utcHour > cut ? "hidden" : hour.utcHour === cut ? "cut" : "complete";
  }
  for (const hour of hours) {
    hour.state = hour.alerts > 0 ? "disagreement" : hour.informational > 0 ? "informational"
      : hour.truncation === "hidden" ? "truncated"
      : hour.coverage === "uncovered" ? "uncovered" : hour.coverage === "partial" ? "partial" : "none";
  }
  return hours;
}
