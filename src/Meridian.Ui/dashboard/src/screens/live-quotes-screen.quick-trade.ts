// Quick-trade ticket layer for the live-quotes screen: form state, validation,
// submission lifecycle, and the staged-review view models. Split from
// live-quotes-screen.view-model.ts (ADR-017 no-new-god-file ratchet); that
// module re-exports this one, so existing import paths keep working.
import { useCallback, useLayoutEffect, useMemo, useRef, useState, type FormEvent } from "react";
import { useOrderRecovery } from "@/hooks/order-recovery";
import { useRequestLifecycle, type RequestLifecycleStatus } from "@/hooks/use-request-lifecycle";
import { describeApiError, readOrderSubmissionRefusal } from "@/lib/api-errors";
import { workflowTargetPath } from "@/lib/workspace";
import type { OrderResult, OrderSubmitRequest } from "@/types";
import { exactDecimalText, parseExactDecimal } from "@/lib/exact-financial-value";
import { isPositiveOrderDecimal, isWholeOrderQuantity } from "@/lib/order-request";
import type { ServerOrderPreview } from "@/lib/api/execution-workflows.api";
import { useQuickTradePreview, type QuickTradePreviewOrder, type QuickTradePreviewState } from "./live-quotes-screen.quick-trade-preview";

export type QuickTicketPhase = "idle" | "seeded" | "submitting" | "submitted" | "parked" | "error";

export interface QuickTicketForm {
  side: "Buy" | "Sell";
  type: "Market" | "Limit";
  quantity: string;
  limitPrice: string;
}

export interface QuickTicketState extends QuickTicketForm {
  phase: QuickTicketPhase;
  message: string | null;
  details: string[];
  orderId: string | null;
  validationVisible?: boolean;
  acknowledged: boolean;
  /** Fingerprint of the preview the operator acknowledged; a newer preview needs a new review. */
  acknowledgedPreview?: string | null;
  acknowledgedRevision?: string | null;
  /** What the server recorded for the last submission. */
  receipt?: QuickTicketReceipt | null;
  /** The reason for the order, recorded with it. Not part of the preview. */
  rationale?: string;
}

export const QUICK_TICKET_RATIONALE_MAX_LENGTH = 1000;

/** The record of one quick-ticket submission, from the server's response and its preview. */
export interface QuickTicketReceipt {
  outcome: "accepted" | "parked";
  order: string;
  fundAccountId: string;
  clientOrderId: string;
  orderId: string | null;
  escalationId: string | null;
  previewFingerprint: string;
  estimatedNotional: string | null;
  currency: string | null;
  rationale: string;
  /** This browser's clock when the server answered; the server's own times are on the order. */
  answeredAt: string;
}

/** The server's verdict on the ticket as it stands, shown before the operator acknowledges. */
export interface QuickTicketConsequenceViewModel {
  state: "unavailable" | "loading" | "ready" | "blocked" | "expired" | "failed";
  message: string;
  estimatedNotional: string | null;
  currency: string | null;
  impact: ServerOrderPreview["impact"];
  requiresApproval: boolean;
  checks: ServerOrderPreview["checks"];
  expiresAt: string | null;
  fundAccountId: string | null;
  /** True when re-running the checks is the way forward (expired or failed preview). */
  canRerun: boolean;
}

export interface QuickTicketStatusViewModel {
  id: string;
  role: "status" | "alert";
  tone: "default" | "success" | "danger";
  message: string;
  details: string[];
  showSuccessIcon: boolean;
  showErrorIcon: boolean;
  actions: QuickTicketStatusActionViewModel[];
}

export interface QuickTicketStatusActionViewModel {
  id: string;
  label: string;
  href: string;
  ariaLabel: string;
}

export interface QuickTicketCommandViewModel {
  label: string;
  ariaLabel: string;
  disabled: boolean;
  disabledReason: string | null;
  busy: boolean;
  busyLabel: string;
  variant: "default" | "destructive";
}

export interface QuickTicketReviewAcknowledgementViewModel {
  id: string;
  label: string;
  description: string;
  checked: boolean;
  disabled: boolean;
  disabledReason: string | null;
}

export type QuickTicketField = "side" | "type" | "quantity" | "limitPrice";

