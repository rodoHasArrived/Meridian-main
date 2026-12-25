import { useEffect, useId, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { isApiError } from "@/lib/api-errors";
import { workstationRunRetirementEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { RetireStrategyRunRequest, StrategyRetirementReasonCode, StrategyRunPostMortem } from "@/types/strategy-governance-evidence";
import { ExpectedBehaviourTable } from "./strategy-screen.expected-behaviour";
import { thesisConclusionLabel } from "./strategy-screen.thesis.format";
import {
  buildPostMortemFields,
  isDefiniteRetirementRefusal,
  postMortemFiguresNote,
  readPostMortemFromRefusal,
  RETIREMENT_REASON_CODES,
  RETIREMENT_REASON_TEXT_MAX,
  RETIREMENT_REASONS,
  retirementBlocker,
  retirementConfirmationText
} from "./strategy-screen.retirement.view-model";

function failureText(failure: unknown, fallback: string): string {
  return failure instanceof Error && failure.message.trim() ? failure.message.trim().replace(/[.\s]+$/, "") : fallback;
}

/** The retained record of why and how a run was retired, as known at that moment. */
export function StrategyRunPostMortemView({ postMortem }: { postMortem: StrategyRunPostMortem }) {
  const note = postMortemFiguresNote(postMortem);
  const expected = postMortem.expectedBehaviour;
  return (
    <div className="space-y-2" aria-label={`Post-mortem of run ${postMortem.runId}`} role="group">
      <p className="font-medium">Retired. This run is not promoted again.</p>
      <blockquote className="border-l-2 border-border pl-2">{postMortem.reasonText}</blockquote>
      <dl className="grid grid-cols-1 gap-x-3 gap-y-1 sm:grid-cols-2">
        {buildPostMortemFields(postMortem).map((field) => (
          <div key={field.label} className="min-w-0">
            <dt className="text-muted-foreground">{field.label}</dt>
            <dd className="break-words tabular-nums">{field.value}</dd>
          </div>
        ))}
      </dl>
      {note ? <p className="text-muted-foreground">{note}</p> : null}
      <div className="space-y-1">
        <p className="font-medium text-muted-foreground">Investment theses at retirement</p>
        {postMortem.theses.length > 0 ? (
          <ul aria-label="Investment theses at retirement" className="list-disc space-y-0.5 pl-5">
            {postMortem.theses.map((thesis) => (
              <li key={`${thesis.thesisId}:${thesis.candidateId}`}>
                {thesis.title}{thesis.latestConclusion ? ` (latest conclusion: ${thesisConclusionLabel(thesis.latestConclusion)})` : ""}
              </li>
            ))}
          </ul>
        ) : <p>No investment thesis was linked to the run when it was retired.</p>}
      </div>
      <div className="space-y-1">
        <p className="font-medium text-muted-foreground">Against the promotion envelope, at retirement</p>
        {!expected ? <p>No envelope reading was recorded with the retirement.</p>
          : expected.comparison ? <ExpectedBehaviourTable reading={expected} ariaLabel="Realized figures against the envelope at retirement" />
            : <p>{expected.detail}</p>}
      </div>
    </div>
  );
}

type RetirementLoad =
  | { state: "loading" }
  | { state: "not-retired" }
  | { state: "retired"; postMortem: StrategyRunPostMortem }
  | { state: "error"; message: string };

/**
 * Retire a paper or live run permanently and read its post-mortem. Retiring asks for a reason from
 * the server's taxonomy and the operator's own words, then a separate confirmation; the server
 * stops the run first when it is still open and refuses when it cannot.
 */
export function StrategyRunRetirementPanel({ runId, runMode, onRetired }: {
  runId: string;
  runMode: string;
  /** Called once the run is known to be retired after a retirement attempt, so the screen can reload the run. */
  onRetired?: () => void;
}) {
  const id = useId();
  const [load, setLoad] = useState<RetirementLoad>({ state: "loading" });
  const [step, setStep] = useState<"closed" | "form" | "confirm">("closed");
  const [reasonCode, setReasonCode] = useState<StrategyRetirementReasonCode | "">("");
  const [reasonText, setReasonText] = useState("");
  const [busy, setBusy] = useState(false);
  const [outcome, setOutcome] = useState<string | null>(null);

  useEffect(() => {
    setLoad({ state: "loading" }); setStep("closed"); setReasonCode(""); setReasonText(""); setOutcome(null);
    const controller = new AbortController();
    apiGetJson<StrategyRunPostMortem>(workstationRunRetirementEndpoint(runId), { signal: controller.signal, allowDevelopmentFallback: false })
      .then((postMortem) => { if (!controller.signal.aborted) setLoad({ state: "retired", postMortem }); })
      .catch((failure: unknown) => {
        if (controller.signal.aborted) return;
        if (isApiError(failure) && failure.status === 404) setLoad({ state: "not-retired" });
        else setLoad({ state: "error", message: `Whether this run was retired could not be read: ${failureText(failure, "the service gave no reason")}.` });
      });
    return () => controller.abort();
  }, [runId]);

  const blocker = retirementBlocker(reasonCode, reasonText);

  async function retire(event: FormEvent) {
    event.preventDefault();
    if (!reasonCode || blocker || busy) return;
    setBusy(true); setOutcome(null);
    const request: RetireStrategyRunRequest = { reasonCode, reasonText: reasonText.trim() };
    const showRetired = (postMortem: StrategyRunPostMortem) => {
      setLoad({ state: "retired", postMortem });
      setStep("closed");
      onRetired?.();
    };
    try {
      showRetired(await apiPostJson<StrategyRunPostMortem>(workstationRunRetirementEndpoint(runId), request, { allowDevelopmentFallback: false }));
    } catch (failure) {
      const reason = failureText(failure, "the service gave no reason");
      if (isDefiniteRetirementRefusal(failure)) {
        const earlier = readPostMortemFromRefusal(failure);
        setOutcome(`The run was not retired: ${reason}.`);
        if (earlier) showRetired(earlier);
        else setStep("form");
        return;
      }
      // The answer was lost or the server failed: it may still have stopped the run and kept its
      // post-mortem, so read the retirement again before saying what happened.
      try {
        showRetired(await apiGetJson<StrategyRunPostMortem>(workstationRunRetirementEndpoint(runId), { allowDevelopmentFallback: false }));
        setOutcome(`The answer to the retirement was lost (${reason}), but the run is retired: its post-mortem is below.`);
      } catch (check) {
        if (isApiError(check) && check.status === 404) {
          setOutcome(`The run was not retired: ${reason}.`);
        } else {
          setOutcome(`Whether the run was retired is not known: ${reason}, and reading it again failed (${failureText(check, "no reason given")}). `
            + "Refresh before acting on this run. Retiring again is safe: an already retired run is refused with its post-mortem.");
        }
        setStep("form");
      }
    } finally {
      setBusy(false);
    }
  }

  return (
    <section className="my-4 space-y-2 rounded border border-border p-3 text-xs" aria-label="Retirement">
      <h4 className="font-semibold">Retirement</h4>
      {outcome ? <p role="alert">{outcome}</p> : null}
      {load.state === "loading" ? <p role="status">Reading whether this run was retired…</p>
        : load.state === "error" ? <p role="status">{load.message}</p>
          : load.state === "retired" ? <StrategyRunPostMortemView postMortem={load.postMortem} />
            : step === "closed" ? (
              <div className="flex flex-wrap items-center gap-2">
                <span>This run is not retired.</span>
                <Button type="button" size="sm" variant="outline" onClick={() => setStep("form")}>Retire this run…</Button>
              </div>
            ) : (
              <form className="space-y-2" aria-label="Retire this run" onSubmit={(event) => {
                if (step === "form") { event.preventDefault(); if (!blocker) setStep("confirm"); return; }
                void retire(event);
              }}>
                <fieldset disabled={step === "confirm" || busy} className="space-y-2">
                  <div className="max-w-sm">
                    <label htmlFor={`${id}-reason`} className="mb-1 block font-medium text-muted-foreground">Reason</label>
                    <Select id={`${id}-reason`} value={reasonCode} placeholder="Choose a reason"
                      onChange={(event) => setReasonCode(event.target.value as StrategyRetirementReasonCode)}>
                      {RETIREMENT_REASON_CODES.map((code) => <option key={code} value={code}>{RETIREMENT_REASONS[code].label}</option>)}
                    </Select>
                    {reasonCode ? <p className="mt-1 text-muted-foreground">{RETIREMENT_REASONS[reasonCode].hint}</p> : null}
                  </div>
                  <div>
                    <label htmlFor={`${id}-text`} className="mb-1 block font-medium text-muted-foreground">In your own words</label>
                    <TextArea id={`${id}-text`} rows={3} maxLength={RETIREMENT_REASON_TEXT_MAX} value={reasonText}
                      onChange={(event) => setReasonText(event.target.value)} />
                  </div>
                </fieldset>
                {step === "form" ? (
                  <div className="flex flex-wrap gap-2">
                    <Button type="submit" size="sm" disabled={blocker !== null} disabledReason={blocker}>Review retirement</Button>
                    <Button type="button" size="sm" variant="ghost" onClick={() => setStep("closed")}>Cancel</Button>
                  </div>
                ) : (
                  <div className="space-y-2 rounded border border-warning/40 bg-warning/10 p-2">
                    <p role="status">{retirementConfirmationText(runId, runMode)}</p>
                    <div className="flex flex-wrap gap-2">
                      <Button type="submit" size="sm" variant="destructive" busy={busy} busyLabel="Retiring the run">Confirm retirement</Button>
                      <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={() => setStep("form")}>Back</Button>
                    </div>
                  </div>
                )}
              </form>
            )}
    </section>
  );
}
