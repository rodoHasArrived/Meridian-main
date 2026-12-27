// The period replay's inputs, kept in the address so a replay can be reopened, shared with someone
// who can read the same account, or opened from the loss study. The host validates and calculates.
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { PRICE_BASIS_CHOICES, type LossStudyForm } from "@/screens/portfolio-loss-study.form";
import { EMPTY_SCENARIO_FORM, PORTFOLIO_SCENARIO_SECTION_ID, writeScenarioForm } from "@/screens/portfolio-scenario.form";
import { parseTrades, typedNumber } from "@/screens/portfolio-symbol-list";
import { RISK_STUDY_QUERY_KEY } from "@/screens/portfolio-risk-study-key";
import type { ParsedStudy } from "@/hooks/use-addressed-study";
import type { HoldingsLossPriceBasis } from "@/types/holdings-loss-study";
import type { HoldingsPeriodReplay, HoldingsPeriodReplayRequest } from "@/types/holdings-period-replay";

export const PORTFOLIO_PERIOD_REPLAY_SECTION_ID = "portfolio-period-replay";

export interface PeriodReplayForm {
  /** `worst` looks for the costliest stretch; `dates` replays the two dates. */
  mode: "worst" | "dates";
  from: string;
  to: string;
  stretch: string;
  search: string;
  priceBasis: HoldingsLossPriceBasis;
  barSource: string;
  volatility: string;
  optionRate: string;
  dividendYield: string;
  standIns: string;
  trades: string;
}

export const EMPTY_PERIOD_REPLAY_FORM: PeriodReplayForm = {
  mode: "worst", from: "", to: "", stretch: "21", search: "1000", priceBasis: "adjusted", barSource: "",
  volatility: "0", optionRate: "4", dividendYield: "0", standIns: "", trades: ""
};

export const STRETCH_CHOICES = [
  { value: "5", label: "1 week (5 days)" },
  { value: "10", label: "2 weeks (10 days)" },
  { value: "21", label: "1 month (21 days)" },
  { value: "63", label: "3 months (63 days)" },
  { value: "126", label: "6 months (126 days)" },
  { value: "252", label: "1 year (252 days)" }
] as const;
export const SEARCH_CHOICES = ["250", "500", "1000", "1500", "2520"] as const;

/** Closing highs and lows of the S&P 500, so each period is its fall from peak to low. */
export const KNOWN_PERIODS = [
  { id: "dotcom", label: "Dot-com fall, 2000 to 2002", from: "2000-03-24", to: "2002-10-09" },
  { id: "financial-crisis", label: "Financial crisis, 2007 to 2009", from: "2007-10-09", to: "2009-03-09" },
  { id: "late-2018", label: "Late 2018 fall", from: "2018-09-20", to: "2018-12-24" },
  { id: "covid", label: "Covid fall, early 2020", from: "2020-02-19", to: "2020-03-23" },
  { id: "rates-2022", label: "2022 fall as rates rose", from: "2022-01-03", to: "2022-10-12" },
  { id: "tariffs-2025", label: "Early 2025 fall", from: "2025-02-19", to: "2025-04-08" }
] as const;

/** Which entry of the period list the form stands on. */
export function periodChoice(form: PeriodReplayForm): string {
  if (form.mode === "worst") return "worst";
  return KNOWN_PERIODS.find(period => period.from === form.from && period.to === form.to)?.id ?? "dates";
}

export function withPeriodChoice(form: PeriodReplayForm, choice: string): PeriodReplayForm {
  if (choice === "worst") return { ...form, mode: "worst" };
  const known = KNOWN_PERIODS.find(period => period.id === choice);
  return known ? { ...form, mode: "dates", from: known.from, to: known.to } : { ...form, mode: "dates", from: "", to: "" };
}

const KEYS: Record<keyof PeriodReplayForm, string> = {
  mode: "replayMode",
  from: "replayFrom",
  to: "replayTo",
  stretch: "replayStretch",
  search: "replaySearch",
  priceBasis: "replayBasis",
  barSource: "replaySource",
  volatility: "replayVolatility",
  optionRate: "replayOptionRate",
  dividendYield: "replayDividendYield",
  standIns: "replayStandIns",
  trades: "replayTrades"
};
const FIELDS = Object.keys(KEYS) as (keyof PeriodReplayForm)[];

