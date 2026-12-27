import { formatEnumLabel } from "@/lib/display-labels";
import { pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import type { KillSwitchSweepFailure, TradingActionResult } from "@/types";

export interface CancellationRecovery {
  outcome: string;
  broker: string;
  population: string | null;
  remaining: string;
  survivors: KillSwitchSweepFailure[];
  nextStep: string | null;
  incidentId: string | null;
  evidenceWarning: string | null;
}

const text = (value: unknown): value is string => typeof value === "string" && value.trim().length > 0;
const count = (value: unknown): value is number => typeof value === "number" && Number.isSafeInteger(value) && value >= 0;

/** A successful HTTP response, a local sweep and broker verification are independent facts. */
export function cancelAllResultPanel(result: TradingActionResult) {
  const actionId = text(result.actionId) ? result.actionId : VALUE_STATE_LABELS.unavailable;
  const message = text(result.message) ? result.message : "No cancellation detail was returned.";
  const survivors = Array.isArray(result.stillWorking) ? result.stillWorking.map(order => ({
    orderId: text(order?.orderId) ? order.orderId : "Order identity unavailable",
    symbol: text(order?.symbol) ? order.symbol : null,
    reason: text(order?.reason) ? order.reason : "Reason unavailable"
  })) : [];
  const remaining = Array.isArray(result.stillWorking)
    ? pluralizeCount(survivors.length, "order reported still working", { plural: "orders reported still working" })
    : "Remaining order count unavailable";
  const { requested, cancelled } = result;
  const totalsKnown = count(requested) && count(cancelled) && cancelled <= requested;
  const population = totalsKnown ? `Cancelled ${cancelled} of ${pluralizeCount(requested, "requested order")}.` : null;
  const conflictingProof = result.brokerVerified === true && result.localBookOnly === true;
  const inconsistent = result.brokerViewUnavailable === true || text(result.brokerViewError) || conflictingProof;
  const paperOnly = result.localBookOnly === true && !inconsistent;
  const verified = result.brokerVerified === true && !inconsistent;
  const broker = paperOnly ? "Paper execution uses only the local book."
    : verified ? "Broker book verified."
    : text(result.brokerViewError) ? `Broker verification required. ${result.brokerViewError}` : "Broker verification required.";
  const evidenceWarning = result.evidenceRetained === false || text(result.evidenceError)
    ? `Cancellation evidence was not fully retained. ${text(result.evidenceError) ? result.evidenceError : "Keep the action ID for investigation."}`
    : null;
  let status = "Cancellation outcome unknown";
  let nextStep: string | null = "Inspect order status and verify the broker book before retrying.";
  let tone: "warning" | "success" = "warning";
  if (survivors.length > 0 || result.status === "Partial") {
    status = "Recovery required";
    nextStep = "Review each remaining order and its reason. Verify current status and cancel working orders individually where authorized.";
  } else if (result.status === "Accepted") {
    status = "Cancellation pending";
    nextStep = "Monitor outstanding orders and wait for a cancellation receipt before retrying.";
  } else if (result.status === "Failed" || result.status === "Rejected") {
    status = result.status === "Rejected" ? "Cancellation rejected" : "Cancellation failed";
  } else if (result.status === "Completed" && Array.isArray(result.stillWorking)) {
    if (conflictingProof || ((requested != null || cancelled != null) && (!totalsKnown || requested !== cancelled))) {
      status = "Recovery required";
      nextStep = "The completion evidence is inconsistent. Reconcile each order and any fills before relying on the result.";
    } else if (!paperOnly && !verified) {
      status = "Local cancellation complete · Broker verification required";
      nextStep = "Check the broker for working orders and reconcile any differences before relying on this result.";
    } else if (text(result.actionId)) {
      status = "Cancellation complete";
      if (!evidenceWarning) tone = "success";
      nextStep = null;
    }
  }

  const cancellation: CancellationRecovery = {
    outcome: text(result.status) ? formatEnumLabel(result.status) : VALUE_STATE_LABELS.unavailable,
    broker, population, remaining, survivors, nextStep, evidenceWarning,
    incidentId: text(result.incidentId) ? result.incidentId : null
  };
  const ariaLabel = [status, message, broker, remaining, nextStep, evidenceWarning, `Action ID ${actionId}`].filter(Boolean).join(". ");
  return { status, message, actionId, tone, ariaLabel, cancellation };
}