export interface QuickTicketRationaleViewModel {
  id: string;
  label: string;
  value: string;
  maxLength: number;
  disabled: boolean;
  /** Why the reason blocks submission, or null when it is acceptable. */
  problem: string | null;
}

export interface QuickTicketFieldViewModel {
  field: QuickTicketField;
  id: string;
  label: string;
  ariaLabel: string;
  placeholder: string | null;
  describedBy: string;
  inputMode: "numeric" | "decimal" | null;
  min: number | null;
  step: number | string | null;
  disabled: boolean;
  disabledReason: string | null;
}

export interface QuickTradeTicketViewModel {
  ticket: QuickTicketState;
  formLabel: string;
  fields: Record<QuickTicketField, QuickTicketFieldViewModel>;
  submitting: boolean;
  priceDisabled: boolean;
  quantityInvalid: boolean;
  priceInvalid: boolean;
  sideToneClass: string;
  reviewAcknowledgement: QuickTicketReviewAcknowledgementViewModel;
  consequence: QuickTicketConsequenceViewModel;
  rationale: QuickTicketRationaleViewModel;
  submitCommand: QuickTicketCommandViewModel;
  status: QuickTicketStatusViewModel;
  seedTicket: (side: "Buy" | "Sell", price: number) => void;
  updateField: <K extends keyof QuickTicketForm>(field: K, value: QuickTicketForm[K]) => void;
  setReviewAcknowledged: (value: boolean) => void;
  setRationale: (value: string) => void;
  /** Re-runs the server checks for the unchanged ticket (after expiry or a failed preview). */
  rerunChecks: () => void;
  submitTicket: (event: FormEvent) => Promise<void>;
  resetTicket: () => void;
  requestStatus: RequestLifecycleStatus;
}

export interface QuickTradeTicketApi {
  submitOrder: (request: OrderSubmitRequest) => Promise<OrderResult>;
  /** The execution preview endpoint. Without it the ticket cannot be acknowledged. */
  previewOrder?: QuickTradePreviewOrder;
}

const idleOrderSubmissionStatus: RequestLifecycleStatus = {
  operation: "quick trade order submission",
  phase: "idle",
  inFlight: false,
  version: 0,
  message: "Ready to submit order.",
  error: null,
  startedAt: null,
  settledAt: null,
  lastSucceededAt: null,
  staleDiscardCount: 0,
  backoff: { attempt: 0, retryCount: 0, nextRetryDelayMs: null, maxRetries: 0 }
};

export const initialQuickTicketState: QuickTicketState = {
  side: "Buy",
  type: "Limit",
  quantity: "",
  limitPrice: "",
  phase: "idle",
  message: null,
  details: [],
  orderId: null,
  validationVisible: false,
  acknowledged: false,
  acknowledgedPreview: null,
  receipt: null,
  rationale: ""
};

export const QUICK_TICKET_NO_ACCOUNT_REASON =
  "Choose a fund account in the scope bar before trading from Live Quotes.";

