// Pure logic for the Strategy Builder's scans: the universe a scan tries a definition on, the
// candidate counts the service limits, the requests for each scan, and the rows built from each
// response. Nothing here touches React, the DOM or the network.
import { formatCount, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderPair,
  StrategyBuilderPairStatisticsRequest,
  StrategyBuilderPairStatisticsResponse,
  StrategyBuilderSavedScan,
  StrategyBuilderSavedScanRun,
  StrategyBuilderScanCandidate,
  StrategyBuilderScanSignal,
  StrategyBuilderScanUniverse,
  StrategyBuilderSignalScanRequest,
  StrategyBuilderSignalScanResponse,
  StrategyBuilderSignalState,
  StrategyBuilderUniverseScanResponse,
  StrategyDefinition
} from "@/types";
import { isRealDate, parseNumberText } from "@/screens/strategy-builder-screen.view-model";
import { readRunFigures, type RunFigures } from "@/screens/strategy-builder-studies.view-model";

// --- Limits the service enforces (StrategyBuilderScanService) ---

/** Candidates in a universe or signal scan, and pairs in a pair statistics request. */
export const MAX_SCAN_CANDIDATES = 300;
export const MAX_SIGNAL_LOOKBACK_DAYS = 3_660;
export const MIN_PAIR_WINDOW = 3;
export const MAX_PAIR_WINDOW = 5_000;
export const DEFAULT_LOOKBACK_DAYS = "250";
export const DEFAULT_PAIR_WINDOW = "250";
export const DEFAULT_SPREAD_EXPRESSION = "log(A.close / B.close)";

// --- Symbols ---

/** Symbols as the service reads them: trimmed, upper-cased, distinct, in the order typed. */
export function parseSymbolList(text: string): string[] {
  return [...new Set(text.split(/[\s,;]+/).map((token) => token.trim().toUpperCase()).filter(Boolean))];
}

/** Every unordered pair of `count` things. */
export function countUnorderedPairs(count: number): number {
  return count < 2 ? 0 : (count * (count - 1)) / 2;
}

/**
 * How many candidates a symbol list makes for a definition: one per symbol for one instrument,
 * every unordered pair for two. Null beyond two instruments, where the service generates none.
 */
export function countGeneratedCandidates(symbolCount: number, instrumentCount: number): number | null {
  if (instrumentCount === 1) return symbolCount;
  if (instrumentCount === 2) return countUnorderedPairs(symbolCount);
  return null;
}

/** "A PCG-PA · B PCG-PB", in the order given. */
export function formatCandidateSymbols(symbols: Record<string, string> | null | undefined): string {
  return Object.entries(symbols ?? {}).map(([alias, symbol]) => `${alias} ${symbol}`).join(" · ");
}

// --- The universe a scan runs over ---

export type UniverseMode = "symbols" | "candidates";

/** One explicit candidate as typed: an optional label and a symbol per instrument alias. */
export interface CandidateDraft {
  label: string;
  symbols: Record<string, string>;
}

export interface UniverseDraft {
  mode: UniverseMode;
  /** Symbols separated by commas, spaces or new lines. */
  symbolsText: string;
  candidates: CandidateDraft[];
}

export function createCandidateDraft(): CandidateDraft {
  return { label: "", symbols: {} };
}

export function createUniverseDraft(): UniverseDraft {
  return { mode: "symbols", symbolsText: "", candidates: [createCandidateDraft()] };
}

export interface UniversePlan {
  /** What to send; null while `blocker` says why not. */
  universe: StrategyBuilderScanUniverse | null;
  /** Candidates the scan would run. */
  count: number;
  /** What the universe amounts to, e.g. "4 symbols make 6 candidates: every unordered pair." */
  text: string;
  /** Why the scan cannot be sent. */
  blocker: string | null;
  /** Problems with explicit candidate rows, by row index. */
  rowErrors: Record<number, string>;
}

const OVER_LIMIT = (count: number, what: string, advice: string) =>
  `${formatCount(count)} ${what} exceed the limit of ${MAX_SCAN_CANDIDATES}. ${advice}`;

