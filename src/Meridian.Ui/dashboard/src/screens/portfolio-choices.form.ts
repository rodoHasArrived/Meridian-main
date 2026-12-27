// The inputs of "Trades side by side", kept in the address so a comparison can be reopened or shared
// with someone who can read the same account. The host validates the ranges and calculates.
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { parseSymbolNumbers, parseTrades, typedNumber } from "@/screens/portfolio-symbol-list";
import { RISK_STUDY_QUERY_KEY } from "@/screens/portfolio-risk-study-key";
import type { ParsedStudy } from "@/hooks/use-addressed-study";
import type { HoldingsChoicesRequest } from "@/types/holdings-choices";

export const PORTFOLIO_CHOICES_SECTION_ID = "portfolio-choices";
export const MAXIMUM_CONDITIONS = 8;
export const MAXIMUM_CHOICES = 5;

export interface ConditionForm {
  name: string;
  price: string;
  volatility: string;
  rate: string;
  days: string;
  symbols: string;
}

export interface ChoiceForm {
  name: string;
  trades: string;
}

export interface ChoicesForm {
  conditions: ConditionForm[];
  choices: ChoiceForm[];
  optionRate: string;
  dividendYield: string;
  /** Kept scenario to start from; empty for today's holdings. */
  recordId: string;
}

export const EMPTY_CONDITION: ConditionForm = { name: "", price: "0", volatility: "0", rate: "0", days: "0", symbols: "" };

/** A starting point to edit, not a view of what is likely. */
export const EMPTY_CHOICES_FORM: ChoicesForm = {
  conditions: [
    { ...EMPTY_CONDITION, name: "Prices fall 10%", price: "-10" },
    { ...EMPTY_CONDITION, name: "Prices fall 25%, volatility jumps", price: "-25", volatility: "15" },
    { ...EMPTY_CONDITION, name: "Prices rise 10%", price: "10" }
  ],
  choices: [{ name: "Choice 1", trades: "" }],
  optionRate: "4",
  dividendYield: "0",
  recordId: ""
};

const INPUTS_KEY = "choicesInputs";
/** Address keys this study owns. The shell ignores them when deciding whether the page changed. */
export const CHOICES_QUERY_KEYS: readonly string[] = [INPUTS_KEY];

const CONDITION_FIELDS = Object.keys(EMPTY_CONDITION) as (keyof ConditionForm)[];

function texts<K extends string>(value: unknown, fields: readonly K[]): Record<K, string> | null {
  if (typeof value !== "object" || value === null) return null;
  const record = value as Record<string, unknown>;
  return fields.every(field => typeof record[field] === "string")
    ? Object.fromEntries(fields.map(field => [field, record[field]])) as Record<K, string>
    : null;
}

function rows<K extends string>(value: unknown, fields: readonly K[], maximum: number): Record<K, string>[] | null {
  if (!Array.isArray(value) || value.length > maximum) return null;
  const read = value.map(item => texts(item, fields));
  return read.every(item => item !== null) ? read as Record<K, string>[] : null;
}

/** The comparison an address asks for. One that cannot be read is ignored rather than half used. */
export function readChoicesForm(params: URLSearchParams): ChoicesForm | null {
  const text = params.get(INPUTS_KEY);
  if (!text) return null;
  try {
    const value: unknown = JSON.parse(text);
    const rest = texts(value, ["optionRate", "dividendYield", "recordId"] as const);
    if (!rest) return null;
    const { conditions, choices } = value as Record<string, unknown>;
    const readConditions = rows(conditions, CONDITION_FIELDS, MAXIMUM_CONDITIONS);
    const readChoices = rows(choices, ["name", "trades"] as const, MAXIMUM_CHOICES);
    return readConditions && readConditions.length > 0 && readChoices ? { conditions: readConditions, choices: readChoices, ...rest } : null;
  } catch {
    return null;
  }
}

