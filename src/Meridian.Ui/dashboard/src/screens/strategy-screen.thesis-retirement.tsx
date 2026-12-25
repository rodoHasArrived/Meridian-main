import { useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { TextArea } from "@/components/ui/text-area";
import { Select } from "@/components/ui/select";
import { apiPostJson } from "@/lib/api";
import { investmentThesisRetirementsEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { InvestmentThesis, StrategyRetirement } from "@/types";
import { MeasureItem } from "./strategy-screen.research-comparison";
import { thesisConclusionLabel, thesisErrorMessages } from "./strategy-screen.thesis.format";

function Retirement({ retirement }: { retirement: StrategyRetirement }) {
  const name = retirement.label ?? retirement.strategyName;
  const measures = retirement.comparison?.measures ?? [];
  return (
    <li aria-label={`Retired ${name}`} className="space-y-2 rounded-md border border-border/60 bg-background/45 px-3 py-2 text-xs">
      <div className="text-sm font-medium text-foreground">{name} · Retired</div>
      <p className="text-muted-foreground">
        {retirement.retiredBy} · {retirement.retiredAt.slice(0, 10)} · Thesis outcome: {thesisConclusionLabel(retirement.conclusion.conclusion)}
      </p>
      <p className="text-sm text-foreground">{retirement.lessons}</p>
      {retirement.comparison ? <p>{retirement.comparison.summary}</p> : <p>This version was never run on paper or live.</p>}
      {measures.length > 0 ? (
        <details>
          <summary className="cursor-pointer">Last run beside its backtest</summary>
          <ul aria-label={`${name}: last run beside its backtest`} className="mt-2 space-y-2">
            {measures.map((measure) => <MeasureItem key={measure.code} measure={measure} />)}
          </ul>
        </details>
      ) : null}
      {retirement.runs.map((run) => (
        <p key={run.runId} className="break-words text-muted-foreground">
          {run.holdings}{run.liveAuthorization ? ` Live authorization: ${run.liveAuthorization.toLowerCase()}.` : ""}
        </p>
      ))}
      {retirement.holdingsNote ? <p>Remaining positions: {retirement.holdingsNote}</p> : null}
    </li>
  );
}

/** The versions retired under a thesis, and the form that retires one once the thesis is concluded. */
export function ThesisRetirements({ thesis, onChanged }: { thesis: InvestmentThesis; onChanged: () => void }) {
  const retirements = thesis.retirements ?? [];
  const retired = new Set(retirements.map((item) => item.strategyArtifactId));
  const open = thesis.candidates.map((item) => item.candidate)
    .filter((candidate) => candidate.strategyArtifactId && !retired.has(candidate.strategyArtifactId));
  const [chosen, setChosen] = useState("");
  const [lessons, setLessons] = useState("");
  const [holdingsNote, setHoldingsNote] = useState("");
  const [endIdleRuns, setEndIdleRuns] = useState(false);
  const [busy, setBusy] = useState(false);
  const [errors, setErrors] = useState<string[]>([]);
  const candidateId = open.some((candidate) => candidate.candidateId === chosen) ? chosen : open[0]?.candidateId;

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true); setErrors([]);
    try {
      await apiPostJson<unknown>(investmentThesisRetirementsEndpoint(thesis.thesisId), {
        candidateId, lessons, holdingsNote: holdingsNote.trim() || null, expectedFingerprint: thesis.evidenceFingerprint, endIdleRuns
      }, { allowDevelopmentFallback: false });
      setLessons(""); setHoldingsNote(""); setEndIdleRuns(false);
      onChanged();
    } catch (error) {
      setErrors(thesisErrorMessages(error, "The version was not retired."));
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      {retirements.length > 0 ? (
        <ul aria-label="Retired versions" className="space-y-2">
          {retirements.map((item) => <Retirement key={item.retirementId} retirement={item} />)}
        </ul>
      ) : null}
      {thesis.conclusionCurrency === "current" && candidateId ? (
        <details className="rounded-md border border-border/60 px-3 py-2">
          <summary className="cursor-pointer text-sm font-medium text-foreground">Retire a strategy version</summary>
          <form onSubmit={(event) => void submit(event)} className="mt-2 space-y-2 text-sm">
            <label className="block">Version
              <Select aria-label="Version to retire" value={candidateId} onChange={(event) => setChosen(event.target.value)}>
                {open.map((candidate) => (
                  <option key={candidate.candidateId} value={candidate.candidateId}>{candidate.label ?? candidate.runId}</option>
                ))}
              </Select>
            </label>
            <label className="block">What was learned
              <TextArea aria-label="What was learned" value={lessons} required maxLength={2000}
                onChange={(event) => setLessons(event.target.value)} />
            </label>
            <label className="block">What became of any remaining positions (optional)
              <TextArea aria-label="What became of any remaining positions" value={holdingsNote} maxLength={2000}
                onChange={(event) => setHoldingsNote(event.target.value)} />
            </label>
            <Checkbox checked={endIdleRuns} onCheckedChange={setEndIdleRuns} label="End its paused or waiting runs for good" />
            <p className="text-xs text-muted-foreground">
              None of its runs may be trading, with no open or held order and any live authorization revoked or expired. This record cannot be undone.
              It closes no position and does not stop the version from being promoted again.
            </p>
            <Button type="submit" size="sm" disabled={busy || !lessons.trim()}>{busy ? "Retiring…" : "Retire version"}</Button>
            {errors.length > 0 ? (
              <ul role="alert" className="list-disc space-y-1 pl-5 text-foreground">{errors.map((message) => <li key={message}>{message}</li>)}</ul>
            ) : null}
          </form>
        </details>
      ) : null}
    </>
  );
}