/** Address keys the replay owns. The shell ignores them when deciding whether the page changed. */
export const PERIOD_REPLAY_QUERY_KEYS: readonly string[] = Object.values(KEYS);

const CHOICES: Partial<Record<keyof PeriodReplayForm, readonly string[]>> = {
  mode: ["worst", "dates"],
  stretch: STRETCH_CHOICES.map(choice => choice.value),
  search: SEARCH_CHOICES,
  priceBasis: PRICE_BASIS_CHOICES
};

/** The replay an address asks for, or null when it names none. Missing and unknown values take their defaults. */
export function readPeriodReplayForm(params: URLSearchParams): PeriodReplayForm | null {
  if (!PERIOD_REPLAY_QUERY_KEYS.some(key => params.has(key))) return null;
  return Object.fromEntries(FIELDS.map(field => {
    const value = params.get(KEYS[field]);
    const known = value !== null && (CHOICES[field]?.includes(value) ?? true);
    return [field, known ? value : EMPTY_PERIOD_REPLAY_FORM[field]];
  })) as unknown as PeriodReplayForm;
}

/** The address with this replay in it; everything else is kept. */
export function writePeriodReplayForm(params: URLSearchParams, form: PeriodReplayForm): URLSearchParams {
  const next = new URLSearchParams(params);
  next.set(RISK_STUDY_QUERY_KEY, PORTFOLIO_PERIOD_REPLAY_SECTION_ID);
  for (const field of FIELDS) {
    const value = form[field].trim();
    if (value || EMPTY_PERIOD_REPLAY_FORM[field]) next.set(KEYS[field], value);
    else next.delete(KEYS[field]);
  }
  return next;
}

/** The form that asks for the same replay again. */
export function periodReplayFormFor(request: HoldingsPeriodReplayRequest): PeriodReplayForm {
  return {
    ...EMPTY_PERIOD_REPLAY_FORM,
    mode: request.stretchSessions === null ? "dates" : "worst",
    from: request.from ?? "",
    to: request.to ?? "",
    stretch: request.stretchSessions === null ? EMPTY_PERIOD_REPLAY_FORM.stretch : String(request.stretchSessions),
    search: String(request.searchSessions),
    priceBasis: request.priceBasis,
    barSource: request.barSource ?? "",
    volatility: typedNumber(request.volatilityChangePoints),
    optionRate: typedNumber(request.optionRatePercent),
    dividendYield: typedNumber(request.optionDividendYieldPercent),
    standIns: request.standIns.map(item => `${item.symbol} ${item.movesLike}`).join(", "),
    trades: request.trades.map(trade => `${trade.symbol} ${typedNumber(trade.quantity)}`).join(", ")
  };
}

/** Stand-ins are `SYMBOL OTHER`, separated by commas or lines: the first moves as the second did. */
function parseStandIns(text: string, problems: string[]): { symbol: string; movesLike: string }[] {
  const found: { symbol: string; movesLike: string }[] = [];
  for (const entry of text.split(/[,;\n]/).map(part => part.trim()).filter(Boolean)) {
    const match = /^(\S+)\s+(\S+)$/.exec(entry);
    if (!match) {
      problems.push(`"${entry}" is not a stand-in. Write the symbol and the one it moves like, such as ABNB QQQ.`);
      continue;
    }
    const [symbol, movesLike] = [match[1].toUpperCase(), match[2].toUpperCase()];
    if (found.some(item => item.symbol === symbol)) problems.push(`${symbol} has more than one stand-in. Keep one.`);
    else found.push({ symbol, movesLike });
  }
  return found;
}

const DATE = /^\d{4}-\d{2}-\d{2}$/;

