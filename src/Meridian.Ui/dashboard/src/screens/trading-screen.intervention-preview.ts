import { getStrategyInterventionPreview } from "@/lib/api/trading-strategy.api";
import { formatEnumLabel } from "@/lib/display-labels";
import { formatQuantity, VALUE_STATE_LABELS } from "@/lib/format";
import type { StrategyInterventionPreview } from "@/types";

export type InterventionAction = "pause" | "stop";

/** The preview is advisory: a failed load is reported, and the command stays available. */
export type InterventionPreviewLoad =
  | { status: "loading" }
  | { status: "loaded"; preview: StrategyInterventionPreview }
  | { status: "failed"; message: string };

const PREVIEW_TIMEOUT_MS = 10_000;

function isPreview(value: unknown): value is StrategyInterventionPreview {
  if (!value || typeof value !== "object") return false;
  const candidate = value as Partial<StrategyInterventionPreview>;
  return typeof candidate.commandAccepted === "boolean"
    && Array.isArray(candidate.effects)
    && Array.isArray(candidate.warnings)
    && Array.isArray(candidate.workingOrders?.orders)
    && Array.isArray(candidate.positions?.positions)
    && typeof candidate.authorization?.state === "string";
}

/** Reads the preview, giving up after ten seconds so a silent service cannot hold the command back. */
export async function readStrategyInterventionPreview(
  strategyId: string,
  action: InterventionAction,
  timeoutMs = PREVIEW_TIMEOUT_MS
): Promise<StrategyInterventionPreview> {
  const controller = new AbortController();
  let timedOut = false;
  const timer = setTimeout(() => { timedOut = true; controller.abort(); }, timeoutMs);
  try {
    const preview: unknown = await getStrategyInterventionPreview(strategyId, action, { signal: controller.signal });
    if (!isPreview(preview)) throw new Error("The service returned a preview the workstation could not read");
    return preview;
  } catch (failure) {
    if (timedOut) throw new Error("The service did not answer in time", { cause: failure });
    throw failure;
  } finally {
    clearTimeout(timer);
  }
}

/** Settles to a loaded or failed state; it never rejects. */
export async function loadInterventionPreview(read: () => Promise<StrategyInterventionPreview>): Promise<InterventionPreviewLoad> {
  try {
    return { status: "loaded", preview: await read() };
  } catch (failure) {
    const message = failure instanceof Error && failure.message.trim() ? failure.message.trim() : "The service gave no reason";
    return { status: "failed", message };
  }
}

/**
 * The preview never holds the confirm button back. It is a reading taken a moment ago: while it
 * loads, when it fails, and when it expects a refusal, an operator who must stop a strategy can
 * still send the command, and the service's own answer is what counts.
 */
export function interventionConfirmBlock(_load: InterventionPreviewLoad | null | undefined): string | null {
  return null;
}

export function interventionPreviewFailureText(message: string): string {
  return `The preview could not be loaded: ${message.replace(/[.\s]+$/, "")}. The command can still be sent; nothing is known about open orders or positions.`;
}

export interface InterventionOrderRow {
  orderId: string;
  symbol: string;
  side: string;
  type: string;
  /** Remaining of ordered, e.g. "60 of 100". */
  remainingText: string;
  limitText: string;
  status: string;
}

export interface InterventionHeldOrderRow {
  /** Position in the list; the preview carries no approval identifier. */
  rowId: string;
  symbol: string;
  side: string;
  type: string;
  quantityText: string;
  limitText: string;
  /** "Waiting for a decision", "Approved, not yet sent" or "Being sent now". */
  status: string;
  reason: string;
}

const HELD_STATUS_LABELS: Record<string, string> = {
  PendingApproval: "Waiting for a decision",
  Approved: "Approved, not yet sent",
  BeingSent: "Being sent now"
};

/** Shown when the service sent no approval-queue reading. Unknown is not empty. */
export const APPROVAL_QUEUE_NOT_READ = "The approval queue was not read, so orders waiting for risk approval are unknown.";

export interface InterventionPreviewDisplay {
  statusText: string;
  runText: string;
  observedAt: string;
  /** Set when the service expected to refuse the command at the time of the reading. The command can still be sent. */
  refusal: string | null;
  will: string[];
  willNot: string[];
  blocks: string[];
  orders: { detail: string; rows: InterventionOrderRow[]; withheldText: string | null };
  /** Orders held for risk approval. An unread queue contributes its detail line and no rows. */
  heldOrders: { detail: string; splitText: string | null; rows: InterventionHeldOrderRow[]; withheldText: string | null };
  positions: { detail: string; rows: Array<{ symbol: string; quantityText: string }> };
  authorizationText: string | null;
  warnings: string[];
}

