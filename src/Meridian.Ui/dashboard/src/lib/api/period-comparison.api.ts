// Prior-period comparisons for NAV, run attribution and the cash ladder (UX Phase E). All three return
// one shape (PeriodComparisonDto in Meridian.Contracts): a status, the two windows compared, lines with
// current, prior, change and change %, and notes on what the figures include. Amounts arrive as JSON
// numbers or decimal strings; they are kept as decimal text so the variance columns format them exactly.
import { isIsoDate } from "@/lib/reporting-periods";
import { getJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export type PeriodComparisonStatus = "Ready" | "Unavailable" | "Incompatible";

export interface PeriodComparisonWindow {
  label: string;
  start: string | null;
  end: string;
  isPartial: boolean;
}

export interface PeriodComparisonLine {
  key: string;
  label: string;
  current: string;
  prior: string;
  change: string;
  percentChange: string | null;
  isTotal: boolean;
}

export interface PeriodComparison {
  status: PeriodComparisonStatus;
  reason: string | null;
  subject: string;
  currency: string | null;
  /** What both sides were read from; null when the server does not say. */
  basis: string | null;
  current: PeriodComparisonWindow;
  baseline: PeriodComparisonWindow | null;
  lines: PeriodComparisonLine[];
  notes: string[];
  generatedAt: string;
}

type RawAmount = number | string;
interface RawLine extends Omit<PeriodComparisonLine, "current" | "prior" | "change" | "percentChange" | "isTotal"> {
  current: RawAmount; prior: RawAmount; change: RawAmount; percentChange: RawAmount | null; isTotal?: boolean;
}
type RawComparison = Omit<PeriodComparison, "lines" | "basis"> & { lines: RawLine[]; basis?: string | null };

function amountText(value: RawAmount | null | undefined, field: string): string {
  if (typeof value === "number" && Number.isFinite(value)) return String(value);
  if (typeof value === "string" && /^-?\d+(?:\.\d+)?$/.test(value.trim())) return value.trim();
  throw new Error(`The comparison response has an invalid ${field} amount.`);
}

/** Checks the response shape and normalises amounts to decimal text. */
export function normalizePeriodComparison(raw: RawComparison | null | undefined): PeriodComparison {
  if (!raw || !["Ready", "Unavailable", "Incompatible"].includes(raw.status) || !raw.current || !Array.isArray(raw.lines) || !Array.isArray(raw.notes)) {
    throw new Error("The comparison response is not a recognised prior-period comparison.");
  }
  return {
    ...raw,
    basis: raw.basis ?? null,
    lines: raw.lines.map((line) => ({
      key: line.key,
      label: line.label,
      current: amountText(line.current, "current"),
      prior: amountText(line.prior, "prior"),
      change: amountText(line.change, "change"),
      percentChange: line.percentChange === null || line.percentChange === undefined ? null : amountText(line.percentChange, "percent"),
      isTotal: Boolean(line.isTotal)
    }))
  };
}

function withQuery(path: string, query: Record<string, string | null | undefined>): string {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(query)) if (value) params.set(key, value);
  const suffix = params.toString();
  return suffix ? `${path}?${suffix}` : path;
}

interface FundAccountHeadline {
  interpretationVersion: number;
  source: "AccountBalanceSnapshot" | "Unestablished";
  fundProfileId: string;
  asOf: string;
  currency: string;
  amount: number | null;
  unavailableReason: string | null;
  observations: { asOfDate: string; accountId: string; snapshotId: string; source: string }[];
  /** Which accounts the amount leaves out, or counts without knowing their broker link. */
  notes?: string[] | null;
}

export async function getFundAccountHeadline(fundProfileId: string, options: ApiRequestOptions = {}) {
  const result = await getJson<{ workspace?: { accountHeadline?: FundAccountHeadline | null } }>(
    withQuery("/api/fund-structure/workspace-view", { fundProfileId }),
    { ...options, allowDevelopmentFallback: false }
  );
  const headline = result?.workspace?.accountHeadline;
  return headline?.interpretationVersion === 1 && Array.isArray(headline.observations) && headline.fundProfileId?.toLowerCase() === fundProfileId.toLowerCase()
    ? headline
    : null;
}

