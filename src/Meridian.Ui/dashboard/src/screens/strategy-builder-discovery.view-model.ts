// Decisions for the Strategy Builder's discovery panel: turning the form into a screen request,
// and reading a screen result for display. Pure functions; state lives in
// strategy-builder-discovery.state.ts.
import { formatAmountWithCode, formatNumber, formatPercent, VALUE_STATE_LABELS } from "@/lib/format";
import type {
  EdgarReportingPeriod,
  StrategyBuilderDiscoveryFact,
  StrategyBuilderDiscoveryFundamental,
  StrategyBuilderDiscoveryRunHistoryEntry,
  StrategyBuilderDiscoverySavedScreen,
  StrategyBuilderDiscoveryComparison,
  StrategyBuilderDiscoveryCriterion,
  StrategyBuilderDiscoveryDirection,
  StrategyBuilderDiscoveryMetric,
  StrategyBuilderDiscoveryMetricValue,
  StrategyBuilderDiscoveryMissingPolicy,
  StrategyBuilderDiscoveryPriceBasis,
  StrategyBuilderDiscoveryRankTerm,
  StrategyBuilderDiscoveryPortfolioRow,
  StrategyBuilderDiscoveryRequest,
  StrategyBuilderDiscoveryRow,
  StrategyBuilderDiscoveryStability
} from "@/types";

export const MAX_DISCOVERY_SYMBOLS = 500;
export const MAX_COMPARED = 8;

export interface DiscoveryMetricOption {
  value: StrategyBuilderDiscoveryMetric;
  label: string;
  /** Looks back over a number of stored bars. */
  windowed: boolean;
  /** Denominated in the instrument's currency; the threshold names one and nothing is converted. */
  currency: boolean;
  /** Reads a price level, which adjusted bars cannot give as of a past date. */
  level: boolean;
  /** Shown as a percentage. */
  fraction: boolean;
  /** Read, or calculated, from the issuer's EDGAR filings: the term names a reported concept. */
  reported?: boolean;
}

export const DISCOVERY_METRICS: readonly DiscoveryMetricOption[] = [
  { value: "TotalReturn", label: "Price return", windowed: true, currency: false, level: false, fraction: true },
  { value: "AnnualizedVolatility", label: "Annualised volatility", windowed: true, currency: false, level: false, fraction: true },
  { value: "MaxDrawdown", label: "Maximum drawdown", windowed: true, currency: false, level: false, fraction: true },
  { value: "DistanceFromHigh", label: "Distance from high", windowed: true, currency: false, level: false, fraction: true },
  { value: "MedianDollarVolume", label: "Median traded value", windowed: true, currency: true, level: false, fraction: false },
  { value: "TradedDayShare", label: "Share of days traded", windowed: true, currency: false, level: false, fraction: true },
  { value: "LastClose", label: "Last close", windowed: false, currency: true, level: true, fraction: false },
  { value: "TrailingDividendYield", label: "Trailing dividend yield", windowed: false, currency: false, level: true, fraction: true },
  { value: "ReportedFact", label: "Reported fact (EDGAR)", windowed: false, currency: false, level: false, fraction: false, reported: true },
  { value: "ReportedGrowth", label: "Reported growth (EDGAR)", windowed: false, currency: false, level: false, fraction: true, reported: true },
  { value: "ReportedRatio", label: "Ratio of reported facts (EDGAR)", windowed: false, currency: false, level: false, fraction: true, reported: true },
  { value: "EarningsYield", label: "Earnings yield (EDGAR EPS)", windowed: false, currency: false, level: true, fraction: true, reported: true }
];

