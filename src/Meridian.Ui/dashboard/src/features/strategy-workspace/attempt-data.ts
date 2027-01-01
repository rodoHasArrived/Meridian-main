import { useEffect, useSyncExternalStore } from "react";
import type { ResearchEdits } from "./edits";
import { getResearchAttempt, listResearchAttempts } from "@/lib/api/research-projects.api";
import type { ResearchAttempt, ResearchExperiment, ResearchSubmission } from "@/types";
import { newest } from "./catalog";
import { retainedResult } from "./activity";
import { pages, useRecord, verify } from "./resource";

export const inProgress = (row?: ResearchAttempt) => row?.status === "Queued" || row?.status === "Running";

// Share a single identity-checked receipt and result between the overview, inspector,
// monitor and experiment panel. Never substitute a definition backtest for this result.
export function useAttemptData(experiment: ResearchExperiment | undefined, requested: string | null, session: ResearchEdits) {
  const { experimentId = "", projectId = "" } = experiment ?? {};
  const key = experiment ? JSON.stringify([projectId, experimentId]) : null;
  const list = useRecord(key, async signal => {
    const rows = await pages(offset => listResearchAttempts(projectId, experimentId, { offset, limit: 100 }, { signal }), signal);
    verify(rows.every(item => item.experimentId === experimentId && item.projectId === projectId));
    return newest(rows, item => item.submittedAt);
  });
  const selected = requested || list.data?.[0]?.attemptId;
  const receipt = useRecord(key && selected ? JSON.stringify([key, selected]) : null, async signal => {
    const row = await getResearchAttempt(projectId, experimentId, selected!, { signal });
    verify(row.projectId === projectId && row.experimentId === experimentId && row.attemptId === selected);
    return row;
  });
  const row = receipt.data;
  const active = inProgress(row);
  const otherActive = list.data?.find(item => item.attemptId !== selected && inProgress(item));
  const { refresh } = receipt;
  const refreshList = list.refresh;
  useEffect(() => {
    if (!active && !otherActive) return;
    const timer = window.setTimeout(() => {
      if (active) refresh();
      if (otherActive) refreshList();
    }, 2500);
    return () => window.clearTimeout(timer);
  }, [active, otherActive, selected, refresh, refreshList]);
  const result = useRecord(row?.status === "Completed" && row.resultId ? JSON.stringify([key, selected, row.resultId]) : null,
    signal => retainedResult(row!, signal));
  // A lost acknowledgement outlives a section or tool visit. Keep the complete
  // original request inside this operator's shell until the host identifies it.
  const pending = useSyncExternalStore(session.subscribe, () => key ? session.read().submissions[key] : undefined);
  const uncertain = pending && !list.data?.some(item => item.submissionId === pending.submissionId) ? pending : undefined;
  function rememberIntent(value?: ResearchSubmission) {
    if (key) session.submission(key, value);
  }
  return { selected, list, receipt, result, active, otherActive, uncertain, rememberIntent };
}

export type AttemptData = ReturnType<typeof useAttemptData>;
