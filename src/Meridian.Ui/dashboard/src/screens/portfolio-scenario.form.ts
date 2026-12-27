// The scenario's inputs, kept in the address so it can be reopened, shared with someone who can read
// the same account, or opened from an order ticket. The host validates the ranges and calculates.
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { parseSymbolNumbers, parseTrades, tradeTextForOrder, typedNumber } from "@/screens/portfolio-symbol-list";
import { RISK_STUDY_QUERY_KEY } from "@/screens/portfolio-risk-study-key";
import type { ParsedStudy } from "@/hooks/use-addressed-study";
import type { HoldingsScenarioRequest } from "@/types/holdings-scenario";

export const PORTFOLIO_SCENARIO_SECTION_ID = "portfolio-scenario";

export interface ScenarioForm {
  price: string;
  volatility: string;
  days: string;
  rate: string;
  optionRate: string;
  dividendYield: string;
  lossLimit: string;
  symbols: string;
  trades: string;
}

export const EMPTY_SCENARIO_FORM: ScenarioForm = {
  price: "-20", volatility: "0", days: "0", rate: "0", optionRate: "4", dividendYield: "0", lossLimit: "", symbols: "", trades: ""
};

const KEYS: Record<keyof ScenarioForm, string> = {
  price: "scenarioPrice",
  volatility: "scenarioVolatility",
  days: "scenarioDays",
  rate: "scenarioRate",
  optionRate: "scenarioOptionRate",
  dividendYield: "scenarioDividendYield",
  lossLimit: "scenarioLoss",
  symbols: "scenarioSymbols",
  trades: "scenarioTrades"
};
const FIELDS = Object.keys(KEYS) as (keyof ScenarioForm)[];

/** Address keys the scenario owns. The shell ignores them when deciding whether the page changed. */
export const SCENARIO_QUERY_KEYS: readonly string[] = Object.values(KEYS);

/** The scenario an address asks for, or null when it names none. A missing value takes its default. */
export function readScenarioForm(params: URLSearchParams): ScenarioForm | null {
  if (!SCENARIO_QUERY_KEYS.some(key => params.has(key))) return null;
  return Object.fromEntries(FIELDS.map(field => [field, params.get(KEYS[field]) ?? EMPTY_SCENARIO_FORM[field]])) as unknown as ScenarioForm;
}

/** The address with this scenario in it; everything else is kept. */
export function writeScenarioForm(params: URLSearchParams, form: ScenarioForm): URLSearchParams {
  const next = new URLSearchParams(params);
  next.set(RISK_STUDY_QUERY_KEY, PORTFOLIO_SCENARIO_SECTION_ID);
  for (const field of FIELDS) {
    const value = form[field].trim();
    if (value || EMPTY_SCENARIO_FORM[field]) next.set(KEYS[field], value);
    else next.delete(KEYS[field]);
  }
  return next;
}

/** The form that asks for the same assumptions again. */
export function scenarioFormFor(request: HoldingsScenarioRequest): ScenarioForm {
  return {
    price: typedNumber(request.priceChangePercent),
    volatility: typedNumber(request.volatilityChangePoints),
    days: typedNumber(request.daysLater),
    rate: typedNumber(request.rateChangeBasisPoints),
    optionRate: typedNumber(request.optionRatePercent),
    dividendYield: typedNumber(request.optionDividendYieldPercent),
    lossLimit: request.lossLimitPercent === null ? "" : typedNumber(request.lossLimitPercent),
    symbols: request.symbolMoves.map(move => `${move.symbol} ${typedNumber(move.priceChangePercent)}`).join(", "),
    trades: request.trades.map(trade => `${trade.symbol} ${typedNumber(trade.quantity)}`).join(", ")
  };
}

const NUMBER_LABELS = {
  price: "price change",
  volatility: "option volatility change",
  days: "days that pass",
  rate: "interest rate change",
  optionRate: "interest rate for options",
  dividendYield: "dividend yield for options",
  lossLimit: "loss to look for"
} as const;

export function parseScenarioForm(form: ScenarioForm): ParsedStudy<HoldingsScenarioRequest> {
  const problems: string[] = [];
  const number = (field: keyof typeof NUMBER_LABELS) => {
    const text = form[field].trim();
    if (!/^[+-]?\d+(\.\d+)?$/.test(text)) {
      problems.push(`Enter a number for the ${NUMBER_LABELS[field]}.`);
      return 0;
    }
    if (field === "days" && !/^\d+$/.test(text)) problems.push("Enter whole days, zero or more.");
    return Number(text);
  };
  const request: HoldingsScenarioRequest = {
    priceChangePercent: number("price"),
    volatilityChangePoints: number("volatility"),
    daysLater: number("days"),
    rateChangeBasisPoints: number("rate"),
    optionRatePercent: number("optionRate"),
    optionDividendYieldPercent: number("dividendYield"),
    lossLimitPercent: form.lossLimit.trim() ? number("lossLimit") : null,
    symbolMoves: parseSymbolNumbers(form.symbols, problems, {
      unreadable: entry => `"${entry}" is not a price change. Write a symbol and a percentage, such as AAPL -40.`,
      repeated: symbol => `${symbol} has more than one price change. Keep one.`,
      percent: true
    }).map(({ symbol, value }) => ({ symbol, priceChangePercent: value })),
    trades: parseTrades(form.trades, problems)
  };
  return problems.length > 0 ? { ok: false, problems } : { ok: true, request };
}

/** Address of the default scenario with one draft order as a trade to try, or null when the draft names no whole trade. */
export function scenarioHrefForOrder(order: { symbol: string; side: string; quantity: string; fundAccountId?: string | null }): string | null {
  const trades = tradeTextForOrder(order);
  if (!trades) return null;
  const params = writeScenarioForm(new URLSearchParams(order.fundAccountId ? { fundAccountId: order.fundAccountId } : {}), { ...EMPTY_SCENARIO_FORM, trades });
  return `${WORKSTATION_ROUTE_CATALOG.portfolio}?${params}#${PORTFOLIO_SCENARIO_SECTION_ID}`;
}