/** Checks a universe against the definition's instruments and the service's limit before anything is sent. */
export function planUniverse(aliases: readonly string[], draft: UniverseDraft): UniversePlan {
  const none = (text: string, blocker: string, count = 0, rowErrors: Record<number, string> = {}): UniversePlan =>
    ({ universe: null, count, text, blocker, rowErrors });
  if (aliases.length === 0) {
    const message = "The definition declares no instruments to scan over.";
    return none(message, message);
  }

  if (draft.mode === "symbols") {
    const symbols = parseSymbolList(draft.symbolsText);
    const generated = countGeneratedCandidates(symbols.length, aliases.length);
    if (generated === null) {
      const message = `Candidates can only be generated for definitions with one or two instruments; this one has ${aliases.length}. List explicit candidates instead.`;
      return none(message, message);
    }
    if (symbols.length === 0) return none("No symbols listed yet.", "List the symbols to scan.");
    const text = aliases.length === 1
      ? `${pluralizeCount(symbols.length, "symbol")} ${symbols.length === 1 ? "makes" : "make"} ${pluralizeCount(generated, "candidate")}: one per symbol.`
      : `${pluralizeCount(symbols.length, "symbol")} ${symbols.length === 1 ? "makes" : "make"} ${pluralizeCount(generated, "candidate")}: every unordered pair, n(n − 1) / 2.`;
    if (aliases.length === 2 && symbols.length < 2) return none(text, "A two-instrument definition needs at least two symbols to pair up.");
    if (generated > MAX_SCAN_CANDIDATES) return none(text, OVER_LIMIT(generated, "candidates", "Use fewer symbols or list explicit candidates."), generated);
    return { universe: { symbols }, count: generated, text, blocker: null, rowErrors: {} };
  }

  const rowErrors: Record<number, string> = {};
  const candidates: StrategyBuilderScanCandidate[] = [];
  draft.candidates.forEach((row, index) => {
    const symbols = aliases.map((alias) => (row.symbols[alias] ?? "").trim().toUpperCase());
    const label = row.label.trim();
    if (symbols.every((symbol) => symbol === "") && label === "") return;
    const missing = aliases.filter((_, position) => symbols[position] === "");
    if (missing.length > 0) {
      rowErrors[index] = `Enter a symbol for ${missing.join(" and ")}.`;
      return;
    }
    candidates.push({
      symbols: Object.fromEntries(aliases.map((alias, position) => [alias, symbols[position]!])),
      ...(label ? { label } : {})
    });
  });
  const text = `${pluralizeCount(candidates.length, "explicit candidate")}.`;
  if (Object.keys(rowErrors).length > 0) return none(text, "Finish or remove the incomplete candidates.", candidates.length, rowErrors);
  if (candidates.length === 0) return none("No candidates listed yet.", "Add at least one candidate.");
  if (candidates.length > MAX_SCAN_CANDIDATES) return none(text, OVER_LIMIT(candidates.length, "candidates", "Remove some."), candidates.length);
  return { universe: { candidates }, count: candidates.length, text, blocker: null, rowErrors: {} };
}

// --- Signals now ---

export interface SignalScanForm {
  /** yyyy-MM-dd */
  asOf: string;
  lookbackDays: string;
}

export interface SignalScanPlan {
  settings: { asOf: string; lookbackDays: number } | null;
  errors: Partial<Record<keyof SignalScanForm, string>>;
  /** The days whose stored bars the scan reads, for "every symbol with stored bars"; null while the form is invalid. */
  window: { from: string; to: string } | null;
}

const DAY_MS = 86_400_000;

/** A calendar day `days` before `date` (yyyy-MM-dd), by the calendar and not by any time zone. */
export function daysBefore(date: string, days: number): string {
  return new Date(Date.parse(`${date}T00:00:00Z`) - days * DAY_MS).toISOString().slice(0, 10);
}

export function planSignalScan(form: SignalScanForm): SignalScanPlan {
  const errors: SignalScanPlan["errors"] = {};
  const asOf = form.asOf.trim();
  if (!isRealDate(asOf)) errors.asOf = "Choose the day to evaluate.";
  const lookbackDays = parseNumberText(form.lookbackDays);
  if (lookbackDays === null || !Number.isInteger(lookbackDays) || lookbackDays < 1 || lookbackDays > MAX_SIGNAL_LOOKBACK_DAYS) {
    errors.lookbackDays = `Enter a whole number of days between 1 and ${MAX_SIGNAL_LOOKBACK_DAYS}.`;
  }
  if (Object.keys(errors).length > 0 || lookbackDays === null) return { settings: null, errors, window: null };
  return { settings: { asOf, lookbackDays }, errors, window: { from: daysBefore(asOf, lookbackDays), to: asOf } };
}

