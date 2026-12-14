import type { AppShellOperatorFocusItem } from "@/app-shell.workflow-continuity-types";

export type OperatorFocusCandidateTone = "ready" | "review" | "blocked" | "pending";

export interface OperatorFocusCandidate extends AppShellOperatorFocusItem {
  sourcePriority: number;
  sourceIndex: number;
}

export function buildOperatorFocusCandidate(item: Omit<OperatorFocusCandidate, "ariaLabel">): OperatorFocusCandidate {
  return {
    ...item,
    ariaLabel: `${item.workspaceLabel}: ${item.label}. ${item.detail} ${item.actionLabel}.`
  };
}