/** Common issuer-reported values. Any us-gaap concept and reported unit may be typed. */
export const REPORTED_FACT_PRESETS: readonly { concept: string; unit: string; period: EdgarReportingPeriod; label: string }[] = [
  { concept: "NetIncomeLoss", unit: "USD", period: "Annual", label: "Net income (loss)" },
  { concept: "Revenues", unit: "USD", period: "Annual", label: "Revenues" },
  { concept: "EarningsPerShareDiluted", unit: "USD/shares", period: "Annual", label: "Diluted EPS" },
  { concept: "NetCashProvidedByUsedInOperatingActivities", unit: "USD", period: "Annual", label: "Operating cash flow" },
  { concept: "Assets", unit: "USD", period: "Instant", label: "Total assets" },
  { concept: "Liabilities", unit: "USD", period: "Instant", label: "Total liabilities" },
  { concept: "StockholdersEquity", unit: "USD", period: "Instant", label: "Stockholders' equity" }
];

/** Earnings-per-share concepts an earnings yield may read. Mirrors the server's list. */
export const EARNINGS_PER_SHARE_CONCEPTS: readonly { concept: string; label: string }[] = [
  { concept: "EarningsPerShareDiluted", label: "Diluted" },
  { concept: "EarningsPerShareBasic", label: "Basic" },
  { concept: "EarningsPerShareBasicAndDiluted", label: "Basic and diluted (one figure)" },
  { concept: "IncomeLossFromContinuingOperationsPerDilutedShare", label: "Diluted, continuing operations" },
  { concept: "IncomeLossFromContinuingOperationsPerBasicShare", label: "Basic, continuing operations" }
];

export const REPORTING_PERIOD_LABELS: Record<EdgarReportingPeriod, string> = {
  Annual: "Fiscal year",
  Quarterly: "Fiscal quarter",
  Instant: "Balance at a date"
};

/** The reported-fact fields a criterion or ranking draft carries. */
export interface ReportedFactDraft {
  concept: string;
  unit: string;
  period: EdgarReportingPeriod;
  /** What a ratio divides by, in the numerator's unit. */
  denominatorConcept: string;
  /** Divide by a balance at the period's end instead of an amount for the same period. */
  denominatorIsBalance: boolean;
}

/** A sensible starting concept when a fundamental metric is chosen; empty for other metrics. */
export function factDefaults(metric: StrategyBuilderDiscoveryMetric): Partial<ReportedFactDraft> {
  switch (metric) {
    case "ReportedFact": return { concept: "NetIncomeLoss", unit: "USD", period: "Annual" };
    case "ReportedGrowth": return { concept: "Revenues", unit: "USD", period: "Annual" };
    case "ReportedRatio": return { concept: "NetIncomeLoss", unit: "USD", period: "Annual", denominatorConcept: "Revenues", denominatorIsBalance: false };
    case "EarningsYield": return { concept: "EarningsPerShareDiluted", unit: "USD/shares", period: "Annual" };
    default: return {};
  }
}

const XBRL_CONCEPT = /^[A-Za-z0-9_.-]{1,200}$/;
const XBRL_UNIT = /^[A-Za-z0-9_./-]{1,200}$/;

/** The fact a draft names for a fundamental metric, or what is wrong with it. */
export function planFact(metric: StrategyBuilderDiscoveryMetric, draft: ReportedFactDraft, where: string): { ok: true; fact: StrategyBuilderDiscoveryFact } | { ok: false; error: string } {
  const concept = draft.concept.trim();
  const unit = draft.unit.trim();
  if (!XBRL_CONCEPT.test(concept)) return { ok: false, error: `${where} needs an XBRL concept such as NetIncomeLoss.` };
  if (!XBRL_UNIT.test(unit)) return { ok: false, error: `${where} needs the reported unit, such as USD or USD/shares.` };
  const fact: StrategyBuilderDiscoveryFact = { concept, unit, period: draft.period, taxonomy: "us-gaap" };
  if (metric === "EarningsYield") {
    if (!EARNINGS_PER_SHARE_CONCEPTS.some((item) => item.concept === concept)) return { ok: false, error: `${where}: an earnings yield reads an earnings-per-share concept.` };
    if (!/^[A-Z]{3}\/shares$/.test(unit)) return { ok: false, error: `${where}: an earnings yield needs a per-share unit such as USD/shares.` };
    return { ok: true, fact: { ...fact, period: "Annual" } };
  }
  if (metric === "ReportedRatio") {
    const denominator = draft.denominatorConcept.trim();
    if (!XBRL_CONCEPT.test(denominator)) return { ok: false, error: `${where} needs the XBRL concept to divide by, such as Revenues.` };
    return { ok: true, fact: { ...fact, denominator: { concept: denominator, unit, period: draft.denominatorIsBalance ? "Instant" : draft.period, taxonomy: "us-gaap" } } };
  }
  return { ok: true, fact };
}