export function buildSignalScanRequest(
  definition: StrategyDefinition,
  universe: StrategyBuilderScanUniverse,
  settings: { asOf: string; lookbackDays: number }
): StrategyBuilderSignalScanRequest {
  return { definition, universe, asOf: settings.asOf, lookbackDays: settings.lookbackDays };
}

// --- Pair statistics ---

export type PairsMode = "symbols" | "pairs";

export interface PairsDraft {
  mode: PairsMode;
  symbolsText: string;
  pairs: Array<{ a: string; b: string }>;
}

export function createPairsDraft(): PairsDraft {
  return { mode: "symbols", symbolsText: "", pairs: [{ a: "", b: "" }] };
}

export interface PairStatisticsForm {
  /** Blank uses the backtest window's first day. */
  from: string;
  /** Blank uses the backtest window's last day. */
  to: string;
  window: string;
  spreadExpression: string;
  requireFreshPrices: boolean;
}

export function createPairStatisticsForm(): PairStatisticsForm {
  return { from: "", to: "", window: DEFAULT_PAIR_WINDOW, spreadExpression: DEFAULT_SPREAD_EXPRESSION, requireFreshPrices: true };
}

export interface PairStatisticsPlan {
  request: StrategyBuilderPairStatisticsRequest | null;
  /** Pairs the request would evaluate. */
  count: number;
  text: string;
  blocker: string | null;
  errors: Partial<Record<"from" | "to" | "window" | "spreadExpression", string>>;
  rowErrors: Record<number, string>;
  /** The window in effect: the form's own days, or the backtest's where it leaves them blank. */
  from: string;
  to: string;
}

/** Builds the pair statistics request, falling back to the backtest window for a blank day. */
export function planPairStatistics(form: PairStatisticsForm, draft: PairsDraft, backtestWindow: { from: string; to: string }): PairStatisticsPlan {
  const errors: PairStatisticsPlan["errors"] = {};
  const rowErrors: Record<number, string> = {};
  const from = (form.from.trim() || backtestWindow.from).trim();
  const to = (form.to.trim() || backtestWindow.to).trim();
  if (!isRealDate(from)) errors.from = "Choose the first day.";
  if (!isRealDate(to)) errors.to = "Choose the last day.";
  if (!errors.from && !errors.to && from > to) errors.to = "The last day must be on or after the first day.";
  const window = parseNumberText(form.window);
  if (window === null || !Number.isInteger(window) || window < MIN_PAIR_WINDOW || window > MAX_PAIR_WINDOW) {
    errors.window = `Enter a whole number of trading days between ${MIN_PAIR_WINDOW} and ${formatCount(MAX_PAIR_WINDOW)}.`;
  }
  const spreadExpression = form.spreadExpression.trim();
  if (!spreadExpression) errors.spreadExpression = "Enter the spread, written with instruments A and B.";

  let count: number;
  let text: string;
  let blocker: string | null = null;
  let subject: Pick<StrategyBuilderPairStatisticsRequest, "pairs" | "symbols">;
  if (draft.mode === "symbols") {
    const symbols = parseSymbolList(draft.symbolsText);
    count = countUnorderedPairs(symbols.length);
    text = symbols.length === 0
      ? "No symbols listed yet."
      : `${pluralizeCount(symbols.length, "symbol")} ${symbols.length === 1 ? "makes" : "make"} ${pluralizeCount(count, "pair")}: every unordered pair, n(n − 1) / 2.`;
    if (symbols.length < 2) blocker = "List two or more symbols to pair up.";
    subject = { symbols };
  } else {
    const seen = new Set<string>();
    const pairs: StrategyBuilderPair[] = [];
    draft.pairs.forEach((row, index) => {
      const a = row.a.trim().toUpperCase();
      const b = row.b.trim().toUpperCase();
      if (!a && !b) return;
      if (!a || !b) rowErrors[index] = "Enter both symbols.";
      else if (a === b) rowErrors[index] = "A pair needs two different symbols.";
      else if (!seen.has(`${a}\u0000${b}`)) {
        seen.add(`${a}\u0000${b}`);
        pairs.push({ a, b });
      }
    });
    count = pairs.length;
    text = `${pluralizeCount(count, "explicit pair")}.`;
    if (Object.keys(rowErrors).length > 0) blocker = "Finish or remove the incomplete pairs.";
    else if (count === 0) blocker = "Add at least one pair.";
    subject = { pairs };
  }
  if (!blocker && count > MAX_SCAN_CANDIDATES) blocker = OVER_LIMIT(count, "pairs", "Use fewer symbols.");
  if (!blocker && Object.keys(errors).length > 0) blocker = "Fix the settings marked above.";

  return {
    request: blocker || window === null ? null : { from, to, ...subject, window, spreadExpression, requireFreshPrices: form.requireFreshPrices },
    count, text, blocker, errors, rowErrors, from, to
  };
}