/** Ledger NAV now against NAV at a prior date (default: the end of the previous month). */
export async function getNavComparison(query: { fundProfileId: string; asOf?: string | null; baselineAsOf?: string | null; currency?: string | null }, options: ApiRequestOptions = {}) {
  const raw = await getJson<RawComparison>(withQuery(UI_API_ROUTES.FundStructureNavComparison, query), { ...options, allowDevelopmentFallback: false });
  const comparison = normalizePeriodComparison(raw);
  if (comparison.status === "Ready" && (!comparison.baseline || !isIsoDate(comparison.current.end)
      || !isIsoDate(comparison.baseline.end) || comparison.baseline.end >= comparison.current.end
      || (query.baselineAsOf && comparison.baseline.end !== query.baselineAsOf.slice(0, 10))
      || (query.currency && comparison.currency !== query.currency))) {
    throw new Error("The ledger comparison does not match the requested periods or currency.");
  }
  return comparison;
}

export interface FundNavLateJournal {
  journalEntryId: string;
  periodId: string;
  accountingTimestamp: string;
  recordedAt: string;
  description: string;
  /** Debits in the ledger book's currency, as decimal text. Not the journal's effect on NAV. */
  totalDebits: string;
}

/** NAV on one date from the journals recorded by now (current) and by an earlier day (baseline). */
export interface FundNavKnownOn extends PeriodComparison {
  /** Journals for the NAV date recorded after the known-on day; null when that could not be established. */
  lateJournalCount: number | null;
  /** The most recently recorded of them; empty when withheld. */
  lateJournals: FundNavLateJournal[];
  lateJournalsWithheld: boolean;
}

interface RawNavKnownOn {
  fundProfileId: string; navDate: string; knownOn: string; comparison: RawComparison;
  lateJournalCount: number | null; lateJournalsWithheld: boolean;
  lateJournals: (Omit<FundNavLateJournal, "totalDebits"> & { totalDebits: RawAmount })[];
}

/** Ledger NAV at `navDate` as recorded by now against as recorded by the end of `knownOn` (UTC). */
export async function getNavKnownOn(query: { fundProfileId: string; navDate: string; knownOn: string }, options: ApiRequestOptions = {}): Promise<FundNavKnownOn> {
  const raw = await getJson<RawNavKnownOn>(withQuery(UI_API_ROUTES.FundStructureNavKnownOn, query), { ...options, allowDevelopmentFallback: false });
  const comparison = normalizePeriodComparison(raw?.comparison);
  if (raw.fundProfileId?.toLowerCase() !== query.fundProfileId.toLowerCase() || raw.navDate !== query.navDate || raw.knownOn !== query.knownOn) {
    throw new Error("The NAV response does not match the requested fund or dates.");
  }
  // Without the count, "no later journals" would be a guess.
  if (!Array.isArray(raw.lateJournals) || (comparison.status === "Ready" && (!comparison.baseline || !Number.isInteger(raw.lateJournalCount)))) {
    throw new Error("The NAV response does not say which journals were recorded later.");
  }
  return {
    ...comparison,
    lateJournalCount: raw.lateJournalCount ?? null,
    lateJournalsWithheld: Boolean(raw.lateJournalsWithheld),
    lateJournals: raw.lateJournals.map((journal) => ({ ...journal, totalDebits: amountText(journal.totalDebits, "journal") }))
  };
}