export function useQuickTradeTicket(
  activeSymbol: string | null,
  api: QuickTradeTicketApi,
  fundAccountId: string | null = null
): QuickTradeTicketViewModel {
  const [ticket, setTicket] = useState<QuickTicketState>(initialQuickTicketState);
  const formValidation = validateQuickTicket(ticket);
  const { unconfirmed, retain, clear } = useOrderRecovery(fundAccountId);
  const recovery = ticket.phase !== "submitting" && unconfirmed
    ? `Submission ${unconfirmed.id} is unconfirmed. Open Trading for this account and run checks again to inspect the journal. Do not resubmit.`
    : null;
  const previewRequest = activeSymbol && fundAccountId && !formValidation && !recovery
    ? buildOrderRequest(activeSymbol, ticket, fundAccountId)
    : null;
  const preview = useQuickTradePreview({
    request: previewRequest,
    requestKey: previewRequest ? JSON.stringify(previewRequest) : `none:${activeSymbol ?? ""}:${fundAccountId ?? ""}`,
    missingReason: recovery ?? (!activeSymbol
      ? "Select a symbol before submitting an order."
      : !fundAccountId
        ? QUICK_TICKET_NO_ACCOUNT_REASON
        : formValidation),
    previewOrder: api.previewOrder
  });
  const previewRef = useRef(preview);
  previewRef.current = preview;
  const activeSymbolRef = useRef(activeSymbol);
  const { start, succeed, fail, finish, invalidate, status: requestStatus } = useRequestLifecycle({
    operation: "quick trade order submission",
    runningMessage: "Submitting quick trade order.",
    successMessage: "Quick trade order submitted.",
    failureMessage: "Quick trade order submission failed.",
    staleMessage: "Older quick trade submission response discarded.",
    maxRetries: 1
  });

  activeSymbolRef.current = activeSymbol;

  const resetTicket = useCallback(() => {
    invalidate();
    setTicket(initialQuickTicketState);
  }, [invalidate]);

  useLayoutEffect(() => {
    invalidate();
    setTicket(initialQuickTicketState);
  }, [activeSymbol, fundAccountId, invalidate]);

  const seedTicket = useCallback((side: "Buy" | "Sell", price: number) => {
    const priceLabel = formatTicketPrice(price);
    const symbolLabel = activeSymbolRef.current ?? "selected symbol";
    setTicket((current) => ({
      ...current,
      side,
      type: "Limit",
      limitPrice: priceLabel,
      phase: "seeded",
      message: buildQuickTicketSeededMessage(symbolLabel, side, priceLabel),
      details: [],
      orderId: null,
      validationVisible: false,
      acknowledged: false
    }));
  }, []);

  const updateField = useCallback(<K extends keyof QuickTicketForm>(field: K, value: QuickTicketForm[K]) => {
    setTicket((current) => ({
      ...current,
      [field]: value,
      ...(field === "type" && value === "Market" ? { limitPrice: "" } : {}),
      phase: resetQuickTicketFeedbackPhase(current.phase),
      message: shouldClearQuickTicketFeedbackMessage(current.phase) ? null : current.message,
      details: shouldClearQuickTicketFeedbackMessage(current.phase) ? [] : current.details,
      validationVisible: true,
      acknowledged: false
    }));
  }, []);

  const setReviewAcknowledged = useCallback((value: boolean) => {
    const fingerprint = previewRef.current.preview?.fingerprint ?? null;
    setTicket((current) => ({
      ...current,
      acknowledged: value,
      acknowledgedPreview: value ? fingerprint : null,
      acknowledgedRevision: value ? previewRef.current.preview?.impact?.revision : null,
      phase: value ? "idle" : resetQuickTicketFeedbackPhase(current.phase),
      message: value || shouldClearQuickTicketFeedbackMessage(current.phase) ? null : current.message,
      details: value || shouldClearQuickTicketFeedbackMessage(current.phase) ? [] : current.details
    }));
  }, []);

  const setRationale = useCallback((value: string) => {
    // Not an order term: the preview and the acknowledgement stay valid while the reason is edited.
    setTicket((current) => ({ ...current, rationale: value }));
  }, []);

  const submitTicket = useCallback(async (event: FormEvent) => {
    event.preventDefault();
    const submitSymbol = activeSymbol;
    if (!submitSymbol || previewRef.current.clientOrderId !== preview.clientOrderId || activeSymbolRef.current !== submitSymbol) {
      return;
    }

    const validation = validateQuickTicket(ticket);
    if (validation) {
      setTicket((current) => ({
        ...current,
        phase: "error" as const,
        message: validation,
        details: [],
        orderId: null,
        validationVisible: true
      }));
      return;
    }

    if (!isAcknowledgedForPreview(ticket, preview)) {
      setTicket((current) => ({
        ...current,
        phase: "error" as const,
        message: "Review and acknowledge the ticket before submitting.",
        details: [],
        orderId: null,
        validationVisible: false
      }));
      return;
    }

    const reviewed = preview.preview;
    const clientOrderId = preview.clientOrderId;
    if (!fundAccountId || !reviewed?.impact?.revision || !clientOrderId || preview.blockedReason
      || !(Date.parse(reviewed.expiresAt) > Date.now())) {
      setTicket((current) => ({
        ...current,
        phase: "error" as const,
        message: preview.blockedReason ?? "Run the order checks again before submitting.",
        details: [],
        orderId: null,
        validationVisible: false,
        acknowledged: false,
        acknowledgedPreview: null
      }));
      return;
    }

    const rationaleProblem = validateQuickTicketRationale(ticket.rationale ?? "");
    if (rationaleProblem) {
      setTicket((current) => ({ ...current, phase: "error" as const, message: rationaleProblem, details: [], orderId: null, validationVisible: false }));
      return;
    }
    const rationale = (ticket.rationale ?? "").trim();
    const request: OrderSubmitRequest = {
      ...buildOrderRequest(submitSymbol, ticket, fundAccountId),
      sessionIntent: "RegularOnly",
      clientOrderId,
      previewRevision: reviewed.impact.revision,
      metadata: { operatorRationale: rationale }
    };
    const receiptFor = (outcome: QuickTicketReceipt["outcome"], result: OrderResult): QuickTicketReceipt => ({
      outcome,
      order: describeQuickTicketOrder(ticket, submitSymbol),
      fundAccountId,
      clientOrderId,
      orderId: result.orderId ?? null,
      escalationId: result.escalationId ?? null,
      previewFingerprint: reviewed.fingerprint,
      estimatedNotional: reviewed.impact?.estimatedNotional ?? null,
      currency: reviewed.impact?.currency ?? null,
      rationale,
      answeredAt: new Date().toISOString()
    });
    const token = start({ busyMode: "drop" });
    if (!token) {
      return;
    }
    const applyCurrentSubmission = (update: (current: QuickTicketState) => QuickTicketState) => {
      if (token.isCurrent() && activeSymbolRef.current === submitSymbol) {
        token.safeSetState(setTicket, update);
      }
    };

    token.safeSetState(setTicket, (current) => ({ ...current, phase: "submitting" as const, message: null, details: [], orderId: null }));
    retain(clientOrderId);
    try {
      const result = await api.submitOrder(request);
      if (typeof result?.success !== "boolean" || result.requiresOrderReconciliation) {
        throw new Error("Submission outcome is unconfirmed. Inspect the journal before retrying.");
      }
      clear(clientOrderId);
      if (!token.isCurrent()) return;
      if (result.success) {
        applyCurrentSubmission((current) => ({
          ...current,
          phase: "submitted" as const,
          message: result.orderId ? `Order ${result.orderId} accepted.` : "Order accepted.",
          // Warning-severity breaches do not block the order, but they describe exposure the
          // operator now holds. The main trading ticket surfaces them; without this the Live
          // Quotes path routes and reports only "accepted".
          details: result.riskWarnings ?? [],
          orderId: result.orderId,
          validationVisible: false,
          acknowledged: false,
          acknowledgedPreview: null,
          receipt: receiptFor("accepted", result),
          rationale: ""
        }));
        // The client order id is spent; the next order on this ticket previews under a new one.
        previewRef.current.renew();
        succeed(token);
      } else if (result.requiresApproval) {
        // Parked, not rejected. Showing this as an error invites a retry, and every retry
        // gets a fresh server-generated client order id — so one intended order becomes
        // several parked orders that can all execute once an approver releases them.
        applyCurrentSubmission((current) => ({
          ...current,
          phase: "parked" as const,
          message: result.escalationId
            ? `Order parked for approval (escalation ${result.escalationId}). Do not resubmit.`
            : "Order parked for approval. Do not resubmit.",
          details: [],
          orderId: result.orderId ?? null,
          validationVisible: false,
          acknowledged: false,
          acknowledgedPreview: null,
          receipt: receiptFor("parked", result),
          rationale: ""
        }));
        previewRef.current.renew();
        succeed(token);
      } else {
        applyCurrentSubmission((current) => ({
          ...current,
          phase: "error" as const,
          message: result.reason ?? result.errorMessage ?? "Order rejected.",
          details: [],
          orderId: null,
          validationVisible: false,
          acknowledged: false,
          acknowledgedPreview: null
        }));
        previewRef.current.renew();
        fail(token, result.reason ?? "Order rejected.", { fallback: "Order rejected." });
      }
    } catch (error) {
      const refusal = readOrderSubmissionRefusal(error);
      if (refusal) clear(clientOrderId);
      if (!token.isCurrent()) return;
      const display = describeApiError(error, "Order submission failed.");
      if (refusal) previewRef.current.renew();
      applyCurrentSubmission((current) => ({
        ...current,
        phase: "error" as const,
        message: display.summary,
        details: display.details,
        orderId: null,
        validationVisible: false,
        acknowledged: false
      }));
      fail(token, error, { fallback: "Order submission failed." });
    } finally {
      finish(token);
    }
  }, [activeSymbol, api, fundAccountId, preview, clear, retain, fail, finish, start, succeed, ticket]);

  return useMemo(
    () => buildQuickTradeTicketViewModel({
      activeSymbol,
      fundAccountId,
      preview,
      recovery,
      ticket,
      seedTicket,
      updateField,
      setReviewAcknowledged,
      setRationale,
      rerunChecks: preview.renew,
      submitTicket,
      resetTicket,
      requestStatus
    }),
    [activeSymbol, fundAccountId, preview, recovery, resetTicket, seedTicket, setRationale, setReviewAcknowledged, requestStatus, submitTicket, ticket, updateField]
  );
}

