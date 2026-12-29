import type { OrderSubmitRequest, TradingRiskState } from "@/types";
import { isOrderImpactForDraft, type ServerOrderPreview } from "@/lib/api/execution-workflows.api";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { equalExactDecimals } from "@/lib/exact-financial-value";
import { formatFinancialValue } from "@/lib/financial-value-format";
import { formatTaxDecimal, isTaxDecimalText } from "@/lib/ledger-tax-results-format";
import { isPositiveOrderDecimal } from "@/lib/order-request";
import type { TradingPositionSource } from "@/lib/trading-book-availability";
import { normalizeOrderSymbol, typeLabels, usesLimitPrice } from "./trading-screen.order-rules";
import { validateOrderTicketForm } from "./trading-screen.order-ticket-state";

export type OrderPreviewLevel = "info" | "warning" | "danger";
export type OrderPreviewPriceSource = "limit" | "bid" | "ask" | "none";
export type OrderPreviewEffect =
  | "open-long"
  | "open-short"
  | "add-long"
  | "add-short"
  | "reduce-long"
  | "reduce-short"
  | "close-long"
  | "close-short"
  | "flip-to-short"
  | "flip-to-long";

export interface OrderPreviewWarning {
  id: string;
  level: OrderPreviewLevel;
  message: string;
}

export interface OrderPreviewExistingPosition {
  symbol: string;
  signedQuantity: string;
}

export interface OrderPreview {
  available: boolean;
  symbol: string;
  side: OrderSubmitRequest["side"];
  type: OrderSubmitRequest["type"];
  quantity: OrderSubmitRequest["quantity"];
  referencePrice: string | null;
  referencePriceLabel: string;
  priceSource: OrderPreviewPriceSource;
  priceSourceLabel: string;
  notional: string | null;
  notionalLabel: string;
  existing: OrderPreviewExistingPosition | null;
  effect: OrderPreviewEffect | null;
  effectLabel: string;
  effectDetail: string;
  resultingSignedQuantity: string | null;
  resultingPositionLabel: string;
  warnings: OrderPreviewWarning[];
  riskNote: string | null;
  summaryLine: string;
  ariaSummary: string;
}

export interface BuildOrderPreviewOptions extends TradingPositionSource {
  form: OrderSubmitRequest;
  risk: TradingRiskState | null;
  fundAccountId?: string | null;
  serverPreview?: ServerOrderPreview | null;
}


function describeOrderEffectLabel(effect: OrderPreviewEffect): string {
  switch (effect) {
    case "open-long":
      return "Opens new long position";
    case "open-short":
      return "Opens new short position";
    case "add-long":
      return "Adds to existing long position";
    case "add-short":
      return "Adds to existing short position";
    case "reduce-long":
      return "Reduces existing long position";
    case "reduce-short":
      return "Reduces existing short position";
    case "close-long":
      return "Closes existing long position";
    case "close-short":
      return "Closes existing short position";
    case "flip-to-short":
      return "Flips long position to short";
    case "flip-to-long":
      return "Flips short position to long";
  }
}

/** Classify the server's signed endpoints. The browser must not reconstruct a position from rows. */
function direction(value: string) {
  return !/[1-9]/.test(value) ? "Flat" : value.startsWith("-") ? "Short" : "Long";
}

function positionEffect(before: string, after: string, side: OrderSubmitRequest["side"]): OrderPreviewEffect | null {
  const from = direction(before);
  const to = direction(after);
  if (from === "Flat") return to === "Flat" ? null : to === "Long" ? "open-long" : "open-short";
  if (to === "Flat") return from === "Long" ? "close-long" : "close-short";
  if (to !== from) return to === "Long" ? "flip-to-long" : "flip-to-short";
  if (to === "Long") return side === "Buy" ? "add-long" : "reduce-long";
  return side === "Sell" ? "add-short" : "reduce-short";
}

function positionLabel(value: string, symbol: string, unit: string) {
  const side = direction(value);
  return side === "Flat" ? `Flat ${symbol}` : `${side} ${formatTaxDecimal(value.replace(/^-/, ""))} ${symbol} ${unit}`;
}

function money(value: string | null, currency: string | null) {
  return value === null ? VALUE_STATE_LABELS.unavailable
    : formatFinancialValue({ exactValue: value, currency, availability: "Complete" }, "money");
}

