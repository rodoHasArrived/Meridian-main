import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import {
  cancelResearchAttempt, getResearchLineage,
  submitResearchAttempt
} from "@/lib/api/research-projects.api";
import type { ResearchAttempt, ResearchExperiment, ResearchSubmission } from "@/types";
import { ApiError } from "@/lib/api-errors";
import { Facts, Failure, Stamp, State } from "./common";
import { useRecord, verify } from "./resource";
import { useCommand } from "./command";
import { Findings, useWorkspaceNavigation } from "./shell";
import { short, words } from "./library-model";
import { resultFindings } from "./findings";
import { runPath } from "./navigation";
import { Assumptions, Metrics, ObservedInputs } from "./results";
import type { AttemptData } from "./attempt-data";
import { formatCompactTimestamp } from "@/lib/format";
import { useReadOnly } from "./permissions";

export function Attempts({ experiment, archived, attempts, recordingLimit }: {
  experiment: ResearchExperiment; archived: boolean; attempts: AttemptData; recordingLimit?: string;
}) {
  const { change, href } = useWorkspaceNavigation();
  const { projectId, experimentId } = experiment;
  const { list, receipt, selected, active, otherActive, uncertain, rememberIntent } = attempts;
  const row = receipt.data;
  const command = useCommand(JSON.stringify([experimentId, selected]));
  const readOnly = useReadOnly();
  function submit(body: ResearchSubmission) {
    if (readOnly || archived || active || otherActive || (body.kind === "RecordBacktest" && (historical || recordingLimit))) return;
    void command.run(async signal => {
      rememberIntent(body);
      try {
        const value = await submitResearchAttempt(projectId, experimentId, body, { signal });
        verify(value.projectId === projectId && value.experimentId === experimentId && value.submissionId === body.submissionId);
        return value;
      } catch (error) {
        // The host writes the durable job before indexing it. Even a typed 503
        // StorageUnavailable can arrive after the worker accepted this submission.
        if (!signal.aborted && error instanceof ApiError && error.status >= 400 && error.status < 500 && error.status !== 408) rememberIntent();
        throw error;
      }
    }, value => {
      rememberIntent();
      list.refresh();
      change({ attemptId: value.attemptId, evidenceId: null, timestamp: null });
    });
  }
  const historical = experiment.status === "Historical";
  const retryLimit = readOnly ? "Managing strategies requires permission." : archived ? "The project or strategy is archived."
    : list.error || receipt.error ? "Resolve the attempt read errors before retrying."
    : list.loading || receipt.loading ? "Checking for an existing attempt…"
    : active || otherActive ? "Wait for the active attempt to finish." : uncertain?.kind === "RecordBacktest" ? recordingLimit : undefined;
  const canStart = !readOnly && !archived && !otherActive && !uncertain && !active && !receipt.loading && !list.loading && !receipt.error && !list.error;
  return <section className="strategy-surface space-y-3 p-4 text-sm" aria-label="Experiment results">
    <h3>{historical ? "Historical configuration" : "Configured experiment"} · {experimentId}</h3>
    <p>Revision {short(experiment.definitionRevision)} · {experiment.universe.join(", ")} · Created <Stamp value={experiment.createdAt} /></p>
    <details><summary>Effective parameters and assumptions</summary>
      <Facts items={Object.entries(experiment.parameters)} /><Assumptions value={experiment.assumptions} />
    </details>
    {list.error && <Failure error={list.error} retry={list.refresh} />}
    {otherActive && <Link className="strategy-link" to={href({ attemptId: otherActive.attemptId })}>Inspect active attempt {short(otherActive.attemptId)}</Link>}
    {list.data && list.data.length > 0 && <Select aria-label="Research attempt" value={selected} onChange={event => change({ attemptId: event.target.value, evidenceId: null, timestamp: null })}>
      {list.data.map(item => <option key={item.attemptId} value={item.attemptId}>
        {short(item.attemptId)} · {words(item.kind)} · {formatCompactTimestamp(item.submittedAt)}
      </option>)}
    </Select>}
    {receipt.error && <Failure error={receipt.error} retry={receipt.refresh} />}
    {(receipt.loading || list.loading) && <p role="status">Reading attempt…</p>}
    {row && <><div className="strategy-toolbar" role="status">
      <State value={row.status} /> {row.kind} · {row.attemptId}
      {active && (row.cancelRequestedAt ? "Cancellation requested" : row.progress ? words(row.progress) : "Progress unknown")}
      {!readOnly && active && !row.cancelRequestedAt && <Button size="sm" variant="outline" busy={command.pending}
        onClick={() => void command.run(signal => cancelResearchAttempt(projectId, experimentId, row.attemptId, { signal }), receipt.refresh)}>Request cancellation</Button>}
    </div>
      {row.failure && <p role="alert">{row.failure}</p>}
      {!active && !row.resultId && <p>No result was committed.</p>}
    </>}
    {!row && !selected && list.data && <p>No attempts recorded.</p>}
    {command.error && <Failure error={command.error} />}
    {uncertain && !command.pending && <div><p>The host may have received this submission. Check the same request before starting another.</p>
      {retryLimit && <p>{retryLimit}</p>}
      <Button busy={command.pending} disabled={!!retryLimit} disabledReason={retryLimit} onClick={() => submit(uncertain)}>Retry same submission</Button></div>}
    {archived && <p>New attempts require an active project and a saved strategy. Existing results remain available.</p>}
    {canStart && <div className="strategy-toolbar">
      <Button busy={command.pending} onClick={() => submit({ submissionId: crypto.randomUUID(), kind: historical ? "Reproduce" : "Backtest" })}>
        {historical ? "Reproduce source evidence" : "Run experiment"}</Button>
      {!historical && !recordingLimit &&
        <Button variant="outline" busy={command.pending} onClick={() => submit({ submissionId: crypto.randomUUID(), kind: "RecordBacktest" })}>Run and record evidence</Button>}
      {row?.status === "Completed" && row.kind !== "Reproduce" && !historical &&
        <Button variant="outline" busy={command.pending} onClick={() => submit({ submissionId: crypto.randomUUID(), kind: "Reproduce", sourceAttemptId: row.attemptId })}>Check reproduction</Button>}
    </div>}
    {canStart && !historical && <p className="text-xs text-muted-foreground">Run experiment saves a project result. {recordingLimit ?? "Run and record evidence also adds the new backtest to Builder history."}</p>}
    {!active && !list.loading && !list.error && !receipt.loading && !receipt.error && <Lineage key={selected} experiment={experiment} attempt={row} result={attempts.result} />}
    {row?.evidenceId && <Link className="strategy-link" to={href({ workspace: "history", evidenceId: row.evidenceId })}>Open output evidence</Link>}
  </section>;
}

