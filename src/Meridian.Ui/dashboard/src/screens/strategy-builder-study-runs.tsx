// Background walk-forward studies: what is waiting, running and finished, and the result of one.
import { Button } from "@/components/ui/button";
import { ErrorNotice } from "@/components/ui/error-notice";
import { LocalDateText } from "@/components/ui/local-date-text";
import { TimeText } from "@/components/ui/time-text";
import { StatusBadge } from "@/design-system/status";
import { formatCount, pluralizeCount } from "@/lib/format";
import { BACKGROUND_NOT_ACCEPTING, BACKGROUND_RESULT_NOTICE } from "@/screens/strategy-builder-screen.copy";
import { formatParameterValue, objectiveLabel } from "@/screens/strategy-builder-studies.view-model";
import { RequestError } from "@/screens/strategy-builder-study-form";
import { WalkForwardResults } from "@/screens/strategy-builder-study-results";
import { describeOutstanding, isOutstanding, type StrategyBuilderStudyRunsState } from "@/screens/strategy-builder-study-runs.state";
import type { StrategyBuilderWalkForwardRequest } from "@/types";
import type { StrategyBuilderStudyRunStatus, StrategyBuilderStudyRunSummary } from "@/types/strategy-builder-study-runs.types";

const BADGES: Record<StrategyBuilderStudyRunStatus, string> = {
  Queued: "info", Running: "info", Completed: "ready", Failed: "blocked", Cancelled: "review", Interrupted: "action"
};

/** Starts the study as entered without making the builder busy. */
export function BackgroundStartButton({ runs, blocker, prepare }: {
  runs: StrategyBuilderStudyRunsState;
  blocker: string | null;
  prepare: () => StrategyBuilderWalkForwardRequest | null;
}) {
  const reason = blocker ?? (runs.acceptingRuns === false ? BACKGROUND_NOT_ACCEPTING : runs.pending !== null ? "Wait for the last request to finish." : null);
  return (
    <Button type="button" variant="outline" busy={runs.pending === "start"} busyLabel="Starting" disabled={reason !== null} disabledReason={reason}
      onClick={() => {
        const request = prepare();
        if (request) void runs.start(request);
      }}>
      Run in background
    </Button>
  );
}

function RunState({ run }: { run: StrategyBuilderStudyRunSummary }) {
  if (isOutstanding(run)) return <>{describeOutstanding(run)}</>;
  switch (run.status) {
    case "Completed": return <>Finished <TimeText value={run.finishedAt} fallback="at an unknown time" />.</>;
    case "Failed": return <>{run.message ?? "The reason was not recorded."}</>;
    case "Cancelled": return <>Cancelled by {run.cancelRequestedBy ?? "an unknown user"}, <TimeText value={run.cancelRequestedAt} fallback="time not recorded" />. No result was kept.</>;
    case "Interrupted": return <>The host stopped while this study was running. No result was kept.</>;
    default: return <>This state is not known to this version of the page.</>;
  }
}

function RunRow({ run, runs }: { run: StrategyBuilderStudyRunSummary; runs: StrategyBuilderStudyRunsState }) {
  const named = `${run.definitionName}, submitted ${run.submittedAt}`;
  const blocker = runs.acceptingRuns === false ? BACKGROUND_NOT_ACCEPTING : runs.pending !== null ? "Wait for the last request to finish." : null;
  const busy = runs.pending === run.runId;
  return (
    <li className="min-w-0 space-y-1 py-3" data-testid={`study-run-${run.runId}`}>
      <div className="flex flex-wrap items-center gap-2">
        <StatusBadge status={BADGES[run.status] ?? "info"} label={run.status === "Running" && run.cancelRequestedAt ? "Cancelling" : run.status} />
        <span className="min-w-0 break-words font-semibold text-foreground">{run.definitionName || "Unnamed definition"}</span>
        <span className="text-sm text-muted-foreground">
          <LocalDateText value={run.from} /> to <LocalDateText value={run.to} /> · {objectiveLabel(run.objective)}
        </span>
      </div>
      <p className="break-words text-sm text-foreground"><RunState run={run} /></p>
      <p className="text-xs leading-5 text-muted-foreground">
        Submitted by {run.submittedBy}, <TimeText value={run.submittedAt} />.{" "}
        {run.startedAt ? <>Started <TimeText value={run.startedAt} />. Stored bars are read from then on.</>
          : run.status === "Queued" ? "Stored bars are read when it starts, not when it was submitted." : "It never started."}
      </p>
      <div className="flex flex-wrap gap-2">
        {run.status === "Completed" ? (
          <Button type="button" size="sm" variant="secondary" aria-label={`Open result: ${named}`} onClick={() => runs.open(run.runId)}>Open result</Button>
        ) : null}
        {isOutstanding(run) && !run.cancelRequestedAt ? (
          <Button type="button" size="sm" variant="outline" aria-label={`Cancel: ${named}`} busy={busy} busyLabel="Cancelling" disabled={blocker !== null}
            disabledReason={blocker} onClick={() => void runs.cancel(run.runId)}>Cancel</Button>
        ) : null}
        {run.status === "Interrupted" || run.status === "Cancelled" || run.status === "Failed" ? (
          <Button type="button" size="sm" variant="outline" aria-label={`Start again: ${named}`} busy={busy} busyLabel="Starting" disabled={blocker !== null}
            disabledReason={blocker} onClick={() => void runs.startAgain(run.runId)}>Start again</Button>
        ) : null}
      </div>
    </li>
  );
}