export function buildOrderPreview({ form, positionsAvailable, risk, fundAccountId, serverPreview }: BuildOrderPreviewOptions): OrderPreview {
  const { side, type, quantity } = form;
  const symbol = normalizeOrderSymbol(form.symbol);
  const draft = { ...form, symbol, fundAccountId: fundAccountId ?? form.fundAccountId };
  const valid = validateOrderTicketForm(form) === null;
  const candidate = serverPreview?.impact;
  const impact = valid && positionsAvailable !== false && candidate && draft.fundAccountId
    && (!form.fundAccountId || form.fundAccountId.toLowerCase() === draft.fundAccountId.toLowerCase())
    && isOrderImpactForDraft(candidate, draft)
    && Date.parse(serverPreview.expiresAt) > Date.now() ? candidate : null;
  const identified = impact?.securityId?.trim() && isTaxDecimalText(impact.contractMultiplier)
    && isPositiveOrderDecimal(impact.contractMultiplier);
  const unit = identified && typeof impact?.unit === "string" ? impact.unit.trim() : null;
  const currency = impact?.currency && /^[A-Z]{3}$/.test(impact.currency) ? impact.currency : null;
  const before = isTaxDecimalText(impact?.currentQuantity) && unit ? impact.currentQuantity : null;
  const after = before !== null && isTaxDecimalText(impact?.projectedQuantity) ? impact.projectedQuantity : null;
  const effect = before !== null && after !== null ? positionEffect(before, after, side) : null;
  const existing = before === null ? null : { symbol, signedQuantity: before };
  const resultingPositionLabel = after !== null && unit
    ? positionLabel(after, symbol, unit) : VALUE_STATE_LABELS.unavailable;
  const observedAt = impact?.observedAt ?? serverPreview?.reference?.observedAt;
  const quoted = observedAt && Number.isFinite(Date.parse(observedAt));
  const priceSource: OrderPreviewPriceSource = !impact || !unit || !currency || !isTaxDecimalText(impact.price)
    || !isPositiveOrderDecimal(impact.price) ? "none"
    : impact.priceBasis === "Limit" && usesLimitPrice(type) && equalExactDecimals(impact.price, form.limitPrice) ? "limit"
    : quoted && side === "Sell" && impact.priceBasis === "Bid" ? "bid"
    : quoted && side === "Buy" && impact.priceBasis === "Ask" ? "ask" : "none";
  const referencePrice = priceSource === "none" ? null : impact?.price ?? null;
  const notional = referencePrice && isTaxDecimalText(impact?.estimatedNotional)
    ? impact.estimatedNotional : null;
  const notionalLabel = money(notional, currency);
  const referencePriceLabel = money(referencePrice, currency);
  const priceSourceLabel = priceSource === "limit" ? "Limit price"
    : priceSource === "none" ? "No reference price"
    : `${impact?.priceBasis} · ${formatTimestamp(new Date(observedAt!))}`;
  const warnings: OrderPreviewWarning[] = [];
  if (valid && !referencePrice) warnings.push({ id: "no-reference-price", level: "warning",
    message: "No verified reference price. The estimated notional is unavailable." });
  if (effect?.startsWith("flip-")) warnings.push({ id: "position-flip", level: "danger",
    message: "This order would reverse the current position if filled in full." });
  if (effect === "open-short" || effect === "add-short") warnings.push({ id: "short-exposure", level: "warning",
    message: "This order increases short exposure. Confirm that the account permits short selling." });
  if (risk?.state === "Constrained" || risk?.state === "Observe") warnings.push({
    id: `risk-${risk.state.toLowerCase()}`, level: risk.state === "Constrained" ? "danger" : "warning",
    message: `Risk ${risk.state.toLowerCase()}. ${risk.summary}`
  });
  const effectLabel = effect ? describeOrderEffectLabel(effect) : "Position impact unavailable";
  const movement = before !== null && effect && unit
    ? `${positionLabel(before, symbol, unit)} → ${resultingPositionLabel} if filled in full.`
    : "Position impact is unavailable.";
  const multiplier = unit && isTaxDecimalText(impact?.contractMultiplier)
    ? `Multiplier ${formatTaxDecimal(impact.contractMultiplier)}.` : null;
  const effectDetail = [movement, impact?.executionMode, multiplier, impact?.unavailableReason].filter(Boolean).join(" ");
  const summaryLine = valid ? `${side} ${quantity} ${symbol} ${typeLabels[type].toLowerCase()}.`
    : "Enter a symbol and quantity and complete the order terms.";
  return {
    available: effect !== null, symbol, side, type, quantity,
    referencePrice, referencePriceLabel, priceSource, priceSourceLabel,
    notional, notionalLabel, existing, effect, effectLabel, effectDetail,
    resultingSignedQuantity: after, resultingPositionLabel, warnings,
    riskNote: risk?.state === "Unavailable" ? "Risk evidence unavailable." : null,
    summaryLine,
    ariaSummary: `${summaryLine} ${effectDetail} Estimated notional ${notionalLabel}. ${priceSourceLabel} ${referencePriceLabel}.`
  };
}
