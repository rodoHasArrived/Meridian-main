import type { OrderSubmitRequest } from "@/types";

import type {
  OrderTicketAcknowledgementState,
  OrderTicketControls,
  OrderTicketField,
  OrderTicketPhase
} from "./trading-screen.order-ticket-state";

import { isPositiveOrderDecimal } from "@/lib/order-request";
import { normalizeOrderSymbol, ticketTypes, typeLabels, usesLimitPrice, usesStopPrice, type TicketType } from "./trading-screen.order-rules";

export function buildOrderTicketControls(
  form: OrderSubmitRequest,
  invalidField: OrderTicketField | null,
  requirementId: string,
  availableTypes: TicketType[] = ticketTypes
): OrderTicketControls {
  return {
    symbol: {
      field: "symbol",
      id: "order-ticket-symbol",
      label: "Symbol",
      value: form.symbol,
      describedBy: requirementId,
      ariaLabel: "Order symbol",
      invalid: invalidField === "symbol",
      required: true
    },
    side: {
      field: "side",
      id: "order-ticket-side",
      label: "Side",
      value: form.side,
      describedBy: requirementId,
      ariaLabel: "Order side",
      invalid: invalidField === "side",
      required: true,
      options: [
        { value: "Buy", label: "Buy" },
        { value: "Sell", label: "Sell" }
      ]
    },
    type: {
      field: "type",
      id: "order-ticket-type",
      label: "Type",
      value: form.type,
      describedBy: requirementId,
      ariaLabel: "Order type",
      invalid: invalidField === "type" || !availableTypes.includes(form.type),
      required: true,
      options: availableTypes.map(value => ({ value, label: typeLabels[value] }))
    },
    quantity: {
      field: "quantity",
      id: "order-ticket-quantity",
      label: "Quantity",
      value: form.quantity ? String(form.quantity) : "",
      describedBy: requirementId,
      ariaLabel: "Order quantity",
      invalid: invalidField === "quantity",
      required: true
    },
    stopPrice: usesStopPrice(form.type)
      ? {
          field: "stopPrice",
          id: "order-ticket-stop-price",
          label: "Stop price",
          value: form.stopPrice ? String(form.stopPrice) : "",
          describedBy: requirementId,
          ariaLabel: "Stop order price",
          invalid: invalidField === "stopPrice",
          required: true
        }
      : null,
    limitPrice: usesLimitPrice(form.type)
      ? {
          field: "limitPrice",
          id: "order-ticket-limit-price",
          label: "Limit price",
          value: form.limitPrice ? String(form.limitPrice) : "",
          describedBy: requirementId,
          ariaLabel: "Limit order price",
          invalid: invalidField === "limitPrice",
          required: true
        }
      : null
  };
}

export function getOrderTicketInvalidField(form: OrderSubmitRequest): OrderTicketField | null {
  if (!normalizeOrderSymbol(form.symbol)) {
    return "symbol";
  }

  if (form.side !== "Buy" && form.side !== "Sell") return "side";
  if (!ticketTypes.includes(form.type)) return "type";
  if (!isPositiveOrderDecimal(form.quantity)) {
    return "quantity";
  }

  if (usesStopPrice(form.type) && !isPositiveOrderDecimal(form.stopPrice)) return "stopPrice";
  if (usesLimitPrice(form.type) && !isPositiveOrderDecimal(form.limitPrice)) {
    return "limitPrice";
  }

  return null;
}

/**
 * Operator-facing text for the order ticket. Kept beside the view model rather than in it
 * so the phase wording — including the parked outcome, which is not a failure — stays in
 * one readable place.
 */
export function buildOrderRequirementText(
  form: OrderSubmitRequest,
  phase: OrderTicketPhase,
  validationError: string | null
): string {
  if (phase === "submitting") {
    return "Submitting order request to the execution layer.";
  }

  if (validationError) {
    return validationError;
  }

  const symbol = normalizeOrderSymbol(form.symbol);
  const trigger = usesStopPrice(form.type) ? ` at a trigger of ${form.stopPrice}` : "";
  const limit = usesLimitPrice(form.type)
    ? form.type === "Limit" ? ` at ${form.limitPrice}` : ` with a limit of ${form.limitPrice}`
    : "";
  return `${form.side} ${form.quantity} ${symbol} ${typeLabels[form.type].toLowerCase()}${trigger}${limit}.`;
}

export function buildOrderTicketAcknowledgementState(
  acknowledged: boolean,
  phase: OrderTicketPhase,
  validationError: string | null
): OrderTicketAcknowledgementState {
  const disabledReason = phase === "submitting"
    ? "Order submission is already running."
    : validationError
      ? "Complete valid order fields before acknowledging the preview."
      : null;

  return {
    id: "order-ticket-review-acknowledgement",
    label: "I reviewed the order preview and risk warnings",
    description: "Submit stays locked until the preview, position impact, and risk warnings have been reviewed.",
    checked: acknowledged,
    disabled: disabledReason !== null,
    disabledReason
  };
}

export function buildOrderTicketSubmitDisabledReason(
  phase: OrderTicketPhase,
  validationError: string | null,
  acknowledgement: OrderTicketAcknowledgementState
): string | null {
  if (phase === "submitting") {
    return "Order submission is already running.";
  }

  if (validationError) {
    return validationError;
  }

  if (!acknowledgement.checked) {
    return "Review the order preview and acknowledge before submitting.";
  }

  return null;
}

export function buildOrderTicketStatusAnnouncement({
  phase,
  errorText,
  orderId,
  escalationId,
  riskWarnings = []
}: {
  phase: OrderTicketPhase;
  errorText: string | null;
  orderId: string | null;
  escalationId?: string | null;
  riskWarnings?: string[];
}): string {
  if (phase === "submitting") {
    return "Submitting order request.";
  }

  if (phase === "parked") {
    return `Order parked for risk approval${escalationId ? `, escalation ${escalationId}` : ""}.`;
  }

  if (phase === "reconciliation") {
    return errorText ?? "This order requires reconciliation.";
  }

  if (errorText) {
    return `Order submission failed: ${errorText}`;
  }

  if (phase === "interrupted") {
    return `Paper order${orderId ? ` ${orderId}` : ""} was interrupted when the simulator restarted. No order was resubmitted. Review fills in the trade journal.`;
  }

  if (phase === "submitted") {
    // The order routed, but a warning the rails raised describes exposure the operator now
    // holds — it belongs in the announcement, not only in the visible banner.
    const warningText = riskWarnings.length > 0
      ? ` ${riskWarnings.length} risk warning${riskWarnings.length === 1 ? "" : "s"}: ${riskWarnings.join(" ")}`
      : "";
    return `Order submitted${orderId ? ` with id ${orderId}` : ""}.${warningText}`;
  }

  return "";
}