export function buildQuickTradeTicketViewModel({
  activeSymbol,
  fundAccountId = null,
  preview = null,
  recovery = null,
  ticket,
  seedTicket,
  updateField,
  setReviewAcknowledged,
  setRationale = () => undefined,
  rerunChecks = () => undefined,
  submitTicket,
  resetTicket,
  requestStatus
}: {
  activeSymbol: string | null;
  fundAccountId?: string | null;
  /** The server preview; null (tests of the form alone) means no consequence is available. */
  preview?: QuickTradePreviewState | null;
  recovery?: string | null;
  ticket: QuickTicketState;
  seedTicket: QuickTradeTicketViewModel["seedTicket"];
  updateField: QuickTradeTicketViewModel["updateField"];
  setReviewAcknowledged: QuickTradeTicketViewModel["setReviewAcknowledged"];
  setRationale?: QuickTradeTicketViewModel["setRationale"];
  rerunChecks?: QuickTradeTicketViewModel["rerunChecks"];
  submitTicket: QuickTradeTicketViewModel["submitTicket"];
  resetTicket: QuickTradeTicketViewModel["resetTicket"];
  requestStatus?: RequestLifecycleStatus;
}): QuickTradeTicketViewModel {
  const validation = validateQuickTicket(ticket);
  const submitting = ticket.phase === "submitting";
  const surfaceValidation = shouldSurfaceQuickTicketValidation(ticket, validation);
  const symbolLabel = activeSymbol ?? "selected symbol";
  const submitLabel = buildSubmitLabel(ticket, symbolLabel);
  const statusId = "quick-ticket-status";
  const previewBlockedReason = preview ? preview.blockedReason : null;
  const acknowledged = isAcknowledgedForPreview(ticket, preview);
  // Form-only callers (no preview service) predate the reason; it is required wherever the
  // ticket previews, which is every real submission path.
  const rationaleProblem = preview ? validateQuickTicketRationale(ticket.rationale ?? "") : null;
  const disabledReason = submitting
    ? "Order submission is already running."
    : activeSymbol === null
      ? "Select a symbol before submitting an order."
      : validation ?? previewBlockedReason ?? rationaleProblem
        ?? (acknowledged ? null : "Review and acknowledge the ticket before submitting.");

  return {
    ticket,
    formLabel: `Quick trade ticket for ${symbolLabel}`,
    fields: buildQuickTicketFields(ticket, statusId, submitting),
    submitting,
    priceDisabled: submitting || ticket.type === "Market",
    quantityInvalid: surfaceValidation && validation !== null && validation.toLowerCase().includes("quantity"),
    priceInvalid: surfaceValidation && validation !== null && validation.toLowerCase().includes("limit price"),
    sideToneClass: ticket.side === "Buy"
      ? "bg-positive/10 text-positive border-positive/30"
      : "bg-danger/10 text-danger border-danger/30",
    reviewAcknowledgement: buildQuickTicketReviewAcknowledgement({
      activeSymbol,
      ticket: { ...ticket, acknowledged },
      validation,
      submitting,
      previewBlockedReason
    }),
    consequence: recovery
      ? { ...buildQuickTicketConsequence(null, fundAccountId), state: "blocked", message: recovery }
      : buildQuickTicketConsequence(preview, fundAccountId),
    rationale: {
      id: "quick-ticket-rationale",
      label: "Reason for this order",
      value: ticket.rationale ?? "",
      maxLength: QUICK_TICKET_RATIONALE_MAX_LENGTH,
      disabled: submitting,
      problem: rationaleProblem
    },
    submitCommand: {
      label: submitLabel,
      ariaLabel: activeSymbol
        ? `Submit ${ticket.side.toLowerCase()} order for ${activeSymbol}`
        : "Submit order",
      disabled: disabledReason !== null,
      disabledReason,
      busy: submitting,
      busyLabel: "Submitting…",
      variant: ticket.side === "Buy" ? "default" : "destructive"
    },
    status: buildQuickTicketStatus(ticket, validation, surfaceValidation, activeSymbol),
    seedTicket,
    updateField,
    setReviewAcknowledged,
    setRationale,
    rerunChecks,
    submitTicket,
    resetTicket,
    requestStatus: requestStatus ?? idleOrderSubmissionStatus
  };
}