export function metricOption(metric: StrategyBuilderDiscoveryMetric): DiscoveryMetricOption {
  return DISCOVERY_METRICS.find((option) => option.value === metric) ?? DISCOVERY_METRICS[0];
}

export interface CriterionDraft extends ReportedFactDraft {
  metric: StrategyBuilderDiscoveryMetric;
  comparison: StrategyBuilderDiscoveryComparison;
  /** As typed; percentages for fraction metrics. */
  value: string;
  upperValue: string;
  window: string;
  currency: string;
}

export interface RankDraft extends ReportedFactDraft {
  metric: StrategyBuilderDiscoveryMetric;
  direction: StrategyBuilderDiscoveryDirection;
  weight: string;
  window: string;
  currency: string;
}

export interface DiscoveryForm {
  symbolsText: string;
  allStoredSymbols: boolean;
  asOf: string;
  priceBasis: StrategyBuilderDiscoveryPriceBasis;
  barSource: string;
  missingData: StrategyBuilderDiscoveryMissingPolicy;
  criteria: CriterionDraft[];
  ranking: RankDraft[];
  permittedCurrencies: string;
  excludedIssuers: string;
  excludedSymbols: string;
}

export function createCriterionDraft(): CriterionDraft {
  return { metric: "TotalReturn", comparison: "AtLeast", value: "0", upperValue: "", window: "252", currency: "USD", concept: "NetIncomeLoss", unit: "USD", period: "Annual", denominatorConcept: "Revenues", denominatorIsBalance: false };
}

export function createRankDraft(): RankDraft {
  return { metric: "TotalReturn", direction: "HigherIsBetter", weight: "1", window: "252", currency: "USD", concept: "Revenues", unit: "USD", period: "Annual", denominatorConcept: "Revenues", denominatorIsBalance: false };
}

export function createDiscoveryForm(asOf: string): DiscoveryForm {
  return {
    symbolsText: "",
    allStoredSymbols: false,
    asOf,
    priceBasis: "AsTraded",
    barSource: "",
    missingData: "Exclude",
    criteria: [createCriterionDraft()],
    ranking: [createRankDraft()],
    permittedCurrencies: "",
    excludedIssuers: "",
    excludedSymbols: ""
  };
}

/** Symbols separated by commas, spaces or new lines, upper-cased, repeats dropped. */
export function parseList(text: string, upper = true): string[] {
  const seen = new Set<string>();
  for (const raw of text.split(/[\s,;]+/)) {
    const value = upper ? raw.trim().toUpperCase() : raw.trim();
    if (value) seen.add(value);
  }
  return [...seen];
}

/** Issuer names are separated by new lines or semicolons only: they contain spaces and commas. */
export function parseNames(text: string): string[] {
  return [...new Set(text.split(/[\n;]+/).map((name) => name.trim()).filter(Boolean))];
}

export type DiscoveryPlan =
  | { ok: true; request: StrategyBuilderDiscoveryRequest }
  | { ok: false; error: string };

function number(text: string): number | null {
  if (text.trim() === "") return null;
  const value = Number(text);
  return Number.isFinite(value) ? value : null;
}

function wholeNumber(text: string, min: number, max: number): number | null {
  const value = number(text);
  return value !== null && Number.isInteger(value) && value >= min && value <= max ? value : null;
}

/**
 * Builds the request the form describes, or says what is wrong. Percent-typed thresholds of
 * fraction metrics are sent as fractions. The server checks everything again.
 */