// --- Universe scan results ---

export interface UniverseScanRow extends RunFigures {
  id: string;
  /** Position in the service's ranking, from 1. */
  rank: number;
  label: string;
  symbols: Record<string, string>;
  symbolsText: string;
  /** Share of trading days the least-covered instrument printed a bar. */
  coverage: number | null;
  dataWarnings: number;
  /** The candidate with the highest objective. */
  best: boolean;
}

/** One row per candidate in the service's order (best first, failures last), with the best one marked. */
export function buildUniverseScanRows(response: Pick<StrategyBuilderUniverseScanResponse, "rows">): UniverseScanRow[] {
  const rows = (response.rows ?? []).map((row, index) => ({
    ...readRunFigures(row.run),
    id: `candidate-${index}`,
    rank: index + 1,
    label: row.label || formatCandidateSymbols(row.symbols),
    symbols: row.symbols ?? {},
    symbolsText: formatCandidateSymbols(row.symbols),
    coverage: row.coverage ?? null,
    dataWarnings: row.dataWarnings ?? 0,
    best: false
  }));
  let best: UniverseScanRow | null = null;
  for (const row of rows) {
    if (row.objective !== null && (best === null || row.objective > (best.objective as number))) best = row;
  }
  if (best) best.best = true;
  return rows;
}

// --- Signal scan results ---

/** A candidate's standing: its most advanced rule's state, or `Failed` when it could not be evaluated. */
export type SignalRowState = StrategyBuilderSignalState | "Failed";

export const SIGNAL_STATE_ORDER: readonly SignalRowState[] = ["Entered", "Blocked", "InTrade", "Quiet", "Failed"];

export const SIGNAL_STATE_LABELS: Record<SignalRowState, string> = {
  Entered: "Entered",
  Blocked: "Blocked",
  InTrade: "In trade",
  Quiet: "Quiet",
  Failed: "Failed"
};

export const SIGNAL_STATE_VARIANTS: Record<SignalRowState, "default" | "outline" | "success" | "warning" | "danger"> = {
  Entered: "success",
  Blocked: "warning",
  InTrade: "default",
  Quiet: "outline",
  Failed: "danger"
};

export function signalStateLabel(state: SignalRowState | string): string {
  return SIGNAL_STATE_LABELS[state as SignalRowState] ?? String(state);
}

function stateRank(state: SignalRowState | string): number {
  const rank = SIGNAL_STATE_ORDER.indexOf(state as SignalRowState);
  return rank < 0 ? SIGNAL_STATE_ORDER.length : rank;
}

export interface SignalRuleLine {
  rule: string;
  state: SignalRowState;
  label: string;
  variant: (typeof SIGNAL_STATE_VARIANTS)[SignalRowState];
  /** Why a signal was blocked. */
  reason: string | null;
  /** Most recent day in the lookback the entry condition held. */
  lastSignalDate: string | null;
}

export interface SignalScanRow {
  id: string;
  label: string;
  symbols: Record<string, string>;
  symbolsText: string;
  state: SignalRowState;
  stateLabel: string;
  /** Position of `state` in the display order, for sorting. */
  stateRank: number;
  lastBarDate: string | null;
  /** The latest bar is earlier than the scan date: the data stops short. */
  behind: boolean;
  rules: SignalRuleLine[];
  series: Record<string, number | null>;
  error: string | null;
}