export function buildQuickTicketFields(
  ticket: QuickTicketForm,
  statusId = "quick-ticket-status",
  submitting = false
): Record<QuickTicketField, QuickTicketFieldViewModel> {
  const submittingReason = submitting
    ? "Order submission is in progress; wait before editing the ticket."
    : null;

  return {
    side: {
      field: "side",
      id: "quick-ticket-side",
      label: "Side",
      ariaLabel: "Order side",
      placeholder: null,
      describedBy: statusId,
      inputMode: null,
      min: null,
      step: null,
      disabled: submitting,
      disabledReason: submittingReason
    },
    type: {
      field: "type",
      id: "quick-ticket-type",
      label: "Type",
      ariaLabel: "Order type",
      placeholder: null,
      describedBy: statusId,
      inputMode: null,
      min: null,
      step: null,
      disabled: submitting,
      disabledReason: submittingReason
    },
    quantity: {
      field: "quantity",
      id: "quick-ticket-quantity",
      label: "Quantity",
      ariaLabel: "Order quantity in shares",
      placeholder: "100",
      describedBy: statusId,
      inputMode: "numeric",
      min: 1,
      step: 1,
      disabled: submitting,
      disabledReason: submittingReason
    },
    limitPrice: {
      field: "limitPrice",
      id: "quick-ticket-price",
      label: ticket.type === "Market" ? "Price (market)" : "Limit price",
      ariaLabel: ticket.type === "Market" ? "Market order price" : "Limit price",
      placeholder: ticket.type === "Market" ? "Best available" : "0.00",
      describedBy: statusId,
      inputMode: "decimal",
      min: 0,
      step: "any",
      disabled: submitting || ticket.type === "Market",
      disabledReason: submittingReason ?? (ticket.type === "Market"
        ? "Market orders route at the best available price."
        : null)
    }
  };
}

