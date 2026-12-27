import { useCallback, useEffect, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import {
  investmentThesisCandidatesEndpoint, investmentThesisConclusionsEndpoint, investmentThesisEndpoint, workstationRunThesesEndpoint
} from "@/lib/workstation-endpoints.strategy-lifecycle";
import type {
  InvestmentThesis, InvestmentThesisCandidateEvidence, InvestmentThesisStageEvidence, StateInvestmentThesisRequest,
  StrategyRunTheses, StrategyRunThesisLink
} from "@/types";
import { ThesisRetirements } from "./strategy-screen.thesis-retirement";
import {
  buildThesisCriteria, describeThesisCriterion, formatThesisFigure, thesisConclusionLabel, thesisErrorMessages
} from "./strategy-screen.thesis.format";

const READINGS: Record<string, { label: string; severity: "ready" | "review" | "info" }> = {
  met: { label: "Met", severity: "ready" },
  "not-met": { label: "Not met", severity: "review" },
  unavailable: { label: VALUE_STATE_LABELS.unavailable, severity: "info" }
};

const STATUSES: Record<string, { label: string; severity: "ready" | "review" | "info" }> = {
  open: { label: "No conclusion", severity: "info" },
  concluded: { label: "Concluded", severity: "ready" },
  "conclusion-superseded": { label: "Conclusion out of date", severity: "review" }
};

const TEXTAREA = "mt-1 min-h-16 w-full rounded border border-border bg-background p-2 text-sm";

function isRunTheses(value: unknown): value is StrategyRunTheses {
  const candidate = value as Partial<StrategyRunTheses> | null | undefined;
  return Boolean(candidate) && Array.isArray(candidate?.theses) && Array.isArray(candidate?.notes);
}

function isThesis(value: unknown): value is InvestmentThesis {
  const candidate = value as Partial<InvestmentThesis> | null | undefined;
  return Boolean(candidate) && typeof candidate?.thesisId === "string" && Array.isArray(candidate?.candidates) &&
    typeof candidate?.evidenceFingerprint === "string" && Boolean(candidate?.current) && Boolean(candidate?.trials);
}

function formatDay(value: string): string {
  const parsed = new Date(value);
  return Number.isNaN(parsed.getTime()) ? value : parsed.toISOString().slice(0, 10);
}

function Errors({ messages }: { messages: string[] }) {
  if (messages.length === 0) return null;
  return (
    <ul role="alert" className="mt-2 list-disc space-y-1 pl-5 text-sm text-foreground">
      {messages.map((message) => <li key={message}>{message}</li>)}
    </ul>
  );
}

function Stage({ title, stage, empty }: { title: string; stage: InvestmentThesisStageEvidence | null; empty: string }) {
  if (!stage) return <p className="text-muted-foreground">{title}: {empty}</p>;
  return (
    <div>
      <div className="text-muted-foreground">
        {title} <span className="break-all font-mono">{stage.runId}</span>
        {stage.from && stage.to ? ` · ${stage.from} to ${stage.to}` : ""}
      </div>
      {stage.readings.length === 0 ? <p className="text-muted-foreground">No criterion is stated for this stage.</p> : (
        <ul className="mt-1 space-y-1">
          {stage.readings.map((reading) => {
            const badge = READINGS[reading.reading] ?? { label: reading.reading, severity: "info" as const };
            return (
              <li key={reading.code} aria-label={`${describeThesisCriterion(reading)}: ${badge.label}`}
                className="flex flex-wrap items-center justify-between gap-2 border-t border-border/40 pt-1">
                <span className="text-foreground">{describeThesisCriterion(reading)}</span>
                <span className="flex items-center gap-2">
                  <span className="tabular-nums">{formatThesisFigure(reading.measure, reading.observed)}</span>
                  <StatusBadge status={badge.severity} label={badge.label} />
                </span>
                {reading.detail ? <span className="basis-full text-muted-foreground">{reading.detail}</span> : null}
              </li>
            );
          })}
        </ul>
      )}
    </div>
  );
}

function Candidate({ evidence }: { evidence: InvestmentThesisCandidateEvidence }) {
  const name = evidence.candidate.label ?? evidence.candidate.runId;
  const meeting = evidence.backtestsOfVersionMeetingResearchCriteria;
  return (
    <li aria-label={`Candidate ${name}`} className="space-y-2 rounded-md border border-border/60 bg-background/45 px-3 py-2 text-xs">
      <div className="text-sm font-medium text-foreground">{name}</div>
      <Stage title="Research backtest" stage={evidence.research} empty="the named backtest could not be read." />
      <Stage title="Latest paper or live run" stage={evidence.deployed} empty="none is retained for this version. Nothing is read in its place." />
      <p className="text-muted-foreground">
        {evidence.backtestsOfVersion} retained backtest{evidence.backtestsOfVersion === 1 ? "" : "s"} of this version
        {typeof meeting === "number" ? `; ${meeting} meet${meeting === 1 ? "s" : ""} every research criterion.` : "."}
      </p>
      {evidence.notes.map((note) => <p key={note} className="text-muted-foreground">{note}</p>)}
    </li>
  );
}

function ConcludeForm({ thesis, onChanged }: { thesis: InvestmentThesis; onChanged: () => void }) {
  const [conclusion, setConclusion] = useState("inconclusive");
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [errors, setErrors] = useState<string[]>([]);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true); setErrors([]);
    try {
      await apiPostJson<unknown>(investmentThesisConclusionsEndpoint(thesis.thesisId),
        { conclusion, reason, expectedFingerprint: thesis.evidenceFingerprint }, { allowDevelopmentFallback: false });
      setReason("");
      onChanged();
    } catch (error) {
      setErrors(thesisErrorMessages(error, "The conclusion was not recorded."));
    } finally {
      setBusy(false);
    }
  }

  return (
    <form onSubmit={(event) => void submit(event)} className="mt-3 space-y-2 border-t border-border/40 pt-2 text-sm">
      <label className="block">Conclusion on the figures shown
        <Select aria-label="Thesis conclusion" value={conclusion} onChange={(event) => setConclusion(event.target.value)}>
          <option value="supported-so-far">Supported so far</option>
          <option value="inconclusive">Inconclusive</option>
          <option value="not-supported">Not supported</option>
          <option value="withdrawn">Withdrawn</option>
        </Select>
      </label>
      <label className="block">Reason
        <textarea aria-label="Reason for the conclusion" className={TEXTAREA} value={reason} required maxLength={2000}
          onChange={(event) => setReason(event.target.value)} />
      </label>
      <Button type="submit" size="sm" disabled={busy || !reason.trim()}>{busy ? "Recording…" : "Record conclusion"}</Button>
      <Errors messages={errors} />
    </form>
  );
}

