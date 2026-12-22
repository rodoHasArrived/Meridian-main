/**
 * How every loan servicing command is sent: one request at a time, with an id kept until the outcome is
 * known, and wording that separates a refusal from an outcome that was lost.
 */
import { useState, type FormEvent, type ReactNode } from "react";
import { Button } from "@/components/ui/button";
import { useCommandIdentity } from "@/hooks/use-command-identity";
import { isApiError } from "@/lib/api-errors";

export const labelClass = "grid gap-1 text-xs font-medium text-muted-foreground";
export const field = (event: FormEvent<HTMLFormElement>, name: string) => String(new FormData(event.currentTarget).get(name) ?? "").trim();

const isRefusal = (reason: unknown) => isApiError(reason) && reason.status < 500;

/** The payment was not sent: its allocation could not be confirmed, or it changed. */
export class PaymentNotSent extends Error {}

export const failureText = (reason: unknown) => (reason instanceof Error ? reason.message : "Request failed.");

/** Wording depends on whether the command may already be recorded, not only on the last response. */
function commandFailure(reason: unknown, uncertain: boolean): string {
  return uncertain
    ? `${failureText(reason)} The outcome is unknown. Submit the same values again to finish it: a request that was already recorded is not applied twice.`
    : `${failureText(reason)} Nothing was recorded.`;
}

export function useServicingCommand(onRecorded: (message: string) => void) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const { identify, isUncertain, settle, fail } = useCommandIdentity();

  /** `work` sends the command and returns the sentence that describes what was recorded. */
  async function run(work: () => Promise<string>) {
    setBusy(true);
    setError(null);
    try {
      const message = await work();
      settle();
      onRecorded(message);
    } catch (reason) {
      setError(reason instanceof PaymentNotSent ? reason.message : commandFailure(reason, fail(isRefusal(reason))));
    } finally {
      setBusy(false);
    }
  }

  return { busy, error, setError, run, identify, isUncertain };
}

export function ActionForm({ label, submit, note, busy, onSubmit, children }: { label: string; submit: string; note: string; busy: boolean; onSubmit: (event: FormEvent<HTMLFormElement>) => void; children: ReactNode }) {
  return (
    <form aria-label={label} className="grid gap-2 rounded-md border border-border/60 bg-secondary/25 p-3" onSubmit={onSubmit}>
      <p className="text-xs text-muted-foreground">{note}</p>
      <fieldset disabled={busy} className="grid items-end gap-2 sm:grid-cols-5">
        {children}
        <Button type="submit" size="sm" busy={busy} busyLabel="Recording…">{submit}</Button>
      </fieldset>
    </form>
  );
}
