import { useId, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { describeApiError } from "@/lib/api-errors";
import { recordActionReason } from "@/lib/api/execution-operator-notes.api";
import type { TradingActionResult } from "@/types";

const MAX_LENGTH = 1000;

/** What the reason is about. Only a finished action reads as done; a parked one has not run and an unknown one is not claimed either way. */
function standing(status: TradingActionResult["status"]): string {
  if (status === "PendingApproval") return "The request is waiting for approval and nothing has been sent.";
  return status === "Accepted" || status === "Completed" ? "The action is already done." : "This does not change the action or its result.";
}

/** True for a result a reason can be given for: a refused or failed action did nothing to explain. */
export const takesReason = (status: TradingActionResult["status"]) => status !== "Failed" && status !== "Rejected";

/**
 * Asks why, once the action has a result. It is optional and never in the way: the kill switch or close
 * was already sent, and closing the dialog without a reason is fine.
 */
export function ActionReasonForm({ actionId, status }: { actionId: string; status: TradingActionResult["status"] }) {
  const id = useId();
  const [reason, setReason] = useState("");
  const [state, setState] = useState<"idle" | "saving" | "saved">("idle");
  const [error, setError] = useState<string | null>(null);

  async function save() {
    setState("saving");
    setError(null);
    try {
      await recordActionReason(actionId, reason.trim());
      setState("saved");
    } catch (failure) {
      setState("idle");
      setError(describeApiError(failure, "The reason was not saved.").summary);
    }
  }

  if (state === "saved") return <p role="status" className="text-sm">Reason added to the audit trail.</p>;
  return <form className="space-y-2" onSubmit={(event) => { event.preventDefault(); void save(); }}>
    <label htmlFor={id} className="block text-sm font-medium">Why did you do this? (optional)</label>
    <Input id={id} maxLength={MAX_LENGTH} value={reason} disabled={state === "saving"} onChange={(event) => setReason(event.target.value)} />
    <p className="text-xs text-muted-foreground">{standing(status)} Your reason is added to its audit entry under your name.</p>
    {error ? <p role="alert" className="text-sm text-danger">{error} The action itself is not affected.</p> : null}
    <Button type="submit" size="sm" variant="outline" disabled={!reason.trim() || state === "saving"}
      disabledReason={reason.trim() ? null : "Enter a reason first."} busy={state === "saving"} busyLabel="Saving…">Save reason</Button>
  </form>;
}