export function validateQuickTicketRationale(value: string): string | null {
  const trimmed = value.trim();
  if (!trimmed) return "Write the reason for this order. It is recorded with the order.";
  if (trimmed.length > QUICK_TICKET_RATIONALE_MAX_LENGTH) {
    return `Shorten the reason to ${QUICK_TICKET_RATIONALE_MAX_LENGTH} characters or fewer.`;
  }
  return null;
}

export function validateQuickTicket(state: QuickTicketForm): string | null {
  if (!isPositiveOrderDecimal(state.quantity)) {
    return "Enter a quantity greater than zero.";
  }
  if (!isWholeOrderQuantity(state.quantity)) {
    return "Quantity must be a whole number of shares.";
  }
  if (state.type === "Limit" && !isPositiveOrderDecimal(state.limitPrice)) {
    return "Enter a limit price greater than zero.";
  }
  return null;
}

export function buildOrderRequest(symbol: string, ticket: QuickTicketForm, fundAccountId?: string | null): OrderSubmitRequest {
  return {
    symbol,
    side: ticket.side,
    type: ticket.type,
    quantity: ticket.quantity,
    ...(ticket.type === "Limit" ? { limitPrice: ticket.limitPrice } : {}),
    ...(fundAccountId ? { fundAccountId } : {})
  };
}

/**
 * An acknowledgement counts only for the preview it was given against. Without a preview service
 * (form-only tests) the plain flag applies.
 */
function isAcknowledgedForPreview(ticket: QuickTicketState, preview: QuickTradePreviewState | null | undefined): boolean {
  if (!ticket.acknowledged) return false;
  if (!preview) return true;
  return !!preview.preview?.impact?.revision && !preview.blockedReason
    && ticket.acknowledgedPreview === preview.preview.fingerprint
    && ticket.acknowledgedRevision === preview.preview.impact?.revision;
}

