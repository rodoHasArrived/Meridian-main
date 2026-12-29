import { formatQuantity } from "@/lib/format";
import type { NetSymbolPosition } from "@/types";

export type OrderTicketSide = "Buy" | "Sell" | string;

export interface HeldExposureView {
  tone: "info" | "warning";
  title: string;
  rows: { label: string; value: string }[];
  effectText: string | null;
  scopeText: string;
}

const SCOPE_TEXT = "Quantities across the accounts and active strategy runs you can see, from the same aggregation pre-trade risk uses. "
  + "No price, value or currency. Zero means no visible holding, not proof that no other fund holds the symbol; this ticket's account may hold only part of it.";

/** Parses the ticket quantity the operator typed; anything that is not a positive finite number gives no projection. */
export function parseTicketQuantity(value: string): number | null {
  const parsed = Number(value.trim());
  return value.trim() !== "" && Number.isFinite(parsed) && parsed > 0 ? parsed : null;
}

/**
 * What the operator already holds of the ticket's symbol, and how this order would move the visible
 * net quantity. The projection is arithmetic on quantities only: it is not a fill, a risk decision or
 * a position in the ticket's own account.
 */
export function buildHeldExposureView(exposure: NetSymbolPosition, side: OrderTicketSide, quantity: number | null): HeldExposureView {
  const { netQuantity: net, grossQuantity: gross } = exposure;
  const held = gross !== 0;
  const rows = [
    { label: "Net held", value: formatQuantity(net, { signed: true }) },
    { label: "Gross held", value: formatQuantity(gross) }
  ];

  let effectText: string | null = null;
  let tone: HeldExposureView["tone"] = "info";
  if (quantity !== null && (side === "Buy" || side === "Sell")) {
    const signed = side === "Buy" ? quantity : -quantity;
    const after = net + signed;
    rows.push({ label: "Net after this order", value: formatQuantity(after, { signed: true }) });
    if (net !== 0 && Math.sign(after) !== 0 && Math.sign(after) !== Math.sign(net)) {
      tone = "warning";
      effectText = `This order would reverse the visible net position from ${formatQuantity(net, { signed: true })} to ${formatQuantity(after, { signed: true })}.`;
    } else if (net !== 0 && after === 0) {
      effectText = "This order would flatten the visible net position.";
    } else if (net !== 0 && Math.abs(after) < Math.abs(net)) {
      effectText = "This order would reduce the visible net position.";
    } else if (net !== 0) {
      tone = "warning";
      effectText = "This order would add to a position already held.";
    } else if (held) {
      effectText = "Long and short holdings currently offset; this order would open a net position.";
    }
  }

  return {
    tone,
    title: held ? `${exposure.symbol} is already held` : `No visible holding of ${exposure.symbol}`,
    rows,
    effectText,
    scopeText: SCOPE_TEXT
  };
}
