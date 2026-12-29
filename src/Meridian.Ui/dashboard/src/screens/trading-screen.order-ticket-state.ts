import type { OrderSubmitRequest } from "@/types";
import { accountForRead } from "@/lib/fund-account-scope";
import { isPositiveOrderDecimal } from "@/lib/order-request";
import { normalizeOrderSymbol, ticketTypes, usesLimitPrice, usesStopPrice, type TicketType } from "./trading-screen.order-rules";
export { normalizeOrderSymbol } from "./trading-screen.order-rules";
import {
  buildOrderRequirementText,
  buildOrderTicketAcknowledgementState,
  buildOrderTicketControls,
  buildOrderTicketStatusAnnouncement,
  buildOrderTicketSubmitDisabledReason,
  getOrderTicketInvalidField
} from "./trading-screen.order-ticket-text";

export type OrderTicketField = "symbol" | "side" | "type" | "quantity" | "limitPrice" | "stopPrice";
export type OrderTicketPhase = "idle" | "submitting" | "submitted" | "interrupted" | "parked" | "reconciliation" | "error";

export interface OrderTicketFieldControl {
  field: OrderTicketField;
  id: string;
  label: string;
  value: string;
  describedBy: string;
  ariaLabel: string;
  invalid: boolean;
  required: boolean;
}

export interface OrderTicketSelectControl extends OrderTicketFieldControl {
  options: Array<{ value: string; label: string }>;
}

export interface OrderTicketControls {
  symbol: OrderTicketFieldControl;
  side: OrderTicketSelectControl;
  type: OrderTicketSelectControl;
  quantity: OrderTicketFieldControl;
  limitPrice: OrderTicketFieldControl | null;
  stopPrice: OrderTicketFieldControl | null;
}

export interface OrderTicketAcknowledgementState {
  id: string;
  label: string;
  description: string;
  checked: boolean;
  disabled: boolean;
  disabledReason: string | null;
}

export interface OrderTicketState {
  form: OrderSubmitRequest;
  open: boolean;
  phase: OrderTicketPhase;
  orderId: string | null;
  /** Governed-approval queue entry holding a parked order, when phase is "parked". */
  escalationId: string | null;
  /** Non-blocking risk warnings the rails raised for the last submitted order. */
  riskWarnings: string[];
  /** Operator-facing text for a parked order; null in every other phase. */
  parkedText: string | null;
  errorText: string | null;
  validationError: string | null;
  invalidField: OrderTicketField | null;
  canSubmit: boolean;
  canClose: boolean;
  requiresLimitPrice: boolean;
  requiresStopPrice: boolean;
  priceLabel: string;
  formId: string;
  requirementId: string;
  controls: OrderTicketControls;
  openButtonLabel: string;
  submitButtonLabel: string;
  submitAriaLabel: string;
  submitDisabledReason: string | null;
  submitBusy: boolean;
  submitBusyLabel: string | null;
  closeButtonLabel: string;
  closeAriaLabel: string;
  closeDisabledReason: string | null;
  acknowledgement: OrderTicketAcknowledgementState;
  requirementText: string;
  successText: string | null;
  statusAnnouncement: string;
}

export interface BuildOrderTicketStateOptions {
  form: OrderSubmitRequest;
  open: boolean;
  phase: OrderTicketPhase;
  orderId: string | null;
  errorText: string | null;
  escalationId?: string | null;
  riskWarnings?: string[];
  acknowledged?: boolean;
  availableTypes?: TicketType[];
}

export const emptyOrderTicketForm: OrderSubmitRequest = {
  symbol: "",
  side: "Buy",
  type: "Market",
  quantity: 0,
  limitPrice: null
};

