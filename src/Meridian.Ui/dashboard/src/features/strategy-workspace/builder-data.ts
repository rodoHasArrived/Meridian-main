import { useEffect, useRef } from "react";
import { getStrategyBuilderDefinition, getStrategyBuilderEvidence, getStrategyBuilderResearch } from "@/lib/api/strategy-builder.api";
import { getResearchProject } from "@/lib/api/research-projects.api";
import { ApiError } from "@/lib/api-errors";
import type { ResearchEdits } from "./edits";
import { useAttemptData } from "./attempt-data";
import { experiments, projects } from "./catalog";
import { authoritative, useRecord, verify } from "./resource";

export function useBuilderData(id: string, params: URLSearchParams, session: ResearchEdits) {
  const selectedProject = params.get("projectId");
  const selectedExperiment = params.get("experimentId");
  const selectedEvidence = params.get("evidenceId");
  const selectedAttempt = params.get("attemptId");
  const saved = useRecord(id, async signal => {
    try {
      const result = await getStrategyBuilderDefinition(id, authoritative(signal));
      verify(result.definitionId === id);
      return result;
    } catch (error) {
      // Deleting the editor definition does not delete retained research. Only a
      // confirmed absence plus the matching research file can open that archive.
      if (error instanceof ApiError && error.status === 404) return null;
      throw error;
    }
  });
  const research = useRecord(id, async signal => {
    const file = await getStrategyBuilderResearch(id, undefined, authoritative(signal));
    verify(file.definitionId === id && file.evidence.every(entry => entry.record.definitionId === id));
    return file;
  });
  const linked = useRecord(id, async signal => (await projects(signal)).filter(p => p.definitionIds.includes(id)));
  const project = selectedProject ? linked.data?.find(p => p.projectId === selectedProject) : linked.data?.[0];
  const configurations = useRecord(project?.projectId ?? null, async signal =>
    (await experiments(project!.projectId, signal)).filter(row => row.definitionId === id));
  const experiment = configurations.data?.find(row => row.experimentId === selectedExperiment);
  const hypothesis = useRecord(experiment ? JSON.stringify([experiment.projectId, experiment.projectRevision]) : null,
    async signal => {
      const snapshot = await getResearchProject(experiment!.projectId, { revision: experiment!.projectRevision, signal });
      verify(snapshot.projectId === experiment!.projectId && snapshot.revision === experiment!.projectRevision && snapshot.definitionIds.includes(id));
      return snapshot;
    });
  const file = research.data;
  const retired = saved.data === null && !!file && file.currentRevision == null;
  const revisions = [...new Set([
    ...(saved.data ? [saved.data.revision] : []),
    ...file?.evidence.map(e => e.record.definitionRevision) ?? [],
    ...configurations.data?.map(e => e.definitionRevision) ?? [],
    ...file?.thesisHistory.flatMap(e => e.definitionRevision ?? []) ?? []
  ])];
  const revision = params.get("revision") ?? experiment?.definitionRevision ?? revisions[0];
  const entries = file?.evidence.filter(e => e.record.definitionRevision === revision) ?? [];
  const preferred = selectedEvidence ?? experiment?.sourceEvidenceId;
  const entry = preferred ? entries.find(e => e.record.evidenceId === preferred) : entries.find(e => e.record.backtest) ?? entries[0];
  const evidenceId = entry?.record.evidenceId;
  const evidence = useRecord(evidenceId ? JSON.stringify([id, revision, evidenceId]) : null, async signal => {
    const record = await getStrategyBuilderEvidence(id, evidenceId!, authoritative(signal));
    verify(record.definitionId === id && record.definitionRevision === revision && record.evidenceId === evidenceId);
    return record;
  });
  const current = !!saved.data && revision === saved.data.revision;
  const attempts = useAttemptData(experiment, selectedAttempt, session);
  // A RecordBacktest receipt can arrive after the definition's evidence list. Keep the
  // refresh guard above the sections that unmount while a linked record is being read.
  const completion = attempts.receipt.data;
  const checked = useRef<string | null>(null);
  const refreshResearch = research.refresh;
  useEffect(() => {
    if (!file || completion?.status !== "Completed" || !completion.evidenceId) return;
    if (file.evidence.some(item => item.record.evidenceId === completion.evidenceId)) return;
    if (checked.current === completion.attemptId) return;
    checked.current = completion.attemptId;
    refreshResearch();
  }, [completion, file, refreshResearch]);
  // Never show the interactive current editor under a pending or refused historical ID.
  const required = [saved, ...selectedProject ? [linked] : [], ...selectedExperiment ? [configurations] : [],
    ...selectedEvidence || saved.data === null ? [research] : []];
  if (!current && revision && !revisions.includes(revision)) required.push(research, linked, configurations);
  const failed = required.find(read => read.error);
  const waiting = required.some(read => read.loading);
  const invalid = waiting || failed ? null
    : saved.data === null && !retired ? "Record not found in this workspace."
    : selectedProject && !project ? "Project not found for this definition."
    : selectedExperiment && (!selectedProject || !experiment || experiment.definitionRevision !== revision)
      ? "Experiment not found for this project and revision."
    : selectedAttempt && !selectedExperiment ? "Select an experiment before opening an attempt."
    : selectedEvidence && !entry ? "Evidence not found for this revision."
    : !revision || !revisions.includes(revision) ? "Revision not found in the saved definition, retained evidence or selected project." : null;
  const thesis = file?.thesisHistory.slice().reverse().find(item => item.definitionRevision === revision)?.thesis;
  return {
    id, saved, research, linked, project, configurations, experiment, hypothesis, entries, entry, evidence,
    revisions, revision, current, retired, failed, waiting, invalid, attempts, thesis,
    definition: current ? saved.data?.definition : evidence.data?.definition
  };
}
export type BuilderData = ReturnType<typeof useBuilderData>;
