import { useSyncExternalStore } from "react";
import type { ResearchSubmission } from "@/types";
import type { ProjectDraft } from "./projects";

export interface ConfigurationDraft {
  cash: string;
  fees: { maxParticipationRate: string; slippageBasisPoints: string; commissionPerShare: string; commissionMinimum: string };
  overrides: Record<string, string>;
}

interface Edits {
  submissions: Record<string, ResearchSubmission | undefined>;
  projects: Record<string, ProjectDraft | undefined>;
  configurations: Record<string, ConfigurationDraft | undefined>;
}

// Lives on the operator's shell and is replaced on a change of scope. No private
// project text or uncommitted parameter overrides enter history or browser storage.
export function createResearchEdits(scope: string) {
  const listeners = new Set<() => void>();
  let edits: Edits = { projects: {}, configurations: {}, submissions: {} };
  function update<K extends keyof Edits>(group: K, key: string, value?: Edits[K][string]) {
    const next = { ...edits[group] };
    if (value) next[key] = value;
    else delete next[key];
    edits = { ...edits, [group]: next };
    listeners.forEach(notify => notify());
  }
  return {
    scope,
    read: () => edits,
    subscribe(notify: () => void) {
      listeners.add(notify);
      return () => { listeners.delete(notify); };
    },
    submission: (key: string, request?: ResearchSubmission) => update("submissions", key, request),
    project: (key: string, draft?: ProjectDraft) => update("projects", key, draft),
    configuration: (key: string, draft?: ConfigurationDraft) => update("configurations", key, draft)
  };
}

export type ResearchEdits = ReturnType<typeof createResearchEdits>;

export function useResearchEdits(session: ResearchEdits, id: string, projectId?: string, revision?: string) {
  const snapshot = useSyncExternalStore(session.subscribe, session.read);
  const projectKey = JSON.stringify([id, projectId]);
  const configurationKey = JSON.stringify([id, projectId, revision]);
  return {
    projectKey,
    draft: snapshot.projects[projectKey],
    configuration: snapshot.configurations[configurationKey],
    edit: (draft?: ProjectDraft) => session.project(projectKey, draft),
    configure: (draft?: ConfigurationDraft) => session.configuration(configurationKey, draft)
  };
}