export function parsePeriodReplayForm(form: PeriodReplayForm): ParsedStudy<HoldingsPeriodReplayRequest> {
  const problems: string[] = [];
  const dates = form.mode === "dates";
  if (dates && !DATE.test(form.from)) problems.push("Enter the period's first date.");
  if (dates && !DATE.test(form.to)) problems.push("Enter the period's last date.");
  if (dates && DATE.test(form.from) && DATE.test(form.to) && form.from >= form.to) problems.push("The last date must be after the first.");
  const number = (field: "volatility" | "optionRate" | "dividendYield", label: string) => {
    const text = form[field].trim();
    if (/^[+-]?\d+(\.\d+)?$/.test(text)) return Number(text);
    problems.push(`Enter a number for the ${label}.`);
    return 0;
  };
  const request: HoldingsPeriodReplayRequest = {
    from: dates ? form.from : null,
    to: dates ? form.to : null,
    stretchSessions: dates ? null : Number(form.stretch),
    searchSessions: Number(form.search),
    priceBasis: form.priceBasis,
    barSource: form.barSource.trim() || null,
    volatilityChangePoints: number("volatility", "option volatility change"),
    optionRatePercent: number("optionRate", "interest rate for options"),
    optionDividendYieldPercent: number("dividendYield", "dividend yield for options"),
    standIns: parseStandIns(form.standIns, problems),
    trades: parseTrades(form.trades, problems)
  };
  return problems.length > 0 ? { ok: false, problems } : { ok: true, request };
}

function shiftDate(date: string, days: number): string {
  const value = new Date(`${date}T12:00:00Z`);
  value.setUTCDate(value.getUTCDate() + days);
  return value.toISOString().slice(0, 10);
}

/** Address that replays a bad day from the loss study and the month after it, with that study's price choices and trades. */
export function periodReplayHrefAfterDay(date: string, lastClose: string | null, study: LossStudyForm, params: URLSearchParams): string {
  // Stored history may end sooner than a month later.
  const month = shiftDate(date, 30);
  // The day before starts from the previous close, so the bad day's own move is the first one replayed.
  const next = writePeriodReplayForm(params, {
    ...EMPTY_PERIOD_REPLAY_FORM, mode: "dates", from: shiftDate(date, -1), to: lastClose !== null && lastClose >= date && lastClose < month ? lastClose : month,
    priceBasis: study.priceBasis, barSource: study.barSource, trades: study.trades
  });
  return `${WORKSTATION_ROUTE_CATALOG.portfolio}?${next}#${PORTFOLIO_PERIOD_REPLAY_SECTION_ID}`;
}

const MAXIMUM_SCENARIO_MOVES = 50;

/**
 * Address of the what-if scenario with this replay's moves filled in, each symbol by its own amount,
 * or null when the scenario cannot carry them. A holding left out for lack of history has no move to
 * give, and the scenario would read that as no change, so none is offered then. Nor is one when an
 * option expires on the way: the replay keeps its exercise value, the scenario would use the last price.
 */
export function scenarioHrefForReplay(replay: HoldingsPeriodReplay, at: "end" | "worst", form: PeriodReplayForm, params: URLSearchParams): string | null {
  const until = at === "end" ? replay.to : replay.current?.worstDate;
  if (!replay.from || !until || replay.holdings.some(row => row.leftOut === "history" || row.expiresOn !== null)) return null;
  const days = Math.round((Date.parse(until) - Date.parse(replay.from)) / 86_400_000);
  const moves = new Map<string, number>();
  for (const row of replay.holdings) {
    const move = at === "end" ? row.periodReturn : row.returnAtWorst;
    if (row.underlying && move !== null) moves.set(row.underlying, move * 100);
  }
  if (days > 365 || moves.size === 0 || moves.size > MAXIMUM_SCENARIO_MOVES || [...moves.values()].some(move => move < -99 || move > 500)) return null;
  const next = writeScenarioForm(params, {
    ...EMPTY_SCENARIO_FORM, price: "0", volatility: form.volatility, days: String(days), optionRate: form.optionRate, dividendYield: form.dividendYield,
    symbols: [...moves].map(([symbol, move]) => `${symbol} ${Math.round(move * 10_000) / 10_000}`).join(", "), trades: form.trades
  });
  return `${WORKSTATION_ROUTE_CATALOG.portfolio}?${next}#${PORTFOLIO_SCENARIO_SECTION_ID}`;
}