function textsFor(preview: StrategyInterventionPreview, applies: "will" | "will-not" | "blocks"): string[] {
  return preview.effects.filter((effect) => effect.applies === applies && effect.text?.trim()).map((effect) => effect.text.trim());
}

/** Display rows for a loaded preview. A source that could not be read contributes its detail line and no rows. */
export function buildInterventionPreviewDisplay(preview: StrategyInterventionPreview): InterventionPreviewDisplay {
  const { workingOrders, positions, authorization } = preview;
  const orderRows = workingOrders.state === "observed" ? workingOrders.orders : [];
  const positionRows = positions.state === "observed" ? positions.positions : [];
  const withheld = workingOrders.state === "unavailable" ? null : workingOrders.withheldCount;
  const queue = preview.approvalQueue ?? null;
  const heldRows = queue?.state === "observed" && Array.isArray(queue.orders) ? queue.orders : [];
  const heldWithheld = !queue || queue.state === "unavailable" ? null : queue.withheldCount;
  const heldSplit = queue?.state === "observed" && queue.awaitingDecisionCount != null && queue.approvedNotSentCount != null
    ? `${queue.awaitingDecisionCount} waiting for a decision, ${queue.approvedNotSentCount} approved and not yet sent`
      + (queue.beingSentCount ? `, ${queue.beingSentCount} being sent now and past withdrawing.` : ".")
    : null;
  const mode = preview.runMode ? ` (${preview.runMode.toLowerCase()} run)` : "";

  return {
    statusText: formatEnumLabel(preview.status, VALUE_STATE_LABELS.unavailable),
    runText: preview.runId ? `${preview.runId}${mode}` : "No open run",
    observedAt: preview.observedAt,
    refusal: preview.commandAccepted ? null : preview.commandRefusal?.trim() || "The service will not accept this command now.",
    will: textsFor(preview, "will"),
    willNot: textsFor(preview, "will-not"),
    blocks: textsFor(preview, "blocks"),
    orders: {
      detail: workingOrders.detail,
      rows: orderRows.map((order) => ({
        orderId: order.orderId,
        symbol: order.symbol,
        side: formatEnumLabel(order.side, VALUE_STATE_LABELS.unavailable),
        type: formatEnumLabel(order.type, VALUE_STATE_LABELS.unavailable),
        remainingText: `${formatQuantity(order.remainingQuantity)} of ${formatQuantity(order.quantity)}`,
        limitText: order.limitPrice == null ? VALUE_STATE_LABELS.notApplicable : formatQuantity(order.limitPrice, { minDecimals: 2 }),
        status: formatEnumLabel(order.status, VALUE_STATE_LABELS.unavailable)
      })),
      withheldText: withheld != null && withheld > 0
        ? `${withheld} order(s) are not shown because your access does not cover their account.`
        : null
    },
    heldOrders: {
      detail: queue?.detail?.trim() || APPROVAL_QUEUE_NOT_READ,
      splitText: heldSplit,
      rows: heldRows.map((order, index) => ({
        rowId: `held-${index + 1}`,
        symbol: order.symbol,
        side: formatEnumLabel(order.side, VALUE_STATE_LABELS.unavailable),
        type: formatEnumLabel(order.type, VALUE_STATE_LABELS.unavailable),
        quantityText: formatQuantity(order.quantity),
        limitText: order.limitPrice == null ? VALUE_STATE_LABELS.notApplicable : formatQuantity(order.limitPrice, { minDecimals: 2 }),
        status: HELD_STATUS_LABELS[order.status] ?? formatEnumLabel(order.status, VALUE_STATE_LABELS.unavailable),
        reason: order.reason
      })),
      withheldText: heldWithheld != null && heldWithheld > 0
        ? `${heldWithheld} held order(s) are not shown because your access does not cover their account.`
        : null
    },
    positions: {
      detail: positions.detail,
      rows: positionRows.map((position) => ({ symbol: position.symbol, quantityText: formatQuantity(position.quantity, { signed: true }) }))
    },
    authorizationText: authorization.state === "not-applicable"
      ? null
      : authorization.state === "unavailable"
        ? authorization.detail
        : `${formatEnumLabel(authorization.state)}. ${authorization.detail}`,
    warnings: preview.warnings.filter((warning) => warning?.trim())
  };
}
