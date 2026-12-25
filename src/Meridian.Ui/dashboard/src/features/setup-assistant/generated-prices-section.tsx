import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { StatusBadge } from "@/design-system/status";
import type { SetupGeneratedPricesDto, SetupGeneratedPricesResultDto, UpdateSetupGeneratedPricesRequestDto } from "@/types";

export const SETUP_ASSISTANT_GENERATED_PRICES_ROUTE = "/api/workstation/setup-assistant/generated-prices";

export interface GeneratedPricesApi {
  load: (signal?: AbortSignal) => Promise<SetupGeneratedPricesDto>;
  update: (request: UpdateSetupGeneratedPricesRequestDto) => Promise<SetupGeneratedPricesResultDto>;
}

/**
 * Turn the built-in generated price source on or off. The badge describes what the running host
 * offers, not what was saved, and changing the switch neither loads nor deletes prices.
 */
export function GeneratedPricesSection({ api, onChanged }: { api: GeneratedPricesApi; onChanged: () => void }) {
  const [state, setState] = useState<SetupGeneratedPricesDto | null>(null);
  const [acknowledged, setAcknowledged] = useState(false);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    api.load(controller.signal)
      .then((next) => { if (!controller.signal.aborted) setState(next); })
      .catch(() => { if (!controller.signal.aborted) setError("The host could not report whether generated prices are on."); });
    return () => controller.abort();
  }, [api, attempt]);

  async function change(enabled: boolean, expectedCurrent: boolean) {
    setBusy(true);
    setMessage(null);
    setError(null);
    try {
      const result = await api.update({ enabled, expectedCurrent, acknowledgeConsequences: acknowledged });
      setState(result.state);
      setMessage(result.message);
      onChanged();
    } catch (reason: unknown) {
      // The save may or may not have happened. Read the state again rather than guess.
      setError(describeFailure(reason));
      setState(null);
      setAttempt((value) => value + 1);
    } finally {
      setAcknowledged(false);
      setBusy(false);
    }
  }

  const saved = state && !state.setOutsideFile ? state.savedEnabled : null;
  return (
    <section aria-label="Generated prices" className="space-y-2 text-sm">
      {error ? <p role="alert" className="text-destructive">{error}</p> : null}
      {!state && error ? <Button size="sm" variant="outline" onClick={() => { setError(null); setAttempt((value) => value + 1); }}>Retry</Button> : null}
      {!state && !error ? <p className="text-muted-foreground" aria-live="polite">Reading the current setting…</p> : null}
      {state ? (
        <>
          <div className="flex flex-wrap items-center gap-2">
            <StatusBadge {...presentRunning(state)} />
            {message === state.summary ? null : <span>{state.summary}</span>}
          </div>
          {message ? <p role="status" className="text-foreground">{message}</p> : null}
          {saved === false ? (
            <div className="flex flex-col items-start gap-3">
              <ul className="list-disc space-y-1 pl-5 text-muted-foreground" aria-label="What turning on generated prices does">
                {state.enableConsequences.map((item) => <li key={item}>{item}</li>)}
              </ul>
              <Checkbox checked={acknowledged} disabled={busy} onCheckedChange={setAcknowledged} label="I understand these are not real prices" />
              <Button size="sm" busy={busy} busyLabel="Saving…" disabled={busy || !acknowledged} onClick={() => void change(true, false)}>
                Turn on generated prices
              </Button>
            </div>
          ) : null}
          {saved === true ? (
            <Button size="sm" variant="outline" busy={busy} busyLabel="Saving…" disabled={busy} onClick={() => void change(false, true)}>
              Turn off generated prices
            </Button>
          ) : null}
        </>
      ) : null}
    </section>
  );
}

function presentRunning(state: SetupGeneratedPricesDto): { status: "info" | "ready" | "action"; label: string } {
  if (state.runningEnabled === null) return { status: "info", label: "Not reported" };
  if (!state.setOutsideFile && state.savedEnabled !== null && state.savedEnabled !== state.runningEnabled) return { status: "action", label: "Restart needed" };
  return state.runningEnabled ? { status: "ready", label: "On" } : { status: "info", label: "Off" };
}

function describeFailure(reason: unknown): string {
  const status = typeof reason === "object" && reason !== null ? (reason as { status?: unknown }).status : undefined;
  if (status === 401) return "Sign in to change this setting. Nothing was changed.";
  if (status === 403) return "Changing this setting requires the ManageProviders and ModifyConfig permissions. Nothing was changed.";
  if (status === 422) return "The host refused the change. The current setting is shown below.";
  return "The change could not be confirmed. Check the current setting before trying again.";
}