export function planDiscovery(form: DiscoveryForm): DiscoveryPlan {
  const symbols = parseList(form.symbolsText);
  if (!form.allStoredSymbols && symbols.length === 0) return { ok: false, error: "List the symbols to screen, or screen every symbol with stored bars." };
  if (symbols.length > MAX_DISCOVERY_SYMBOLS) return { ok: false, error: `${symbols.length} symbols exceed the limit of ${MAX_DISCOVERY_SYMBOLS}.` };
  if (!/^\d{4}-\d{2}-\d{2}$/.test(form.asOf)) return { ok: false, error: "Enter the date to screen as of." };

  const criteria: StrategyBuilderDiscoveryCriterion[] = [];
  for (const [index, draft] of form.criteria.entries()) {
    const option = metricOption(draft.metric);
    const where = `Criterion ${index + 1}`;
    if (form.priceBasis === "Adjusted" && option.level) return { ok: false, error: `${where}: ${option.label} reads a price level; screen it on as-traded prices.` };
    const scale = option.fraction ? 100 : 1;
    const value = number(draft.value);
    if (value === null) return { ok: false, error: `${where} needs a threshold.` };
    const upper = draft.comparison === "Between" ? number(draft.upperValue) : null;
    if (draft.comparison === "Between" && (upper === null || upper < value)) return { ok: false, error: `${where} needs an upper threshold no lower than the first.` };
    const window = option.windowed ? wholeNumber(draft.window, option.value === "AnnualizedVolatility" ? 2 : 1, 1260) : 1;
    if (window === null) return { ok: false, error: `${where} needs a window of 1 to 1,260 bars.` };
    if (option.currency && !draft.currency.trim()) return { ok: false, error: `${where} needs the currency its threshold is in.` };
    const planned = option.reported ? planFact(draft.metric, draft, where) : null;
    if (planned && "error" in planned) return { ok: false, error: planned.error };
    const fact = planned && "fact" in planned ? planned.fact : null;
    criteria.push({
      metric: draft.metric,
      comparison: draft.comparison,
      value: value / scale,
      upperValue: upper === null ? null : upper / scale,
      window,
      currency: option.currency ? draft.currency.trim().toUpperCase() : null,
      ...(fact ? { fact } : {})
    });
  }

  const ranking: StrategyBuilderDiscoveryRankTerm[] = [];
  for (const [index, draft] of form.ranking.entries()) {
    const option = metricOption(draft.metric);
    const where = `Ranking term ${index + 1}`;
    if (form.priceBasis === "Adjusted" && option.level) return { ok: false, error: `${where}: ${option.label} reads a price level; rank on it with as-traded prices.` };
    const weight = number(draft.weight);
    if (weight === null || weight <= 0) return { ok: false, error: `${where} needs a positive weight.` };
    const window = option.windowed ? wholeNumber(draft.window, option.value === "AnnualizedVolatility" ? 2 : 1, 1260) : 1;
    if (window === null) return { ok: false, error: `${where} needs a window of 1 to 1,260 bars.` };
    if (option.currency && !draft.currency.trim()) return { ok: false, error: `${where} needs a currency.` };
    const planned = option.reported ? planFact(draft.metric, draft, where) : null;
    if (planned && "error" in planned) return { ok: false, error: planned.error };
    const fact = planned && "fact" in planned ? planned.fact : null;
    ranking.push({
      metric: draft.metric, direction: draft.direction, weight, window, currency: option.currency ? draft.currency.trim().toUpperCase() : null,
      ...(fact ? { fact } : {})
    });
  }

  const currencies = parseList(form.permittedCurrencies);
  const issuers = parseNames(form.excludedIssuers);
  const excluded = parseList(form.excludedSymbols);
  const restricted = currencies.length + issuers.length + excluded.length > 0;
  return {
    ok: true,
    request: {
      symbols: form.allStoredSymbols ? null : symbols,
      allStoredSymbols: form.allStoredSymbols,
      asOf: form.asOf,
      priceBasis: form.priceBasis,
      barSource: form.barSource.trim() || null,
      criteria,
      ranking,
      missingData: form.missingData,
      restrictions: restricted ? { permittedCurrencies: currencies, excludedIssuers: issuers, excludedSymbols: excluded } : null
    }
  };
}

