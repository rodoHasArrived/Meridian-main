import type { TradingActionResult, VerifiedOperationOutcome } from "@/types";

type LifecycleAction = "pause" | "stop";

function firstMessage(receipt: VerifiedOperationOutcome, severity?: "Warning"): string | null {
  const issues = Array.isArray(receipt.issues) ? receipt.issues : [];
  const issue = issues.find((entry) => (!severity || entry.severity === severity) && typeof entry.message === "string" && entry.message.trim());
  return issue ? issue.message.trim() : null;
}

/** True when the receipt says the command completed, with or without warnings. */
export function isSuccessfulReceipt(receipt: VerifiedOperationOutcome): boolean {
  return typeof receipt.isSuccessful === "boolean"
    ? receipt.isSuccessful
    : receipt.state === "Succeeded" || receipt.state === "CompletedWithWarnings";
}

/** Turns a pause or stop receipt into the result the confirmation dialog shows. */
export function strategyLifecycleActionResult(action: LifecycleAction, receipt: VerifiedOperationOutcome): TradingActionResult {
  const successful = isSuccessfulReceipt(receipt);
  const done = action === "pause" ? "Strategy paused." : "Strategy stopped.";
  const warning = successful && receipt.state === "CompletedWithWarnings" ? firstMessage(receipt, "Warning") ?? firstMessage(receipt) : null;
  const message = successful
    ? warning ? `${done} ${warning}` : done
    : firstMessage(receipt) ?? (action === "pause" ? "The strategy was not paused. The service gave no reason." : "The strategy was not stopped. The service gave no reason.");

  return {
    actionId: receipt.operationId?.trim() || `act-${Date.now()}`,
    status: successful ? "Completed" : "Rejected",
    message,
    occurredAt: receipt.completedAtUtc || new Date().toISOString()
  };
}