function Lineage({ experiment, attempt, result }: { experiment: ResearchExperiment; attempt?: ResearchAttempt; result: AttemptData["result"] }) {
  const { params, href } = useWorkspaceNavigation();
  const { projectId, experimentId } = experiment;
  const lineage = useRecord(experimentId, async signal => {
    const item = await getResearchLineage(projectId, experimentId, attempt?.attemptId, { signal });
    verify(item.projectId === projectId && item.experimentId === experimentId && item.definitionId === experiment.definitionId &&
      item.definitionRevision === experiment.definitionRevision && item.attemptId === (attempt?.attemptId ?? null) &&
      item.resultId === (attempt?.resultId ?? null));
    return item;
  });
  const link = lineage.data;
  const value = result.data;
  return <>
    {result.loading && <p role="status">Reading retained result…</p>}
    {result.error && <Failure error={result.error} retry={result.refresh} />}
    {value && <>
      <h3>Result · {value.resultId}</h3>
      <Metrics result={value.backtest} currency={experiment.currency} />
      <p>Observed dataset · {words(value.dataset.status)} · Data through <Stamp value={value.dataReceivedThroughUtc} /></p>
      <Findings items={resultFindings(value)} />
      <ObservedInputs result={value} />
    </>}
    {lineage.error && <Failure error={lineage.error} retry={lineage.refresh} />}
    {link && <>
      <h3>Research lineage</h3>
      <Facts items={[
        ["Research artifact", link.researchArtifactId], ["Source attempt", link.sourceAttemptId ?? "None"],
        ["Source evidence", link.sourceEvidenceId ? <Link className="strategy-link" to={href({ workspace: "history", evidenceId: link.sourceEvidenceId })}>{link.sourceEvidenceId}</Link> : "None"],
        ["Source publication", link.sourcePublishedRunId ? <Link className="strategy-link" to={runPath(params, link.sourcePublishedRunId)}>{link.sourcePublishedRunId}</Link> : "None"],
        ["Output evidence", link.evidenceId ?? "None"], ["Reproduction", words(link.reproduction)],
        ["Output publication", link.publishedRunId ? <Link className="strategy-link" to={runPath(params, link.publishedRunId)}>{link.publishedRunId}</Link> : "None"],
        ["Original data", words(link.originalDataset.status)], ["Current data", words(link.currentDataset.status)],
        ["Executable artifact", link.executableArtifactId ?? "No executable artifact"]
      ]} />
      <Findings items={[...link.limitations, ...link.currentDataset.findings]} />
    </>}
  </>;
}