function ThesisCard({ link, thesis, runId, isBacktest, onChanged }: {
  link: StrategyRunThesisLink; thesis: InvestmentThesis | null; runId: string; isBacktest: boolean; onChanged: () => void;
}) {
  const [busy, setBusy] = useState(false);
  const [errors, setErrors] = useState<string[]>([]);
  const status = STATUSES[thesis?.status ?? "open"] ?? { label: thesis?.status ?? "", severity: "info" as const };

  async function linkThisRun() {
    setBusy(true); setErrors([]);
    try {
      await apiPostJson<unknown>(investmentThesisCandidatesEndpoint(link.thesisId), { runId }, { allowDevelopmentFallback: false });
      onChanged();
    } catch (error) {
      setErrors(thesisErrorMessages(error, "The backtest was not linked."));
    } finally {
      setBusy(false);
    }
  }

  return (
    <li aria-label={`Thesis ${link.title}`} className="space-y-2 rounded-md border border-border/70 bg-secondary/20 px-3 py-3">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <span className="text-sm font-semibold text-foreground">{link.title}</span>
        {thesis ? <StatusBadge status={status.severity} label={status.label} /> : null}
      </div>
      <p className="text-xs text-muted-foreground">{link.detail}</p>
      <dl className="space-y-1 text-sm">
        <div><dt className="text-xs text-muted-foreground">Rationale</dt><dd className="text-foreground">{link.rationale}</dd></div>
        <div><dt className="text-xs text-muted-foreground">Would count against it</dt><dd className="text-foreground">{link.invalidatedBy ?? "Not stated"}</dd></div>
      </dl>
      {link.relation === "same-strategy-other-version" && isBacktest ? (
        <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => void linkThisRun()}>
          {busy ? "Linking…" : "Link this backtest as a candidate"}
        </Button>
      ) : null}
      <Errors messages={errors} />
      {!thesis ? <p role="status" className="text-sm text-muted-foreground">The evidence for this thesis could not be read.</p> : (
        <>
          {thesis.candidates.length > 0 ? (
            <ul aria-label="Candidates" className="space-y-2">
              {thesis.candidates.map((evidence) => <Candidate key={evidence.candidate.candidateId} evidence={evidence} />)}
            </ul>
          ) : <p className="text-sm text-muted-foreground">The thesis has no candidate.</p>}
          <p className="text-xs text-muted-foreground">{thesis.trials.statement}</p>
          {thesis.conclusion ? (
            <div className="text-sm">
              <span className="font-medium text-foreground">{thesisConclusionLabel(thesis.conclusion.conclusion)}</span>
              <span className="text-muted-foreground"> · {thesis.conclusion.concludedBy} · {formatDay(thesis.conclusion.concludedAt)}</span>
              <p className="text-foreground">{thesis.conclusion.reason}</p>
              {thesis.conclusionChanges.map((change) => <p key={change} className="text-xs text-muted-foreground">{change}</p>)}
            </div>
          ) : null}
          {thesis.notes.map((note) => <p key={note} className="text-xs text-muted-foreground">{note}</p>)}
          <ConcludeForm thesis={thesis} onChanged={onChanged} />
          <ThesisRetirements thesis={thesis} onChanged={onChanged} />
          <p className="text-xs text-muted-foreground">{thesis.method}</p>
        </>
      )}
    </li>
  );
}