export function buildOrderTicketState({
  form,
  open,
  phase,
  orderId,
  errorText,
  escalationId = null,
  riskWarnings = [],
  availableTypes = ticketTypes,
  acknowledged = false
}: BuildOrderTicketStateOptions): OrderTicketState {
  const validationError = validateOrderTicketForm(form);
  const requiresLimitPrice = usesLimitPrice(form.type);
  const successText = phase === "submitted"
    ? `Order submitted${orderId ? ` - ${orderId}` : ""}.`
    : null;
  const parkedText = phase === "parked"
    ? `Order parked for risk approval${escalationId ? ` - escalation ${escalationId}` : ""}. `
      + "It routes only once the risk desk approves it."
    : null;
  const invalidField = getOrderTicketInvalidField(form);
  const requirementId = "order-ticket-requirements";
  const acknowledgement = buildOrderTicketAcknowledgementState(acknowledged, phase, validationError);
  const submitDisabledReason = buildOrderTicketSubmitDisabledReason(phase, validationError, acknowledgement);
  const closeDisabledReason = phase === "submitting" ? "Order submission is in progress." : null;

  return {
    form,
    open,
    phase,
    orderId,
    escalationId,
    riskWarnings,
    parkedText,
    errorText,
    validationError,
    invalidField,
    canSubmit: submitDisabledReason === null,
    canClose: phase !== "submitting",
    requiresLimitPrice,
    requiresStopPrice: usesStopPrice(form.type),
    priceLabel: requiresLimitPrice ? "Limit price" : usesStopPrice(form.type) ? "Stop price" : "Market price",
    formId: "trading-order-ticket",
    requirementId,
    controls: buildOrderTicketControls(form, invalidField, requirementId, availableTypes),
    openButtonLabel: open ? "Close order ticket" : phase === "reconciliation" ? "Review pending order" : "New order",
    submitButtonLabel: phase === "submitting" ? "Submitting…" : phase === "reconciliation" ? "Check order outcome" : "Submit order",
    submitAriaLabel: phase === "submitting" ? "Submitting order request" : phase === "reconciliation" ? "Check order outcome" : "Submit order request",
    submitDisabledReason,
    submitBusy: phase === "submitting",
    submitBusyLabel: phase === "submitting" ? "Submitting…" : null,
    closeButtonLabel: "Close",
    closeAriaLabel: closeDisabledReason ? `Close order ticket. ${closeDisabledReason}` : "Close order ticket without submitting",
    closeDisabledReason,
    acknowledgement,
    requirementText: buildOrderRequirementText(form, phase, validationError),
    successText,
    statusAnnouncement: buildOrderTicketStatusAnnouncement({ phase, errorText, orderId, escalationId, riskWarnings })
  };
}


export function updateOrderTicketForm(
  current: OrderSubmitRequest,
  field: OrderTicketField,
  value: string
): OrderSubmitRequest {
  if (field === "symbol") {
    const sameInstrument = normalizeOrderSymbol(value) === normalizeOrderSymbol(current.symbol);
    return { ...current, symbol: value, ...(sameInstrument ? {} : { securityId: undefined }) };
  }

  if (field === "side") {
    return value === "Buy" || value === "Sell" ? { ...current, side: value } : current;
  }

  if (field === "type") {
    const type = ticketTypes.find(option => option === value);
    if (!type) return current;
    return {
      ...current, type,
      limitPrice: usesLimitPrice(type) && usesLimitPrice(current.type) ? current.limitPrice : null,
      stopPrice: usesStopPrice(type) && usesStopPrice(current.type) ? current.stopPrice : null
    };
  }

  const text = value.trim();
  const exact = isPositiveOrderDecimal(text) ? text : null;
  if (field === "quantity") return { ...current, quantity: exact ?? 0 };
  if (field === "stopPrice") return { ...current, stopPrice: usesStopPrice(current.type) ? exact : null };
  return { ...current, limitPrice: usesLimitPrice(current.type) ? exact : null };
}

export function buildOrderSubmitRequest(form: OrderSubmitRequest, fundAccountId?: string | null): OrderSubmitRequest {
  const problem = validateOrderTicketForm(form);
  if (problem) throw new Error(problem);
  const account = fundAccountId ?? form.fundAccountId;
  const normalized = accountForRead(account);
  if ((account != null && !normalized) || (form.fundAccountId != null && normalized !== accountForRead(form.fundAccountId))) {
    throw new Error("Select the account for this order.");
  }
  return {
    symbol: normalizeOrderSymbol(form.symbol),
    side: form.side, type: form.type, quantity: form.quantity,
    ...(form.securityId ? { securityId: form.securityId } : {}),
    ...(usesLimitPrice(form.type) ? { limitPrice: form.limitPrice } : {}),
    ...(usesStopPrice(form.type) ? { stopPrice: form.stopPrice } : {}),
    ...(normalized ? { fundAccountId: normalized } : {})
  };
}

export function validateOrderTicketForm(form: OrderSubmitRequest): string | null {
  switch (getOrderTicketInvalidField(form)) {
    case "symbol": return "Enter a symbol before submitting an order.";
    case "side": return "Choose Buy or Sell.";
    case "type": return "Choose a supported order type.";
    case "quantity": return "Enter an order quantity greater than zero.";
    case "stopPrice": return "Enter a stop price greater than zero.";
    case "limitPrice": return "Enter a limit price greater than zero.";
    default: return null;
  }
}