/** The address with this comparison in it; everything else is kept. */
export function writeChoicesForm(params: URLSearchParams, form: ChoicesForm): URLSearchParams {
  const next = new URLSearchParams(params);
  next.set(RISK_STUDY_QUERY_KEY, PORTFOLIO_CHOICES_SECTION_ID);
  next.set(INPUTS_KEY, JSON.stringify(form));
  return next;
}

export function parseChoicesForm(form: ChoicesForm): ParsedStudy<HoldingsChoicesRequest> {
  const problems: string[] = [];
  const number = (text: string, what: string, whole = false) => {
    const value = text.trim();
    if (whole ? /^\d+$/.test(value) : /^[+-]?\d+(\.\d+)?$/.test(value)) return Number(value);
    problems.push(whole ? `Enter whole days, zero or more, for ${what}.` : `Enter a number for ${what}.`);
    return 0;
  };
  const named = (name: string, fallback: string) => {
    if (!name.trim()) problems.push(`Give ${fallback} a name.`);
    return name.trim() || fallback;
  };
  const conditions = form.conditions.map((condition, index) => {
    const name = named(condition.name, `condition ${index + 1}`);
    return {
      name,
      priceChangePercent: number(condition.price, `the price change in ${name}`),
      volatilityChangePoints: number(condition.volatility, `the option volatility change in ${name}`),
      rateChangeBasisPoints: number(condition.rate, `the interest rate change in ${name}`),
      daysLater: number(condition.days, `the days that pass in ${name}`, true),
      symbolMoves: parseSymbolNumbers(condition.symbols, problems, {
        unreadable: entry => `"${entry}" in ${name} is not a price change. Write a symbol and a percentage, such as AAPL -40.`,
        repeated: symbol => `${symbol} has more than one price change in ${name}. Keep one.`,
        percent: true
      }).map(({ symbol, value }) => ({ symbol, priceChangePercent: value }))
    };
  });
  // A choice with no trades is doing nothing, which is always shown.
  const choices = form.choices.filter(choice => choice.trades.trim()).map((choice, index) => ({
    name: named(choice.name, `choice ${index + 1}`),
    trades: parseTrades(choice.trades, problems)
  }));
  const request: HoldingsChoicesRequest = {
    conditions,
    choices,
    optionRatePercent: number(form.optionRate, "the interest rate for options"),
    optionDividendYieldPercent: number(form.dividendYield, "the dividend yield for options"),
    recordId: form.recordId || null
  };
  return problems.length > 0 ? { ok: false, problems } : { ok: true, request };
}

/** Address that compares choices on a kept scenario's holdings, under its own conditions and the usual ones. */
export function choicesHrefForRecord(
  record: { recordId: string; name: string; assumptions: { priceChangePercent: number; volatilityChangePoints: number; rateChangeBasisPoints: number; daysLater: number; optionRatePercent: number; optionDividendYieldPercent: number; symbolMoves: { symbol: string; priceChangePercent: number }[] } },
  fundAccountId: string | null
): string {
  const { assumptions } = record;
  const params = writeChoicesForm(new URLSearchParams(fundAccountId ? { fundAccountId } : {}), {
    ...EMPTY_CHOICES_FORM,
    conditions: [
      {
        name: "As kept", price: typedNumber(assumptions.priceChangePercent), volatility: typedNumber(assumptions.volatilityChangePoints), rate: typedNumber(assumptions.rateChangeBasisPoints),
        days: typedNumber(assumptions.daysLater), symbols: assumptions.symbolMoves.map(move => `${move.symbol} ${typedNumber(move.priceChangePercent)}`).join(", ")
      },
      ...EMPTY_CHOICES_FORM.conditions
    ],
    optionRate: typedNumber(assumptions.optionRatePercent),
    dividendYield: typedNumber(assumptions.optionDividendYieldPercent),
    recordId: record.recordId
  });
  return `${WORKSTATION_ROUTE_CATALOG.portfolio}?${params}#${PORTFOLIO_CHOICES_SECTION_ID}`;
}
