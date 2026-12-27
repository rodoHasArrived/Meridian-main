import type { OrderSubmitRequest } from "@/types";
import { normalizeFundAccountGuid } from "./fund-account-scope";

// System.Decimal has a 96-bit unsigned coefficient and a scale from 0 through 28.
// Reject values the JSON binder would round before constructing the command.
export function isPositiveOrderDecimal(value: unknown): value is string | number {
  if (typeof value === "number") {
    if (!Number.isFinite(value) || value > Number.MAX_SAFE_INTEGER) return false;
    value = String(value);
  }
  if (typeof value !== "string" || !/^\d+(?:\.\d+)?$/.test(value)) return false;
  const [whole, fraction = ""] = value.split(".");
  const digits = (whole + fraction).replace(/^0+/, "");
  return fraction.length <= 28 && digits.length > 0 && digits.length <= 29
    && BigInt(digits) <= 79228162514264337593543950335n;
}

export const ticketTypes: OrderSubmitRequest["type"][] = ["Market", "Limit", "StopMarket", "StopLimit"];

export function usesLimitPrice(type: OrderSubmitRequest["type"]) {
  return type === "Limit" || type === "StopLimit";
}

export function usesStopPrice(type: OrderSubmitRequest["type"]) {
  return type === "StopMarket" || type === "StopLimit";
}

export function isWholeOrderQuantity(quantity: OrderSubmitRequest["quantity"]) {
  return isPositiveOrderDecimal(quantity) && /^\d+(?:\.0+)?$/.test(String(quantity));
}

/** Preview and submit share one wire shape. Never reinterpret a price as a different order term. */
export function orderRequestBody(request: OrderSubmitRequest): Omit<OrderSubmitRequest, "previewRevision"> {
  const { type, fundAccountId, stopPrice, limitPrice, previewRevision } = request;
  if (!ticketTypes.includes(type)) throw new Error("Select a supported order type.");
  if (fundAccountId != null && (!normalizeFundAccountGuid(fundAccountId)
    || fundAccountId.trim() === "00000000-0000-0000-0000-000000000000")) {
    throw new Error("Select a valid fund account.");
  }
  if (!isPositiveOrderDecimal(request.quantity)) throw new Error("Enter a valid positive quantity.");
  if (usesStopPrice(type) ? !isPositiveOrderDecimal(stopPrice) : stopPrice != null) {
    throw new Error("Check the trigger price for this order type.");
  }
  if (usesLimitPrice(type) ? !isPositiveOrderDecimal(limitPrice) : limitPrice != null) {
    throw new Error("Check the limit price for this order type.");
  }
  if (previewRevision !== undefined && !/^[!-~]+$/.test(previewRevision)) throw new Error("Refresh the order preview.");
  const body = { ...request };
  delete body.previewRevision;
  if (!usesStopPrice(type)) delete body.stopPrice;
  if (!usesLimitPrice(type)) delete body.limitPrice;
  return body;
}