/** A run's per-symbol P&L for the month containing `periodEnd` (default: its last day) against the month before. */
export async function getRunAttributionPeriodComparison(runId: string, periodEnd?: string | null, options: ApiRequestOptions = {}) {
  const path = UI_API_ROUTES.RunsAttributionPeriodComparison.replace("{runId}", encodeURIComponent(runId));
  const raw = await getJson<RawComparison>(withQuery(path, { periodEnd }), { ...options, allowDevelopmentFallback: false });
  return normalizePeriodComparison(raw);
}

/** Today's cash ladder against the ladder rebuilt as of a prior date (default: the end of the previous month). */
export async function getCashLadderComparison(query: { scenario?: string | null; horizonDays?: number; bucketDays?: number; minimumCash?: number | null; fundAccountId?: string | null; baselineAsOf?: string | null }, options: ApiRequestOptions = {}) {
  const raw = await getJson<RawComparison>(withQuery(UI_API_ROUTES.PortfolioCashLadderComparison, {
    scenario: query.scenario,
    horizonDays: query.horizonDays === undefined ? null : String(query.horizonDays),
    bucketDays: query.bucketDays === undefined ? null : String(query.bucketDays),
    minimumCash: query.minimumCash === undefined || query.minimumCash === null ? null : String(query.minimumCash),
    fundAccountId: query.fundAccountId,
    baselineAsOf: query.baselineAsOf
  }), { ...options, allowDevelopmentFallback: false });
  return normalizePeriodComparison(raw);
}

export interface FundNavTrendPoint {
  asOf: string;
  /** Ledger NAV at the end of that day, as decimal text. */
  totalNav: string;
  componentCount: number;
  /** Securities held long, short securities payable (positive), gross and net, as decimal text; null from an older server. */
  longExposure: string | null;
  shortExposure: string | null;
  grossExposure: string | null;
  netExposure: string | null;
}

export interface FundNavTrend {
  fundProfileId: string;
  subject: string;
  currency: string;
  points: FundNavTrendPoint[];
  notes: string[];
  generatedAt: string;
}

type ExposureField = "longExposure" | "shortExposure" | "grossExposure" | "netExposure";
type RawNavTrendPoint = Omit<FundNavTrendPoint, "totalNav" | ExposureField> & { totalNav: RawAmount } & Partial<Record<ExposureField, RawAmount | null>>;
type RawNavTrend = Omit<FundNavTrend, "points"> & { points: RawNavTrendPoint[] };

function optionalAmountText(value: RawAmount | null | undefined, field: string): string | null {
  return value === null || value === undefined ? null : amountText(value, field);
}

/** Ledger NAV at each recent month-end, ending with NAV now. */
export async function getNavTrend(query: { fundProfileId: string; months?: number; asOf?: string }, options: ApiRequestOptions = {}): Promise<FundNavTrend> {
  const raw = await getJson<RawNavTrend>(withQuery(UI_API_ROUTES.FundStructureNavTrend, {
    fundProfileId: query.fundProfileId,
    months: query.months === undefined ? null : String(query.months),
    asOf: query.asOf ?? null
  }), { ...options, allowDevelopmentFallback: false });
  if (!raw || !Array.isArray(raw.points) || !Array.isArray(raw.notes)) throw new Error("The NAV trend response is not recognised.");
  if (raw.fundProfileId?.toLowerCase() !== query.fundProfileId.toLowerCase()
      || raw.points.some((point, i) => !isIsoDate(point.asOf) || (i > 0 && point.asOf <= raw.points[i - 1]!.asOf))) {
    throw new Error("The NAV trend does not match the fund or its dates are ambiguous.");
  }
  return {
    ...raw,
    points: raw.points.map((point) => ({
      asOf: point.asOf,
      componentCount: point.componentCount,
      totalNav: amountText(point.totalNav, "NAV"),
      longExposure: optionalAmountText(point.longExposure, "long exposure"),
      shortExposure: optionalAmountText(point.shortExposure, "short exposure"),
      grossExposure: optionalAmountText(point.grossExposure, "gross exposure"),
      netExposure: optionalAmountText(point.netExposure, "net exposure")
    }))
  };
}