function SettingsUsed({ request }: { request: StrategyBuilderWalkForwardRequest }) {
  const { backtest } = request;
  const varied = request.parameters ?? [];
  return (
    <p className="text-sm leading-6 text-muted-foreground">
      <LocalDateText value={backtest.from} /> to <LocalDateText value={backtest.to} />. Training {pluralizeCount(request.trainingDays, "day")}
      {request.anchoredTraining ? " or more, anchored at the start" : ""}, test {pluralizeCount(request.testDays, "day")}, step{" "}
      {pluralizeCount(request.stepDays || request.testDays, "day")}. Chosen by {objectiveLabel(request.objective)}. Starting cash{" "}
      {formatCount(backtest.initialCash)}, slippage {backtest.slippageBasisPoints === undefined ? "not recorded" : `${formatParameterValue(backtest.slippageBasisPoints)} bps`}.{" "}
      {varied.length === 0 ? "No parameters were varied." : `Varied: ${varied.map((range) => `${range.name} (${range.values.map(formatParameterValue).join(", ")})`).join("; ")}.`}
    </p>
  );
}

/** The study the address names. Its settings are the ones it ran with, never the editor's. */
function OpenedStudy({ runs }: { runs: StrategyBuilderStudyRunsState }) {
  const { openId, opened } = runs;
  if (!openId) return null;
  const run = runs.runs.find((listed) => listed.runId === openId) ?? opened?.detail?.run ?? null;
  return (
    <section aria-label="Opened background study" className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 p-3">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div className="min-w-0">
          <h4 className="break-words text-sm font-semibold text-foreground">{run ? run.definitionName || "Unnamed definition" : "Background study"}</h4>
          {run ? <p className="text-xs leading-5 text-muted-foreground">Submitted by {run.submittedBy}, <TimeText value={run.submittedAt} /></p> : null}
        </div>
        <Button type="button" size="sm" variant="ghost" onClick={() => runs.open(null)}>Close</Button>
      </div>
      {opened?.detail ? <SettingsUsed request={opened.detail.request} /> : null}
      {!opened ? <p role="status" className="text-sm">Opening the study…</p> : null}
      {opened?.error ? <ErrorNotice error={opened.error} title="This background study could not be opened." alwaysOfferRetry onRetry={runs.reload} /> : null}
      {opened && !opened.error && !opened.result && run ? <p className="text-sm text-foreground"><RunState run={run} /></p> : null}
      {opened?.result ? (
        <>
          <p className="text-sm leading-6 text-muted-foreground">{BACKGROUND_RESULT_NOTICE}</p>
          <WalkForwardResults result={opened.result} stale={false} />
        </>
      ) : null}
    </section>
  );
}

export function StrategyBuilderStudyRunsPanel({ runs }: { runs: StrategyBuilderStudyRunsState }) {
  return (
    <section aria-label="Background walk-forward studies" className="min-w-0 space-y-2" data-testid="strategy-builder-study-runs">
      <h3 className="text-sm font-semibold text-foreground">Background walk-forward studies</h3>
      {runs.listError ? (
        <ErrorNotice error={runs.listError} title="Background studies could not be loaded"
          help={runs.loaded ? <span>The list below is from the last successful read and may be out of date.</span> : undefined} />
      ) : null}
      {!runs.loaded && !runs.listError ? <p role="status" className="text-sm">Loading background studies…</p> : null}
      {runs.acceptingRuns === false ? <p className="text-sm text-warning">{BACKGROUND_NOT_ACCEPTING}</p> : null}
      {runs.unreadable > 0 ? <p className="text-sm text-warning">{pluralizeCount(runs.unreadable, "study record")} could not be read.</p> : null}
      <div aria-live="polite">{runs.notice ? <p role="status" className="text-sm text-muted-foreground">{runs.notice}</p> : null}</div>
      <RequestError title="The request was not completed" error={runs.commandError} />
      {runs.loaded && !runs.listError && runs.runs.length === 0 && runs.unreadable === 0 ? <p className="text-sm text-muted-foreground">No background studies yet.</p> : null}
      {runs.runs.length > 0 ? (
        <>
          <ul className="divide-y divide-border/70">{runs.runs.map((run) => <RunRow key={run.runId} run={run} runs={runs} />)}</ul>
          <p className="text-xs text-muted-foreground">The latest 50 finished studies are kept.</p>
        </>
      ) : null}
      <OpenedStudy runs={runs} />
    </section>
  );
}
