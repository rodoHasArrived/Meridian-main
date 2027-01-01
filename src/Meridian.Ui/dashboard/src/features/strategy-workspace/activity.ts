import { getExperimentResult, listResearchAttempts } from "@/lib/api/research-projects.api";
import type { ResearchAttempt, ResearchExperiment } from "@/types";
import { experimentPatch } from "./navigation";
import { newest } from "./catalog";
import { resultFindings } from "./findings";
import type { Row } from "./library-model";
import { pages, verify } from "./resource";

export interface Activity {
  experiment: ResearchExperiment;
  latest: ResearchAttempt;
  backtest?: ResearchAttempt;
}

// The host's per-experiment index is newest first. Stop as soon as the latest
// committed backtest is known, even if the first receipt is queued or failed.
export async function activity(experiment: ResearchExperiment, signal: AbortSignal): Promise<Activity | undefined> {
  const { projectId, experimentId } = experiment;
  const committed = (row: ResearchAttempt) => row.status === "Completed" && !!row.resultId && row.kind !== "Reproduce";
  const rows = await pages(offset => listResearchAttempts(projectId, experimentId, { offset, limit: 20 }, { signal }), signal, committed);
  verify(rows.every(item => item.projectId === projectId && item.experimentId === experimentId));
  const latest = rows[0];
  return latest && { experiment, latest, backtest: rows.find(committed) };
}

function completed(row: ResearchAttempt) {
  return row.completedAt ?? row.submittedAt;
}

export function latestActivity(row: Row, receipts: Activity[]): { row: Row; selected?: ResearchAttempt; selectedLink?: Row["review"] } {
  const matches = receipts.filter(item => item.experiment.definitionId === row.strategyId);
  const current = matches.filter(item => item.experiment.definitionRevision === row.revision);
  const attempts = matches.flatMap(item => item.backtest ?? []);
  const dates = matches.flatMap(({ latest }) => [latest.submittedAt, latest.completedAt, latest.startedAt,
    latest.cancelRequestedAt, latest.interruptionNoticedAt].flatMap(stamp => stamp ?? []));
  const last = newest(attempts, completed)[0];
  const newer = last && (!row.backtest || Date.parse(completed(last)) > Date.parse(row.backtest));
  const backtest = newer ? completed(last) : row.backtest;
  const updated = newest([row.activity, ...dates].filter(Boolean), value => value)[0] ?? "";
  const latest = newest(current.map(item => item.latest), item => item.submittedAt)[0];
  const selected = newest(current.flatMap(item => item.backtest ?? []), completed)[0];
  const blockers = [row.blockers, latest?.failure].filter(Boolean).join(" · ");
  function selection(attempt: ResearchAttempt) {
    const found = matches.find(item => item.experiment.experimentId === attempt.experimentId && item.experiment.projectId === attempt.projectId);
    return found && { ...experimentPatch(found.experiment), attemptId: attempt.attemptId, workspace: "experiments" };
  }
  const result = newer ? selection(last) : row.result;
  const review = latest?.failure ? selection(latest) : undefined;
  return { row: { ...row, result, review, activity: updated, backtest, blockers }, selected, selectedLink: selected && selection(selected) };
}

// Only a matching committed result can supply the observed data cutoff. Assumptions
// describe what was requested. Dataset verification time is a separate fact.
export async function retainedResult(attempt: ResearchAttempt, signal: AbortSignal) {
  const { projectId, experimentId, attemptId } = attempt;
  const value = await getExperimentResult(projectId, experimentId, attemptId, { signal });
  verify(value.experimentId === experimentId && value.attemptId === attemptId && value.resultId === attempt.resultId);
  return value;
}

export async function observed(attempt: ResearchAttempt, signal: AbortSignal) {
  const value = await retainedResult(attempt, signal);
  return { freshness: value.dataReceivedThroughUtc ?? "Unknown", warnings: resultFindings(value) };
}