function describeQuickTicketOrder(ticket: QuickTicketForm, symbol: string): string {
  return `${ticket.side} ${ticket.quantity} ${symbol} ${ticket.type.toLowerCase()}${ticket.type === "Limit" ? ` @ ${ticket.limitPrice}` : ""}`;
}

export function buildQuickTicketConsequence(
  preview: QuickTradePreviewState | null | undefined,
  fundAccountId: string | null
): QuickTicketConsequenceViewModel {
  const result = preview?.preview ?? null;
  const base = {
    estimatedNotional: result?.impact?.estimatedNotional ?? null,
    currency: result?.impact?.currency ?? null,
    impact: result?.impact,
    requiresApproval: result?.requiresApproval ?? false,
    checks: result?.checks ?? [],
    expiresAt: result?.expiresAt ?? null,
    fundAccountId,
    canRerun: false
  };
  if (!preview) {
    return { ...base, state: "unavailable", message: "The order preview service is not available." };
  }
  if (preview.loading) {
    return { ...base, state: "loading", message: "Checking the order with Meridian execution controls." };
  }
  if (preview.error) {
    return { ...base, state: "failed", message: preview.blockedReason ?? preview.error, canRerun: true };
  }
  if (!result) {
    // The ticket's own disabled reason says what is missing; repeating it here doubles the noise.
    return { ...base, state: "unavailable", message: "Complete the ticket to see what it would do." };
  }
  if (preview.expired) {
    return { ...base, state: "expired", message: "The order preview expired. Run checks again before submitting.", canRerun: true };
  }
  if (!result.canSubmit) {
    return { ...base, state: "blocked", message: "Execution controls would refuse this order." };
  }
  return {
    ...base,
    state: "ready",
    message: result.requiresApproval
      ? "This order would park for a risk approval by a different operator."
      : "Preview checks passed. Submission will recheck the order."
  };
}

function buildQuickTicketReviewAcknowledgement({
  activeSymbol,
  ticket,
  validation,
  submitting,
  previewBlockedReason
}: {
  activeSymbol: string | null;
  ticket: QuickTicketState;
  validation: string | null;
  submitting: boolean;
  previewBlockedReason: string | null;
}): QuickTicketReviewAcknowledgementViewModel {
  const disabledReason = submitting
    ? "Order submission is in progress."
    : activeSymbol === null
      ? "Select a symbol before acknowledging the ticket."
      : validation ?? previewBlockedReason;
  const symbolLabel = activeSymbol ?? "selected symbol";
  const orderDescription = validation
    ? "Complete the required ticket fields before acknowledging the order."
    : `${ticket.side} ${ticket.quantity} ${symbolLabel} as a ${ticket.type.toLowerCase()} order${ticket.type === "Limit" ? ` at ${ticket.limitPrice}` : " at market"}.`;

  return {
    id: "quick-ticket-review-acknowledgement",
    label: "I reviewed this order ticket",
    description: orderDescription,
    checked: ticket.acknowledged,
    disabled: disabledReason !== null,
    disabledReason
  };
}

export function formatTicketPrice(value: number): string {
  if (!Number.isFinite(value) || value <= 0) return "";
  const parsed = parseExactDecimal(value);
  if (!parsed) return "";
  const [whole, fraction = ""] = exactDecimalText(parsed).split(".");
  return whole + "." + fraction.padEnd(2, "0");
}

function buildSubmitLabel(ticket: QuickTicketState, symbol: string): string {
  if (ticket.phase === "submitting") {
    return "Submitting…";
  }

  return `${ticket.side} ${symbol}${ticket.type === "Limit" && ticket.limitPrice ? ` @ ${ticket.limitPrice}` : ""}`;
}