function StateThesisForm({ runId, onChanged }: { runId: string; onChanged: () => void }) {
  const [title, setTitle] = useState("");
  const [rationale, setRationale] = useState("");
  const [invalidatedBy, setInvalidatedBy] = useState("");
  const [minimumReturnPercent, setMinimumReturnPercent] = useState("");
  const [maximumDrawdownPercent, setMaximumDrawdownPercent] = useState("");
  const [minimumFills, setMinimumFills] = useState("");
  const [deployedMaximumDrawdownPercent, setDeployedMaximumDrawdownPercent] = useState("");
  const [busy, setBusy] = useState(false);
  const [errors, setErrors] = useState<string[]>([]);

  async function submit(event: FormEvent) {
    event.preventDefault();
    const built = buildThesisCriteria({ minimumReturnPercent, maximumDrawdownPercent, minimumFills, deployedMaximumDrawdownPercent });
    if (built.errors.length > 0) { setErrors(built.errors); return; }
    setBusy(true); setErrors([]);
    const request: StateInvestmentThesisRequest = {
      title, rationale, invalidatedBy: invalidatedBy.trim() || null, criteria: built.criteria, candidateRunId: runId
    };
    try {
      await apiPostJson<unknown>(UI_API_ROUTES.InvestmentTheses, request, { allowDevelopmentFallback: false });
      // Cleared so a second click cannot record the same thesis twice.
      setTitle(""); setRationale(""); setInvalidatedBy(""); setMinimumReturnPercent(""); setMaximumDrawdownPercent("");
      setMinimumFills(""); setDeployedMaximumDrawdownPercent("");
      onChanged();
    } catch (error) {
      setErrors(thesisErrorMessages(error, "The thesis was not recorded."));
    } finally {
      setBusy(false);
    }
  }

  return (
    <details className="mt-2 rounded-md border border-border/60 px-3 py-2">
      <summary className="cursor-pointer text-sm font-medium text-foreground">State a thesis for this backtest</summary>
      <form onSubmit={(event) => void submit(event)} className="mt-2 space-y-2 text-sm">
        <label className="block">Title<Input aria-label="Thesis title" value={title} maxLength={200} required onChange={(event) => setTitle(event.target.value)} /></label>
        <label className="block">Why this should earn a return
          <textarea aria-label="Thesis rationale" className={TEXTAREA} value={rationale} maxLength={4000} required onChange={(event) => setRationale(event.target.value)} />
        </label>
        <label className="block">What would count against it
          <textarea aria-label="What would count against the thesis" className={TEXTAREA} value={invalidatedBy} maxLength={1000} onChange={(event) => setInvalidatedBy(event.target.value)} />
        </label>
        <fieldset className="grid gap-2 rounded border border-border p-3 sm:grid-cols-2">
          <legend className="px-1 text-xs text-muted-foreground">Criteria (leave blank to state none)</legend>
          <label>Minimum net return in research, %<Input aria-label="Minimum net return percent" inputMode="decimal" value={minimumReturnPercent} onChange={(event) => setMinimumReturnPercent(event.target.value)} /></label>
          <label>Maximum drawdown in research, %<Input aria-label="Maximum drawdown percent" inputMode="decimal" value={maximumDrawdownPercent} onChange={(event) => setMaximumDrawdownPercent(event.target.value)} /></label>
          <label>Minimum fills in research<Input aria-label="Minimum fills" inputMode="numeric" value={minimumFills} onChange={(event) => setMinimumFills(event.target.value)} /></label>
          <label>Maximum drawdown in paper or live, %<Input aria-label="Maximum drawdown percent in paper or live" inputMode="decimal" value={deployedMaximumDrawdownPercent} onChange={(event) => setDeployedMaximumDrawdownPercent(event.target.value)} /></label>
        </fieldset>
        <p className="text-xs text-muted-foreground">This backtest becomes the first candidate. Recording a thesis approves nothing and starts nothing.</p>
        <Button type="submit" size="sm" disabled={busy}>{busy ? "Recording…" : "Record thesis"}</Button>
        <Errors messages={errors} />
      </form>
    </details>
  );
}