/** One row per candidate: entered first, then blocked, in a trade, quiet and failed; by label within each. */
export function buildSignalScanRows(response: Pick<StrategyBuilderSignalScanResponse, "rows" | "asOf">): SignalScanRow[] {
  const asOf = response.asOf ?? null;
  return (response.rows ?? [])
    .map((row, index): SignalScanRow => {
      const error = row.error?.trim() || null;
      const rules = (row.rules ?? []).map((rule): SignalRuleLine => ({
        rule: rule.rule,
        state: rule.state,
        label: signalStateLabel(rule.state),
        variant: SIGNAL_STATE_VARIANTS[rule.state] ?? "outline",
        reason: rule.reason?.trim() || null,
        lastSignalDate: rule.lastSignalDate ?? null
      }));
      const state: SignalRowState = error || !Array.isArray(row.rules) || rules.length === 0
        ? (error || !Array.isArray(row.rules) ? "Failed" : "Quiet")
        : rules.reduce<SignalRowState>((best, rule) => (stateRank(rule.state) < stateRank(best) ? rule.state : best), "Quiet");
      const lastBarDate = row.lastBarDate ?? null;
      return {
        id: `candidate-${index}`,
        label: row.label || formatCandidateSymbols(row.symbols),
        symbols: row.symbols ?? {},
        symbolsText: formatCandidateSymbols(row.symbols),
        state,
        stateLabel: signalStateLabel(state),
        stateRank: stateRank(state),
        lastBarDate,
        behind: lastBarDate !== null && asOf !== null && lastBarDate < asOf,
        rules,
        series: row.series ?? {},
        error
      };
    })
    .sort((left, right) => left.stateRank - right.stateRank || left.label.localeCompare(right.label));
}

export interface SignalStateCount {
  state: SignalRowState;
  label: string;
  count: number;
}

/** How many candidates stand in each state, in display order; states with none are left out. */
export function countSignalStates(rows: readonly Pick<SignalScanRow, "state">[]): SignalStateCount[] {
  return SIGNAL_STATE_ORDER
    .map((state) => ({ state, label: SIGNAL_STATE_LABELS[state], count: rows.filter((row) => row.state === state).length }))
    .filter((entry) => entry.count > 0);
}

/** Series shown as columns until the operator chooses otherwise. */
export const DEFAULT_SIGNAL_SERIES_COLUMNS = 3;

/** Series names the rows carry: the definition's order first when it is known, then any others as first seen. */
export function signalSeriesNames(rows: readonly Pick<SignalScanRow, "series">[], declared: readonly string[] = []): string[] {
  const present = new Set(rows.flatMap((row) => Object.keys(row.series)));
  const lower = new Map([...present].map((name) => [name.toLowerCase(), name]));
  const names: string[] = [];
  for (const name of declared) {
    const match = lower.get(name.toLowerCase());
    if (match && !names.includes(match)) names.push(match);
  }
  for (const name of present) if (!names.includes(name)) names.push(name);
  return names;
}

// --- Saved scans ---

export interface SavedScanRow {
  id: string;
  name: string;
  savedBy: string;
  savedAt: string;
  definitionName: string;
  /** What it scans, e.g. "4 symbols" or "3 explicit candidates". */
  universeText: string;
  lookbackDays: number;
  /** yyyy-MM-dd of the last run; null when it has never run. */
  lastRunAsOf: string | null;
  lastRunAt: string | null;
  /** Rules signalling (entered or blocked) at the last run; null when it has never run. */
  lastRunSignals: number | null;
}

export function describeUniverse(universe: StrategyBuilderScanUniverse | null | undefined): string {
  const candidates = universe?.candidates ?? [];
  if (candidates.length > 0) return pluralizeCount(candidates.length, "explicit candidate");
  const symbols = universe?.symbols ?? [];
  if (symbols.length > 0) return pluralizeCount(symbols.length, "symbol");
  return universe?.allStoredSymbols ? "Every symbol with stored bars" : "Nothing listed";
}

export function buildSavedScanRows(scans: readonly StrategyBuilderSavedScan[] | null | undefined): SavedScanRow[] {
  return (scans ?? []).map((scan) => ({
    id: scan.scanId,
    name: scan.name || scan.scanId,
    savedBy: scan.savedBy,
    savedAt: scan.savedAt,
    definitionName: scan.scan?.definition?.name ?? "",
    universeText: describeUniverse(scan.scan?.universe),
    lookbackDays: scan.scan?.lookbackDays ?? 0,
    lastRunAsOf: scan.lastRun?.asOf ?? null,
    lastRunAt: scan.lastRun?.ranAt ?? null,
    lastRunSignals: scan.lastRun ? scan.lastRun.signals.length : null
  }));
}

export interface ScanSignalLine {
  id: string;
  label: string;
  rule: string;
  state: SignalRowState;
  stateLabel: string;
  variant: (typeof SIGNAL_STATE_VARIANTS)[SignalRowState];
  reason: string | null;
}