function buildQuickTicketStatus(
  ticket: QuickTicketState,
  validation: string | null,
  surfaceValidation: boolean,
  activeSymbol: string | null
): QuickTicketStatusViewModel {
  if (ticket.phase === "submitted" && ticket.message) {
    return {
      id: "quick-ticket-status",
      role: "status",
      tone: "success",
      message: ticket.message,
      details: ticket.details,
      showSuccessIcon: true,
      showErrorIcon: false,
      actions: [buildQuickTicketReadinessAction("accepted", activeSymbol, ticket.orderId)]
    };
  }

  // Parked has to render its own message. It is neither success nor failure, and falling
  // through to the generic ticket guidance hides the one instruction that matters — the
  // order is live in the approval queue and must not be resubmitted, because each new
  // submission mints a fresh client order id and can leave several approvals releasable.
  // role="alert" because an operator who misses this creates duplicate live orders.
  if (ticket.phase === "parked" && ticket.message) {
    return {
      id: "quick-ticket-status",
      role: "alert",
      tone: "default",
      message: ticket.message,
      details: ticket.details,
      showSuccessIcon: false,
      showErrorIcon: false,
      actions: []
    };
  }

  if (ticket.phase === "error" && ticket.message) {
    return {
      id: "quick-ticket-status",
      role: "alert",
      tone: "danger",
      message: ticket.message,
      details: ticket.details,
      showSuccessIcon: false,
      showErrorIcon: true,
      actions: isQuickTicketSubmissionFailure(ticket, surfaceValidation)
        ? [buildQuickTicketReadinessAction("rejected", activeSymbol, ticket.orderId)]
        : []
    };
  }

  if (surfaceValidation && validation) {
    return {
      id: "quick-ticket-status",
      role: "alert",
      tone: "danger",
      message: validation,
      details: [],
      showSuccessIcon: false,
      showErrorIcon: true,
      actions: []
    };
  }

  if (ticket.phase === "seeded" && ticket.message) {
    return {
      id: "quick-ticket-status",
      role: "status",
      tone: "success",
      message: ticket.message,
      details: [],
      showSuccessIcon: true,
      showErrorIcon: false,
      actions: []
    };
  }

  return {
    id: "quick-ticket-status",
    role: "status",
    tone: "default",
    message: buildQuickTicketGuidance(ticket, validation),
    details: [],
    showSuccessIcon: false,
    showErrorIcon: false,
    actions: []
  };
}

function buildQuickTicketReadinessAction(
  outcome: "accepted" | "rejected",
  activeSymbol: string | null,
  orderId: string | null
): QuickTicketStatusActionViewModel {
  const symbolLabel = activeSymbol ?? "selected symbol";
  const route = workflowTargetPath("TradingReadiness", "trading");
  const orderLabel = orderId ? `order ${orderId}` : `${symbolLabel} order`;

  return {
    id: "trading-readiness",
    label: "Review readiness",
    href: route,
    ariaLabel: outcome === "accepted"
      ? `Open Trading readiness after ${orderLabel} was accepted`
      : `Open Trading readiness after ${symbolLabel} order submission failed`
  };
}

function isQuickTicketSubmissionFailure(
  ticket: QuickTicketState,
  surfaceValidation: boolean
): boolean {
  return ticket.phase === "error"
    && ticket.message !== null
    && !surfaceValidation
    && ticket.message !== "Review and acknowledge the ticket before submitting.";
}

function shouldSurfaceQuickTicketValidation(ticket: QuickTicketState, validation: string | null): boolean {
  if (!validation) {
    return false;
  }

  return ticket.validationVisible === true || (ticket.phase === "error" && ticket.message === validation);
}

function resetQuickTicketFeedbackPhase(phase: QuickTicketPhase): QuickTicketPhase {
  return phase === "seeded" || phase === "submitted" || phase === "parked" || phase === "error" ? "idle" : phase;
}

function shouldClearQuickTicketFeedbackMessage(phase: QuickTicketPhase): boolean {
  return phase === "seeded" || phase === "submitted" || phase === "parked" || phase === "error";
}

function buildQuickTicketSeededMessage(symbol: string, side: "Buy" | "Sell", priceLabel: string): string {
  const action = side.toLowerCase();
  const renderedPrice = priceLabel || "the selected price";
  return `Seeded ${action} ${symbol} limit ticket at ${renderedPrice}. Enter quantity, then acknowledge before submitting.`;
}

function buildQuickTicketGuidance(ticket: QuickTicketState, validation: string | null): string {
  if (ticket.phase === "submitting") {
    return "Submitting order to Meridian execution controls.";
  }

  if (!validation) {
    return ticket.acknowledged
      ? "Orders route through Meridian's pre-trade risk and execution controls."
      : "Review side, quantity, and price, then acknowledge before submitting.";
  }

  const lower = validation.toLowerCase();
  if (lower.includes("quantity")) {
    return "Enter a quantity to enable order submission.";
  }

  if (lower.includes("limit price")) {
    return "Enter a limit price to enable order submission.";
  }

  return "Complete the required ticket fields to enable order submission.";
}
