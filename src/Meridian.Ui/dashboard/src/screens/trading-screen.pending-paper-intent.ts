import { isWholeOrderQuantity } from "./trading-screen.order-rules";
import type { OrderSubmitRequest } from "@/types";

export const unresolvedPaperIntentMessage =
  "The submission response was unavailable. Check this intent before replacing the order.";

/** Older tickets retained the account's original GUID casing. Never fold the operator key. */
export function paperIntentKey(owner: string | null | undefined, account: string | null): string | null {
  if (!owner || !account) return null;
  const prefix = `meridian.workstation.paper-order-intent.v1.${owner}.`;
  const canonical = prefix + account.toLowerCase();
  try {
    if (window.sessionStorage.getItem(canonical) === null) {
      return Object.keys(window.sessionStorage).find(key =>
        key.startsWith(prefix) && key.slice(prefix.length).toLowerCase() === account.toLowerCase()
      ) ?? canonical;
    }
  } catch {
    // A write to the canonical key must still succeed before the command is sent.
  }
  return canonical;
}

export function readPendingPaperIntent(key: string | null, fundAccountId?: string | null): OrderSubmitRequest | null {
  if (!key || !fundAccountId) return null;

  try {
    const request = JSON.parse(window.sessionStorage.getItem(key) ?? "null") as OrderSubmitRequest | null;
    if (request?.fundAccountId?.toLowerCase() === fundAccountId.toLowerCase() && request.type === "Market" &&
        (request.side === "Buy" || request.side === "Sell") && isWholeOrderQuantity(request.quantity) &&
        request.stopPrice == null && request.limitPrice == null && (request.sessionIntent == null || request.sessionIntent === "RegularOnly") &&
        typeof request.symbol === "string" && request.symbol.length > 0 &&
        typeof request.intentId === "string" && /^[0-9a-f-]{36}$/i.test(request.intentId)) {
      return request;
    }
  } catch {
    // A fresh intent is saved successfully before it can be submitted.
  }
  return null;
}

export function clearPendingPaperIntent(key: string | null) {
  if (!key) return;
  try {
    window.sessionStorage.removeItem(key);
  } catch {
    // A retained receipt still makes a repeated check safe.
  }
}
