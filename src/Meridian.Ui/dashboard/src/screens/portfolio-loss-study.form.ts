// The loss study's inputs, kept in the address so a study can be reopened, shared with someone who
// can read the same account, or opened from an order ticket. The host validates and calculates.
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { parseTrades, tradeTextForOrder } from "@/screens/portfolio-symbol-list";
import { RISK_STUDY_QUERY_KEY } from "@/screens/portfolio-risk-study-key";
import type { ParsedStudy } from "@/hooks/use-addressed-study";
import type { HoldingsLossPriceBasis, HoldingsLossStudyRequest } from "@/types/holdings-loss-study";

export const PORTFOLIO_LOSS_STUDY_SECTION_ID = "portfolio-loss-study";

const KEYS = {
  sessions: "lossSessions",
  confidence: "lossConfidence",
  priceBasis: "lossBasis",
  barSource: "lossSource",
  trades: "lossTrades"
} as const;

/** Address keys the study owns. The shell ignores them when deciding whether the page changed. */
export const LOSS_STUDY_QUERY_KEYS: readonly string[] = Object.values(KEYS);

export const SESSION_CHOICES = ["60", "125", "250", "500", "1000"] as const;
export const CONFIDENCE_CHOICES = ["0.9", "0.95", "0.975", "0.99"] as const;

export const PRICE_BASIS_CHOICES: readonly HoldingsLossPriceBasis[] = ["adjusted", "as-traded", "as-stored"];

export interface LossStudyForm {
  sessions: string;
  confidence: string;
  priceBasis: HoldingsLossPriceBasis;
  barSource: string;
  trades: string;
}

export const EMPTY_LOSS_STUDY_FORM: LossStudyForm = {
  sessions: "250",
  confidence: "0.95",
  priceBasis: "adjusted",
  barSource: "",
  trades: ""
};

/** The study an address asks for, or null when it names none. Unknown values fall back to the defaults. */
export function readLossStudyForm(params: URLSearchParams): LossStudyForm | null {
  if (!LOSS_STUDY_QUERY_KEYS.some(key => params.has(key))) return null;
  const pick = (key: string, allowed: readonly string[], fallback: string) => {
    const value = params.get(key);
    return value !== null && allowed.includes(value) ? value : fallback;
  };
  return {
    sessions: pick(KEYS.sessions, SESSION_CHOICES, EMPTY_LOSS_STUDY_FORM.sessions),
    confidence: pick(KEYS.confidence, CONFIDENCE_CHOICES, EMPTY_LOSS_STUDY_FORM.confidence),
    priceBasis: pick(KEYS.priceBasis, PRICE_BASIS_CHOICES, EMPTY_LOSS_STUDY_FORM.priceBasis) as HoldingsLossPriceBasis,
    barSource: params.get(KEYS.barSource)?.trim() ?? "",
    trades: params.get(KEYS.trades) ?? ""
  };
}

/** The address with this study in it; everything else is kept. */
export function writeLossStudyForm(params: URLSearchParams, form: LossStudyForm): URLSearchParams {
  const next = new URLSearchParams(params);
  next.set(RISK_STUDY_QUERY_KEY, PORTFOLIO_LOSS_STUDY_SECTION_ID);
  next.set(KEYS.sessions, form.sessions);
  next.set(KEYS.confidence, form.confidence);
  next.set(KEYS.priceBasis, form.priceBasis);
  for (const [key, value] of [[KEYS.barSource, form.barSource.trim()], [KEYS.trades, form.trades.trim()]] as const) {
    if (value) next.set(key, value);
    else next.delete(key);
  }
  return next;
}

export type ParsedLossStudy = ParsedStudy<HoldingsLossStudyRequest>;

/** Trades are `SYMBOL quantity`, separated by commas or lines; a minus sign sells. */
export function parseLossStudyForm(form: LossStudyForm): ParsedLossStudy {
  const problems: string[] = [];
  const trades = parseTrades(form.trades, problems);
  return problems.length > 0 ? { ok: false, problems } : {
    ok: true,
    request: {
      sessions: Number(form.sessions),
      confidence: Number(form.confidence),
      priceBasis: form.priceBasis,
      barSource: form.barSource.trim() || null,
      trades
    }
  };
}

/**
 * Address of a study of one draft order, or null when the draft names no whole trade. An option
 * order is not offered: past option prices do not describe the contract as it stands today.
 */
export function lossStudyHrefForOrder(order: { symbol: string; side: string; quantity: string; fundAccountId?: string | null }): string | null {
  if (/^[A-Z0-9.]{1,6}\d{6}[CP]\d{8}$/i.test(order.symbol.trim())) return null;
  const trade = tradeTextForOrder(order);
  return trade ? lossStudyHref(order.fundAccountId, trade) : null;
}

/** Address that opens the study of an account's holdings with the default inputs. */
export function lossStudyHref(fundAccountId?: string | null, trades = ""): string {
  const params = writeLossStudyForm(new URLSearchParams(fundAccountId ? { fundAccountId } : {}), { ...EMPTY_LOSS_STUDY_FORM, trades });
  return `${WORKSTATION_ROUTE_CATALOG.portfolio}?${params}#${PORTFOLIO_LOSS_STUDY_SECTION_ID}`;
}