/** A metric value as read: a percentage for fractions, a grouped amount with its currency otherwise. */
export function formatMetricValue(metric: StrategyBuilderDiscoveryMetricValue): string {
  if (metric.value === null || metric.value === undefined) return VALUE_STATE_LABELS.unavailable;
  if (metric.metric === "ReportedFact") {
    // Reported in the filer's unit: a currency code is shown as an amount, anything else as typed by the filer.
    return /^[A-Z]{3}$/.test(metric.unit)
      ? formatAmountWithCode(metric.value, metric.unit)
      : `${formatNumber(metric.value, { maximumFractionDigits: 6 })} ${metric.unit}`;
  }
  return metricOption(metric.metric).fraction
    ? formatPercent(metric.value * 100, { minimumFractionDigits: 2, maximumFractionDigits: 2 })
    : formatAmountWithCode(metric.value, metric.unit);
}

export function metricLabel(metric: StrategyBuilderDiscoveryMetricValue): string {
  const option = metricOption(metric.metric);
  if (option.reported && metric.fact) {
    const period = metric.reported?.fiscalYear && metric.reported.fiscalPeriod ? ` ${metric.reported.fiscalPeriod} ${metric.reported.fiscalYear}` : "";
    return `${fundamentalLabel(metric.metric, metric.fact)}${period}`;
  }
  return metric.window && option.windowed ? `${option.label} (${metric.window} bars)` : option.label;
}

/** A fundamental metric in a few words, without its period. */
export function fundamentalLabel(metric: StrategyBuilderDiscoveryMetric, fact: StrategyBuilderDiscoveryFact): string {
  switch (metric) {
    case "ReportedGrowth": return `Growth in ${fact.concept}`;
    case "ReportedRatio": return `${fact.concept} / ${fact.denominator?.concept ?? VALUE_STATE_LABELS.unavailable}`;
    case "EarningsYield": return `Earnings yield on ${fact.concept}`;
    default: return `Reported ${fact.concept}`;
  }
}

/** Identifies a fundamental term within one screen or comparison. */
export function fundamentalKey(metric: StrategyBuilderDiscoveryMetric, fact: StrategyBuilderDiscoveryFact): string {
  return [metric, fact.concept, fact.unit, fact.period ?? "", fact.denominator?.concept ?? "", fact.denominator?.period ?? ""].join("|");
}

/** Most fundamental metrics the service compares at once. */
export const MAX_COMPARED_FUNDAMENTALS = 12;

/** The fundamental metrics a screen used, each once, so ticked candidates are compared on what selected and ranked them. */
export function comparedFundamentals(request: StrategyBuilderDiscoveryRequest): StrategyBuilderDiscoveryFundamental[] {
  const terms = new Map<string, StrategyBuilderDiscoveryFundamental>();
  for (const term of [...(request.criteria ?? []), ...(request.ranking ?? [])]) {
    if (!term.fact) continue;
    const key = fundamentalKey(term.metric, term.fact);
    if (!terms.has(key)) terms.set(key, { metric: term.metric, fact: term.fact });
  }
  return [...terms.values()].slice(0, MAX_COMPARED_FUNDAMENTALS);
}

export const STATUS_LABELS: Record<StrategyBuilderDiscoveryRow["status"], string> = {
  Qualifies: "Meets every criterion",
  Incomplete: "Not every criterion could be evaluated",
  Fails: "Fails a criterion",
  NoData: "No usable stored bars"
};

/** Rows the user may tick for a comparison: those with stored bars. */
export function comparable(row: StrategyBuilderDiscoveryRow): boolean {
  return row.status !== "NoData";
}

/** An SVG coordinate rounded to a tenth of a unit: geometry, not a displayed figure. */
function tenth(value: number): number {
  return Math.round(value * 10) / 10;
}

export interface GrowthChart {
  width: number;
  height: number;
  lines: { symbol: string; points: string; last: number }[];
  min: number;
  max: number;
}

