import type { StrategyRunMonitoring, StrategyRunObservation } from "@/types";

export interface Checkpoint {
  at: string;
  observation?: StrategyRunObservation;
}

const id = (value: unknown) => typeof value === "string" && value.trim().length > 0;
const count = (value: number) => Number.isSafeInteger(value) && value >= 0;

// Compare DateTimeOffset values without rounding the final four .NET ticks to milliseconds.
// Send the original timestamp to the server, including its offset.
function instant(value: string): bigint | null {
  if (typeof value !== "string") return null;
  const match = /^(\d{4}-\d\d-\d\d)T(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d(?:\.(\d{1,7}))?(?:Z|[+-](?:(?:0\d|1[0-3]):[0-5]\d|14:00))$/.exec(value);
  const ms = Date.parse(value);
  if (!match || !Number.isFinite(ms) || !Number.isFinite(Date.parse(match[1]))
    || new Date(match[1]).toISOString().slice(0, 10) !== match[1]) return null;
  return BigInt(ms) * 10000n + BigInt((match[2] ?? "").slice(3).padEnd(4, "0"));
}

function validObservation(row: StrategyRunObservation, runId: string, until: bigint): boolean {
  const at = instant(row?.observedAt);
  return at !== null && at <= until && row.runId === runId && id(row.observationId) && id(row.activationId)
    && instant(row.activationStartedAt) !== null && count(row.sequence) && row.sequence > 0
    && typeof row.describesWholeAccount === "boolean" && typeof row.resumesRun === "boolean"
    && [row.fillCount, row.openPositions, row.ordersPlaced, row.ordersRefused].every(count)
    && [row.equity, row.maxDrawdown, row.maxDrawdownFraction].every(Number.isFinite);
}

function validLimits({ tolerance, sameStrategyVersion }: StrategyRunMonitoring) {
  if (!tolerance || (sameStrategyVersion != null && typeof sameStrategyVersion !== "boolean")) return false;
  const { lossTolerance, maxDrawdown, exceeded } = tolerance;
  if (lossTolerance != null && !Number.isFinite(lossTolerance)) return false;
  if (maxDrawdown != null && !Number.isFinite(maxDrawdown)) return false;
  return exceeded == null || (typeof exceeded === "boolean" && lossTolerance != null && maxDrawdown != null);
}

export function isMonitoring(value: unknown, runId: string): value is StrategyRunMonitoring {
  const reading = value as StrategyRunMonitoring | null;
  if (!reading || reading.runId !== runId || !id(reading.strategyId) || !["Paper", "Live"].includes(reading.runMode)) return false;
  const until = instant(reading.asOf);
  return until !== null && id(reading.activity?.status) && validLimits(reading) && id(reading.summary)
    && count(reading.unreadableRecords) && count(reading.observationCount)
    && Array.isArray(reading.observations) && reading.observationCount >= reading.observations.length
    && reading.observations.every(row => validObservation(row, runId, until))
    && new Set(reading.observations.map(row => row.observationId)).size === reading.observations.length
    && Array.isArray(reading.measures) && reading.measures.every(m => id(m?.code) && id(m.label))
    && Array.isArray(reading.findings) && reading.findings.every(f => {
      if (!id(f?.code) || !id(f.summary) || !id(f.detail)) return false;
      if (f.since == null) return true;
      const since = instant(f.since);
      return since !== null && since <= until;
    });
}

function sameObservation(left: StrategyRunObservation, right: StrategyRunObservation) {
  const keys = new Set([...Object.keys(left), ...Object.keys(right)] as (keyof StrategyRunObservation)[]);
  for (const key of keys) {
    if (key === "observedAt" || key === "activationStartedAt" || key === "lastMarketEventAt") {
      if (left[key] !== right[key] && (!left[key] || !right[key] || instant(left[key]) !== instant(right[key]))) return false;
    } else if (left[key] !== right[key]) return false;
  }
  return true;
}

export function matchesCheckpoint(value: unknown, latest: StrategyRunMonitoring, point: Checkpoint): value is StrategyRunMonitoring {
  if (!isMonitoring(value, latest.runId) || value.strategyId !== latest.strategyId || value.runMode !== latest.runMode
    || instant(value.asOf) !== instant(point.at) || !["unknown", "ended"].includes(value.activity.status)) return false;
  // Retained observations are append-only. Never explain two incompatible copies as a change in behaviour.
  const byId = new Map(latest.observations.map(row => [row.observationId, row]));
  for (const row of value.observations) {
    const shared = byId.get(row.observationId);
    if (shared && !sameObservation(shared, row)) return false;
  }
  const selected = point.observation;
  return value.observations.some(row => instant(row.observedAt) === instant(point.at)
    && (!selected || (row.observationId === selected.observationId && row.activationId === selected.activationId
      && row.sequence === selected.sequence)));
}

// A finding can outlive the 30 listed rows. Its date can also match several observations.
// In that case the service can still read the run, but no one row explains the finding.
export function atCheckpoint(reading: StrategyRunMonitoring, point?: Checkpoint): StrategyRunObservation | null {
  if (!point) return reading.observations[0] ?? null;
  if (point.observation) return reading.observations.find(row => row.observationId === point.observation?.observationId) ?? null;
  const rows = reading.observations.filter(row => instant(row.observedAt) === instant(point.at));
  return rows.length === 1 ? rows[0] : null;
}

export function validCoverage(row: StrategyRunObservation) {
  return count(row.fillsWithReportedCommission) && row.fillsWithReportedCommission <= row.fillCount;
}

export function orderCount(value: number) {
  return count(value) ? value : null;
}

/** Subtract only monotone cumulative counts from the same activation. Never subtract balances or order snapshots. */
export function fillInterval(before: StrategyRunObservation, after: StrategyRunObservation) {
  if (!validCoverage(before) || !validCoverage(after) || before.runId !== after.runId || before.activationId !== after.activationId
    || before.activationStartedAt !== after.activationStartedAt || before.sequence >= after.sequence
    || instant(before.observedAt)! >= instant(after.observedAt)!
    || before.kind === "ended" || before.kind === "failed" || after.kind === "failed") return null;
  const fills = after.fillCount - before.fillCount;
  const reported = after.fillsWithReportedCommission - before.fillsWithReportedCommission;
  return fills >= 0 && reported >= 0 && reported <= fills ? { fills, reported } : null;
}
