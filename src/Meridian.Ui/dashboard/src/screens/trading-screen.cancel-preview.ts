import { getExecutionControls } from "@/lib/api";
import { isApiError } from "@/lib/api-errors";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import type { CancelAllPreview, TradingActionResult } from "@/types";

export type { CancelAllPreview } from "@/types";

const missingPreview = "The cancellation scope and permission could not be verified.";
const hasText = (value: unknown): value is string => typeof value === "string" && value.trim().length > 0;

/** The selected account can have no visible orders while the configured manager has work. */
export function cancelAllDisabledReason(preview: CancelAllPreview | null | undefined): string | null {
  if (!preview || preview.scope !== "ConfiguredOrderManager") return missingPreview;
  if (preview.eligible !== true || hasText(preview.unavailableReason)) {
    return hasText(preview.unavailableReason) ? preview.unavailableReason : "Cancellation is unavailable for this operator.";
  }
  if (!hasText(preview.scopeDescription) || !hasText(preview.verificationLimit) ||
    !hasText(preview.observedAt) || !Number.isFinite(Date.parse(preview.observedAt))) return missingPreview;

  const { orderIds, openOrderCount } = preview;
  if (openOrderCount == null || !Number.isSafeInteger(openOrderCount) || openOrderCount < 0) return missingPreview;
  if (!Array.isArray(orderIds) || !orderIds.every(hasText) ||
    new Set(orderIds).size !== orderIds.length || orderIds.length !== openOrderCount) {
    return "The order manager returned inconsistent open-order evidence.";
  }
  return null;
}

export async function readCancelAllPreview(): Promise<CancelAllPreview> {
  const preview = (await getExecutionControls())?.cancelAll;
  if (!preview) throw new Error(missingPreview);
  return preview;
}

export async function loadCancelAllReview(read?: () => Promise<CancelAllPreview>): Promise<CancelAllPreview> {
  if (!read) throw new Error(missingPreview);
  const preview = await read();
  const reason = cancelAllDisabledReason(preview);
  if (reason) throw new Error(reason);
  return preview;
}

export function describeCancelAll(preview?: CancelAllPreview | null): string {
  if (!preview) return "Verify the configured order manager’s scope and cancellation permission before confirming.";
  const count = preview.openOrderCount ?? preview.orderIds?.length;
  const population = count == null ? "The local open-order count is unavailable."
    : `The manager reported ${pluralizeCount(count, "open order")} at ${formatTimestamp(preview.observedAt, { precision: "second" })}.`;
  return [preview.scopeDescription, population, preview.verificationLimit,
    "The open book can change before execution. Cancellation leaves the circuit breaker unchanged and cannot reverse fills."].join(" ");
}

function sameOrderIds(a?: string[] | null, b?: string[] | null) {
  if (!a || !b) return !a && !b;
  const ids = new Set(a);
  return a.length === b.length && b.every(id => ids.has(id));
}

/** Re-check immediately before dispatch. The server still owns the command and its authorization. */
export async function executeReviewedCancellation(
  reviewed: CancelAllPreview,
  services: { getCancelAllPreview?: () => Promise<CancelAllPreview>; cancelAllOrders: () => Promise<TradingActionResult> },
  isCurrent: () => boolean
): Promise<TradingActionResult> {
  const latest = await loadCancelAllReview(services.getCancelAllPreview).catch((error: unknown) => {
    const reason = error instanceof Error ? error.message : missingPreview;
    throw new Error(`Cancellation was not sent. ${reason} Reopen the review before retrying.`, { cause: error });
  });
  if (!isCurrent() || latest.scope !== reviewed.scope || latest.scopeDescription !== reviewed.scopeDescription ||
    latest.verificationLimit !== reviewed.verificationLimit || latest.openOrderCount !== reviewed.openOrderCount ||
    !sameOrderIds(latest.orderIds, reviewed.orderIds)) {
    throw new Error("Cancellation was not sent. The review changed. Reopen it and check the current scope and orders.");
  }
  try {
    const result = await services.cancelAllOrders();
    if (!result || typeof result !== "object") throw new Error("Missing cancellation receipt.");
    return result;
  } catch (error) {
    if (isApiError(error) && [401, 403].includes(error.status)) {
      throw new Error(`Cancellation denied. ${error.message} Check order management permission before retrying.`, { cause: error });
    }
    if (isApiError(error) && [400, 404, 405, 409, 422, 429].includes(error.status)) {
      throw new Error(`Cancellation rejected. ${error.message} Inspect order status before retrying.`, { cause: error });
    }
    throw new Error("Cancellation outcome unknown. Inspect order status and verify the broker book before retrying.", { cause: error });
  }
}