/** Scales each candidate's growth of 100 onto one chart, so the lines share an axis and dates. */
export function buildGrowthChart(series: { symbol: string; growth?: number[] | null }[], width = 640, height = 220): GrowthChart | null {
  const drawn = series.filter((item): item is { symbol: string; growth: number[] } => Array.isArray(item.growth) && item.growth.length >= 2);
  if (drawn.length === 0) return null;
  const values = drawn.flatMap((item) => item.growth);
  const min = Math.min(...values);
  const max = Math.max(...values);
  const span = max - min || 1;
  const lines = drawn.map((item) => {
    const step = width / (item.growth.length - 1);
    const points = item.growth.map((value, index) => `${tenth(index * step)},${tenth(height - ((value - min) / span) * height)}`).join(" ");
    return { symbol: item.symbol, points, last: item.growth[item.growth.length - 1] };
  });
  return { width, height, lines, min, max };
}

export const STABILITY_LABELS: Record<StrategyBuilderDiscoveryStability, string> = {
  ShortlistedUnderEverySource: "Shortlisted under every source",
  ShortlistedUnderNoSource: "Shortlisted under no source",
  DependsOnSource: "Depends on the source",
  OneSourceOnly: "One source only: not cross-checked",
  NotCovered: "No compared source stores it"
};

export const HOLDING_MATCH_LABELS: Record<StrategyBuilderDiscoveryPortfolioRow["match"], string> = {
  NotHeld: "Not held",
  SameSecurity: "Held (same security)",
  TickerOnly: "Held (matched by ticker only)"
};

export type IssuerLimitPlan = { ok: true; share: number | null } | { ok: false; error: string };

/** The issuer limit as typed, in percent; blank for no limit. Sent as a fraction. */
export function planIssuerLimit(text: string): IssuerLimitPlan {
  if (text.trim() === "") return { ok: true, share: null };
  const value = Number(text);
  if (!Number.isFinite(value) || value <= 0 || value > 100) return { ok: false, error: "The issuer limit is a percentage of gross exposure above 0 and at most 100." };
  return { ok: true, share: value / 100 };
}

/** A share of gross exposure (a fraction) as a percentage, or the unavailable label. */
export function formatShare(share: number | null | undefined): string {
  return share === null || share === undefined ? VALUE_STATE_LABELS.unavailable : formatPercent(share * 100, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
}

/**
 * Runs since the last review that need attention, newest first: membership changed, a previously
 * shortlisted candidate could not be read, or the run failed or was incomplete. Mirrors the
 * server's rule, so the panel and the operator inbox agree. A first run needs no review.
 */
export function runsAwaitingReview(saved: StrategyBuilderDiscoverySavedScreen): StrategyBuilderDiscoveryRunHistoryEntry[] {
  const reviewed = saved.reviewedThrough ? Date.parse(saved.reviewedThrough) : null;
  return (saved.history ?? []).filter((entry) =>
    (reviewed === null || Date.parse(entry.ranAt) > reviewed)
    && (Boolean(entry.error) || !entry.complete || entry.unresolved.length > 0
      || (!entry.firstRun && entry.entered.length + entry.left.length > 0)));
}

/** One line saying what a history entry did, for the run list. */
export function describeRun(entry: StrategyBuilderDiscoveryRunHistoryEntry): string {
  const who = entry.trigger === "Scheduled" ? "Daily monitor" : "Rerun";
  if (entry.error) return `${who} as of ${entry.asOf} failed: ${entry.error}`;
  const changes = entry.firstRun
    ? "first run"
    : entry.entered.length + entry.left.length === 0
      ? "no change to the shortlist"
      : `${entry.entered.length} joined, ${entry.left.length} left`;
  const unresolved = entry.unresolved.length > 0 ? `, ${entry.unresolved.length} could not be read` : "";
  const incomplete = entry.complete ? "" : " (incomplete: some candidates could not be read)";
  return `${who} as of ${entry.asOf}: ${entry.shortlisted} shortlisted, ${changes}${unresolved}${incomplete}`;
}