function signalLines(signals: readonly StrategyBuilderScanSignal[] | null | undefined, prefix: string): ScanSignalLine[] {
  return (signals ?? []).map((signal, index) => ({
    id: `${prefix}-${index}`,
    label: signal.label,
    rule: signal.rule,
    state: signal.state,
    stateLabel: signalStateLabel(signal.state),
    variant: SIGNAL_STATE_VARIANTS[signal.state] ?? "outline",
    reason: signal.reason?.trim() || null
  }));
}

export interface SavedScanRunModel {
  name: string;
  asOf: string | null;
  /** False on the first run: there was nothing to compare with. */
  hadPreviousRun: boolean;
  /** One sentence saying what changed. */
  headline: string;
  newSignals: ScanSignalLine[];
  endedSignals: ScanSignalLine[];
}

/**
 * What a run of a saved scan changed against the run before it. `previousAsOf` is the day the
 * earlier run evaluated, when the caller still knows it.
 */
export function describeSavedScanRun(run: StrategyBuilderSavedScanRun, previousAsOf: string | null = null): SavedScanRunModel {
  const newSignals = signalLines(run.newSignals, "new");
  const endedSignals = signalLines(run.endedSignals, "ended");
  const asOf = run.result.asOf ?? run.saved.lastRun?.asOf ?? null;
  const since = previousAsOf ? `the previous run (as of ${previousAsOf})` : "the previous run";
  const headline = !run.hadPreviousRun
    ? `${pluralizeCount(newSignals.length, "signal")} on this first run.`
    : newSignals.length === 0 && endedSignals.length === 0
      ? `Nothing changed since ${since}.`
      : `${pluralizeCount(newSignals.length, "new signal")} and ${pluralizeCount(endedSignals.length, "ended signal")} since ${since}.`;
  return { name: run.saved.name, asOf, hadPreviousRun: run.hadPreviousRun, headline, newSignals, endedSignals };
}

// --- Pair statistics results ---

export interface PairStatisticsRow {
  id: string;
  a: string;
  b: string;
  lastDate: string | null;
  observations: number | null;
  bothTradedShare: number | null;
  spread: number | null;
  spreadMean: number | null;
  spreadStdev: number | null;
  spreadZ: number | null;
  halfLifeDays: number | null;
  returnCorrelation: number | null;
  medianDollarVolumeA: number | null;
  medianDollarVolumeB: number | null;
  error: string | null;
}

/** One row per pair, in the service's order: fastest mean reversion first, failures last. */
export function buildPairStatisticsRows(response: Pick<StrategyBuilderPairStatisticsResponse, "rows">): PairStatisticsRow[] {
  return (response.rows ?? []).map((row, index) => {
    const error = row.error?.trim() || null;
    return {
      id: `pair-${index}`,
      a: row.a,
      b: row.b,
      lastDate: row.lastDate ?? null,
      observations: error ? null : row.observations ?? null,
      bothTradedShare: row.bothTradedShare ?? null,
      spread: row.spread ?? null,
      spreadMean: row.spreadMean ?? null,
      spreadStdev: row.spreadStdev ?? null,
      spreadZ: row.spreadZ ?? null,
      halfLifeDays: row.halfLifeDays ?? null,
      returnCorrelation: row.returnCorrelation ?? null,
      medianDollarVolumeA: row.medianDollarVolumeA ?? null,
      medianDollarVolumeB: row.medianDollarVolumeB ?? null,
      error
    };
  });
}

// --- Writing a result back into the definition ---

/** Why "Use this pair" is unavailable, or null: it fills a two-instrument definition's instruments in order. */
export function pairUseBlocker(definition: Pick<StrategyDefinition, "instruments">): string | null {
  const count = definition.instruments.length;
  return count === 2 ? null : `The definition has ${pluralizeCount(count, "instrument")}; a pair fills exactly two.`;
}

/** A as the first instrument's symbol and B as the second's, keyed by their aliases. */
export function pairAsInstrumentSymbols(definition: Pick<StrategyDefinition, "instruments">, pair: { a: string; b: string }): Record<string, string> | null {
  const [first, second] = definition.instruments;
  if (definition.instruments.length !== 2 || !first || !second) return null;
  return { [first.alias]: pair.a, [second.alias]: pair.b };
}
