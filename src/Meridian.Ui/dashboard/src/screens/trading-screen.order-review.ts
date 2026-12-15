import { useEffect, useMemo, useState } from "react";
import { isOrderImpactForDraft, type ServerOrderPreview, type SessionIntent } from "@/lib/api/execution-workflows.api";
import { describeApiError } from "@/lib/api-errors";
import type { OrderSubmitRequest } from "@/types";
import { useBrokerOrderTerms } from "./trading-screen.broker-order-terms";
import { isWholeOrderQuantity, ticketTypes, typeLabels, type TicketType } from "./trading-screen.order-rules";
import { buildOrderSubmitRequest, validateOrderTicketForm } from "./trading-screen.order-ticket-state";
import type { OrderTicketServices } from "./trading-screen.view-model";

interface ReviewOptions {
  services: OrderTicketServices;
  active: boolean;
  account: string | null;
  scopedPaper: boolean;
  bookUnavailable: boolean;
  form: OrderSubmitRequest;
  sessionIntent: SessionIntent;
  evidence: string;
  revision: number;
}

/** Only a server response associated with this precise draft may enable acknowledgement. */
export function useOrderReview({
  services, active, account, scopedPaper, bookUnavailable, form, sessionIntent, evidence, revision
}: ReviewOptions) {
  const { previewOrder, loadOrderTerms } = services;
  const declaration = useBrokerOrderTerms(active ? loadOrderTerms : undefined, JSON.stringify([account, revision]));
  const terms = declaration.terms;
  const availableTypes = ticketTypes.filter(type => (!scopedPaper || type === "Market")
    && (loadOrderTerms ? terms?.orderTypes.includes(type) : type === "Market" || type === "Limit"));
  const termsBlocker = !active ? null
    : loadOrderTerms && !terms ? declaration.error ? "Order types are unavailable. Run checks again." : "Loading order terms…"
    : terms && !terms.timeInForce.includes("Day") ? "This connection has not confirmed support for day orders."
    : !availableTypes.includes(form.type) ? unsupportedType(form.type)
    : scopedPaper && (sessionIntent !== "RegularOnly" || (form.quantity && !isWholeOrderQuantity(form.quantity)))
      ? "This paper book supports regular-session market orders in whole shares."
    : terms?.supportsFractionalShares === false && form.quantity && !isWholeOrderQuantity(form.quantity)
      ? "This connection requires whole quantities."
    : terms?.supportsExtendedHours === false && sessionIntent === "ExtendedHours"
      ? "This connection does not support extended hours."
    : null;
  const enabled = Boolean(active && account && !bookUnavailable && !termsBlocker && !validateOrderTicketForm(form));
  // A replacement owner immediately hides the old response, even before effect cleanup or
  // when the host ignores abort. A change A → B → A still needs a new check.
  const owner = useMemo(() => ({
    previewOrder, form, account, enabled, sessionIntent, evidence, revision, terms
  }), [previewOrder, form, account, enabled, sessionIntent, evidence, revision, terms]);
  const [result, setResult] = useState<{
    owner: typeof owner;
    preview: ServerOrderPreview | null;
    error: string | null;
    clientOrderId: string | null;
  } | null>(null);

  useEffect(() => {
    const { previewOrder, account } = owner;
    if (!owner.enabled || !previewOrder || !account) return;
    const controller = new AbortController();
    const timer = window.setTimeout(async () => {
      try {
        const clientOrderId = `meridian-${crypto.randomUUID()}`;
        const request = { ...buildOrderSubmitRequest(owner.form, account), sessionIntent: owner.sessionIntent, clientOrderId };
        const preview = await previewOrder(request, controller.signal);
        if (controller.signal.aborted) return;
        if (!preview?.fingerprint?.trim() || !Array.isArray(preview.checks)
          || typeof preview.canSubmit !== "boolean" || typeof preview.requiresApproval !== "boolean"
          || (preview.canSubmit && !preview.checks.length)
          || !(Date.parse(preview.evaluatedAt) < Date.parse(preview.expiresAt))
          || (preview.impact ? !isOrderImpactForDraft(preview.impact, request)
            || (owner.terms && owner.terms.mode !== preview.impact.executionMode) : preview.canSubmit)) {
          throw new Error("The server did not verify the current order and account. Run checks again.");
        }
        setResult({ owner, preview, error: null, clientOrderId });
      } catch (reason) {
        if (!controller.signal.aborted) {
          setResult({ owner, preview: null, clientOrderId: null,
            error: describeApiError(reason, "Authoritative preview is unavailable.").summary });
        }
      }
    }, 250);
    return () => { controller.abort(); window.clearTimeout(timer); };
  }, [owner]);

  const current = result?.owner === owner ? result : null;
  const preview = current?.preview ?? null;
  const [expired, setExpired] = useState<ServerOrderPreview | null>(null);
  useEffect(() => {
    if (!preview) return;
    const timer = window.setTimeout(() => setExpired(preview), Math.max(0, Date.parse(preview.expiresAt) - Date.now()));
    return () => window.clearTimeout(timer);
  }, [preview]);
  const serverPreviewExpired = preview !== null && (preview === expired || Date.parse(preview.expiresAt) <= Date.now());
  const serverPreviewLoading = Boolean(previewOrder && enabled && !current);
  return {
    declaration, availableTypes, termsBlocker,
    serverPreview: serverPreviewExpired ? null : preview,
    serverPreviewError: current?.error ?? null,
    serverPreviewLoading, serverPreviewExpired,
    blocked: Boolean(previewOrder && (!preview?.canSubmit || serverPreviewExpired)),
    clientOrderId: current?.clientOrderId
  };
}

function unsupportedType(type: TicketType) {
  return `${typeLabels[type]} orders are unavailable on this route. Select a supported order type.`;
}
