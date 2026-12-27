// Server-computed consequence for the Live Quotes quick-trade ticket. The quick ticket used to
// submit straight from the form; it now asks the execution preview endpoint (the same one the
// Trading ticket uses) what the order would do, binds the preview to one client order id, and
// lets the operator acknowledge only a current, submittable preview. Split from
// live-quotes-screen.quick-trade.ts (ADR-017 no-new-god-file ratchet).
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";

import { isOrderImpactForDraft, type ServerOrderPreview } from "@/lib/api/execution-workflows.api";
import type { OrderSubmitRequest } from "@/types";

export type QuickTradePreviewOrder = (request: OrderSubmitRequest, signal?: AbortSignal) => Promise<ServerOrderPreview>;

export interface QuickTradePreviewState {
  preview: ServerOrderPreview | null;
  loading: boolean;
  error: string | null;
  expired: boolean;
  /** The client order id the preview was computed for; submission must reuse it. */
  clientOrderId: string | null;
  /** Why the ticket cannot be acknowledged yet; null when the preview allows submission. */
  blockedReason: string | null;
  /** Retires the current preview and its client order id, then previews again. */
  renew: () => void;
}

export const QUICK_TRADE_PREVIEW_DEBOUNCE_MS = 250;

function mintClientOrderId(): string {
  const id = typeof crypto !== "undefined" && typeof crypto.randomUUID === "function"
    ? crypto.randomUUID()
    : `${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;
  return `meridian-${id}`;
}

function toMessage(error: unknown): string {
  return error instanceof Error && error.message ? error.message : "The order preview is unavailable.";
}

/**
 * Previews `request` whenever it changes. `request` is null while the ticket is incomplete or has
 * no fund account; the hook then holds no preview and reports `blockedReason` from `missingReason`.
 */
export function useQuickTradePreview({
  request,
  requestKey,
  missingReason,
  previewOrder
}: {
  request: OrderSubmitRequest | null;
  /** Stable identity of `request`; a new key retires the previous preview. */
  requestKey: string;
  missingReason: string | null;
  previewOrder: QuickTradePreviewOrder | undefined;
}): QuickTradePreviewState {
  const [preview, setPreview] = useState<ServerOrderPreview | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [now, setNow] = useState(() => Date.now());
  const [revision, setRevision] = useState(0);
  const clientOrderIdRef = useRef<string | null>(null);
  const [clientOrderId, setClientOrderId] = useState<string | null>(null);
  const requestRef = useRef(request);
  requestRef.current = request;
  // Held by reference so a caller passing a fresh function each render does not re-preview.
  const previewOrderRef = useRef(previewOrder);
  previewOrderRef.current = previewOrder;
  const hasPreviewService = previewOrder !== undefined;

  useLayoutEffect(() => {
    setPreview(null);
    setError(null);
    clientOrderIdRef.current = null;
    setClientOrderId(null);
    const current = requestRef.current;
    const previewOrder = previewOrderRef.current;
    if (!current || !previewOrder) {
      setLoading(false);
      return;
    }

    const controller = new AbortController();
    setLoading(true);
    const timer = window.setTimeout(() => {
      const id = mintClientOrderId();
      clientOrderIdRef.current = id;
      void previewOrder({ ...current, sessionIntent: "RegularOnly", clientOrderId: id }, controller.signal)
        .then((result) => {
          if (controller.signal.aborted) return;
          if (result.canSubmit && (!result.impact || !isOrderImpactForDraft(result.impact, current))) {
            throw new Error("The preview does not match the selected account and order.");
          }
          setPreview(result);
          setClientOrderId(id);
          setNow(Date.now());
        })
        .catch((failure: unknown) => {
          if (controller.signal.aborted) return;
          clientOrderIdRef.current = null;
          setError(toMessage(failure));
        })
        .finally(() => {
          if (!controller.signal.aborted) setLoading(false);
        });
    }, QUICK_TRADE_PREVIEW_DEBOUNCE_MS);

    return () => {
      controller.abort();
      window.clearTimeout(timer);
    };
  }, [hasPreviewService, requestKey, revision]);

  useEffect(() => {
    if (!preview) return;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [preview]);

  const renew = useCallback(() => setRevision((value) => value + 1), []);

  const expired = preview !== null && !(Date.parse(preview.expiresAt) > now);
  const blockedReason = !previewOrder
    ? "The order preview service is not available."
    : missingReason
      ?? (loading ? "Checking the order with Meridian execution controls."
        : error ? `The order preview failed: ${error}`
          : !preview ? "Waiting for the order preview."
            : expired ? "The order preview expired. Run checks again before submitting."
              : !preview.canSubmit ? "Execution controls would refuse this order. Review the failed checks."
                : null);

  return useMemo(
    () => ({ preview, loading, error, expired, clientOrderId, blockedReason, renew }),
    [blockedReason, clientOrderId, error, expired, loading, preview, renew]
  );
}