/**
 * The investment thesis a run's strategy version was researched under: the rationale, what would
 * count against it, and the stated criteria read on each candidate's retained runs. Recording a
 * thesis or a conclusion is a research record; it approves nothing and sends nothing.
 */
export function StrategyRunThesisPanel({ runId, isBacktest }: { runId: string; isBacktest: boolean }) {
  const [links, setLinks] = useState<StrategyRunTheses | null>(null);
  const [theses, setTheses] = useState<Record<string, InvestmentThesis>>({});
  const [error, setError] = useState<string | null>(null);
  const [version, setVersion] = useState(0);
  const reload = useCallback(() => setVersion((current) => current + 1), []);

  useEffect(() => { setLinks(null); setTheses({}); }, [runId]);

  useEffect(() => {
    setError(null);
    const controller = new AbortController();
    const options = { signal: controller.signal, allowDevelopmentFallback: false };
    void (async () => {
      try {
        const next = await apiGetJson<unknown>(workstationRunThesesEndpoint(runId), options);
        if (controller.signal.aborted) return;
        if (!isRunTheses(next)) { setError("The theses for this run are unavailable."); return; }
        const loaded = await Promise.all(next.theses.map((link) =>
          apiGetJson<unknown>(investmentThesisEndpoint(link.thesisId), options).catch(() => null)));
        if (controller.signal.aborted) return;
        const byId: Record<string, InvestmentThesis> = {};
        for (const thesis of loaded) if (isThesis(thesis)) byId[thesis.thesisId] = thesis;
        setTheses(byId);
        setLinks(next);
      } catch {
        if (!controller.signal.aborted) setError("The theses for this run are unavailable.");
      }
    })();
    return () => controller.abort();
  }, [runId, version]);

  return (
    <section aria-label="Investment thesis" className="mt-4 border-t border-border/60 pt-3">
      <h5 className="text-sm font-semibold text-foreground">Investment thesis</h5>
      {error ? <p role="status" aria-live="polite" className="mt-2 text-sm text-muted-foreground">{error}</p>
        : !links ? <p role="status" aria-live="polite" className="mt-2 text-sm text-muted-foreground">Loading theses…</p>
        : <>
          {links.theses.length === 0 ? (
            <p role="status" aria-live="polite" className="mt-2 text-sm text-muted-foreground">
              No thesis is recorded for this run&apos;s strategy.{isBacktest ? "" : " A thesis is linked from the backtest of the strategy version."}
            </p>
          ) : (
            <ul aria-label="Theses" className="mt-2 space-y-3">
              {links.theses.map((link) => (
                <ThesisCard key={link.thesisId} link={link} thesis={theses[link.thesisId] ?? null} runId={runId} isBacktest={isBacktest} onChanged={reload} />
              ))}
            </ul>
          )}
          {isBacktest ? <StateThesisForm key={runId} runId={runId} onChanged={reload} /> : null}
          {links.notes.map((note) => <p key={note} className="mt-2 text-xs text-muted-foreground">{note}</p>)}
        </>}
    </section>
  );
}
