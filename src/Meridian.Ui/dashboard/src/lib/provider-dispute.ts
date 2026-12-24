/**
 * Wording for the display-only provider disagreement annotation recorded on dispatched orders.
 * The annotation is evidence that two market-data providers disagreed on the order's symbol
 * beyond the cross-provider tolerance shortly before dispatch. It never blocked the order.
 */
import { formatUtcTimestamp } from "@/lib/format";
import type { ProviderDispute } from "@/lib/api/execution-workflows.api";

const FIELD_LABELS: Record<string, string> = { Price: "trade price", BidPrice: "bid", AskPrice: "ask" };

function formatBps(value: number) {
  return Number.isFinite(value) ? `${Number(value.toFixed(2))} bps` : "an unknown amount";
}

function formatInstant(value: string) {
  const instant = Date.parse(value);
  return Number.isFinite(instant) ? formatUtcTimestamp(new Date(instant), { precision: "second" }) : "an unknown time";
}

/** Short label for a blotter cell, e.g. "Disputed · 125.5 bps". */
export function providerDisputeBadge(dispute: ProviderDispute): string {
  return `Disputed · ${formatBps(dispute.magnitudeBasisPoints)}`;
}

/** Full sentence for the order detail. */
export function describeProviderDispute(dispute: ProviderDispute): string {
  const field = FIELD_LABELS[dispute.field] ?? dispute.field;
  const tolerance = Number.isFinite(dispute.tolerancePercent) ? `${dispute.tolerancePercent}%` : "the configured tolerance";
  const scope = dispute.assetClass ? `${dispute.assetClass} tolerance` : "tolerance";
  const others = dispute.disagreementCount > 1 ? `; ${dispute.disagreementCount} disagreements in the prior ${dispute.windowSeconds}s` : "";
  return `${dispute.provider1} and ${dispute.provider2} disagreed on the ${field} by ${formatBps(dispute.magnitudeBasisPoints)}`
    + ` (${scope} ${tolerance}) at ${formatInstant(dispute.observedAt)}${others}.`
    + " Recorded for review only; the order was not held.";
}
