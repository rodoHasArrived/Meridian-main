// Pure helpers for the operator worklist editor: draft <-> criteria, labels and client-side checks.
// The host repeats every check; these only let the editor explain a problem before saving.
import type { OperatorWorkItemTone } from "@/types/workstation-1";
import type { OperatorWorklist, OperatorWorklistCriteria, OperatorWorklistOptions, OperatorWorklistSaveRequest } from "@/types/operator-worklists";

export const DEFAULT_WORKLIST_ID = "builtin-needs-attention";
export const SELECTED_WORKLIST_STORAGE_KEY = "meridian.operatorWorklist.selected.v1";

export interface OperatorWorklistDraft {
  name: string;
  description: string;
  kinds: string[];
  minimumTone: OperatorWorkItemTone | "";
  workspaces: string;
  textContains: string;
  maxAgeHours: string;
  sort: string;
}

export function emptyDraft(): OperatorWorklistDraft {
  return { name: "", description: "", kinds: [], minimumTone: "", workspaces: "", textContains: "", maxAgeHours: "", sort: "Priority" };
}

/** Starts an editor from a definition; a copy gets a distinct name so it can be saved beside the original. */
export function draftFromWorklist(worklist: OperatorWorklist, asCopy: boolean): OperatorWorklistDraft {
  const criteria = worklist.criteria;
  return {
    name: asCopy ? `${worklist.name} (copy)` : worklist.name,
    description: worklist.description ?? "",
    kinds: [...(criteria.kinds ?? [])],
    minimumTone: criteria.minimumTone ?? "",
    workspaces: (criteria.workspaces ?? []).join(", "),
    textContains: criteria.textContains ?? "",
    maxAgeHours: criteria.maxAgeHours == null ? "" : String(criteria.maxAgeHours),
    sort: criteria.sort ?? "Priority"
  };
}

export function criteriaFromDraft(draft: OperatorWorklistDraft): OperatorWorklistCriteria {
  const maxAge = draft.maxAgeHours.trim();
  return {
    kinds: draft.kinds,
    minimumTone: draft.minimumTone === "" ? null : draft.minimumTone,
    workspaces: draft.workspaces.split(",").map((value) => value.trim()).filter(Boolean),
    textContains: draft.textContains.trim() || null,
    maxAgeHours: maxAge === "" ? null : Number(maxAge),
    sort: draft.sort
  };
}

export function saveRequestFromDraft(draft: OperatorWorklistDraft, expectedRevision: number | null): OperatorWorklistSaveRequest {
  return {
    name: draft.name.trim(),
    description: draft.description.trim() || null,
    criteria: criteriaFromDraft(draft),
    expectedRevision
  };
}

/** The first problem the host would refuse, in the host's terms, or null when the draft can be sent. */
export function validateDraft(draft: OperatorWorklistDraft, options: OperatorWorklistOptions | null, requireName: boolean): string | null {
  if (requireName && !draft.name.trim()) return "Name the worklist.";
  if (draft.name.trim().length > 80) return "Keep the name to 80 characters or fewer.";
  const maxAge = draft.maxAgeHours.trim();
  const limit = options?.maxAgeHoursLimit ?? 2160;
  if (maxAge !== "") {
    const hours = Number(maxAge);
    if (!Number.isInteger(hours) || hours < 1 || hours > limit) return `Maximum age must be a whole number of hours from 1 to ${limit}.`;
  }
  const textLimit = options?.maxTextLength ?? 100;
  if (draft.textContains.trim().length > textLimit) return `Keep the search text to ${textLimit} characters or fewer.`;
  return null;
}

/** "Reconciliation break" from "ReconciliationBreak". */
export function formatKind(kind: string): string {
  const spaced = kind.replace(/([a-z])([A-Z])/g, "$1 $2");
  return spaced.charAt(0) + spaced.slice(1).toLowerCase();
}

export function describeCriteria(criteria: OperatorWorklistCriteria): string {
  const parts: string[] = [];
  if (criteria.kinds?.length) parts.push(criteria.kinds.map(formatKind).join(", "));
  if (criteria.minimumTone) parts.push(`${criteria.minimumTone} or higher`);
  if (criteria.workspaces?.length) parts.push(`in ${criteria.workspaces.join(", ")}`);
  if (criteria.maxAgeHours) parts.push(`last ${criteria.maxAgeHours}h`);
  if (criteria.textContains) parts.push(`mentions "${criteria.textContains}"`);
  parts.push(`${(criteria.sort ?? "Priority").toLowerCase()} first`);
  return parts.join(" · ");
}

export function readSelectedWorklistId(): string {
  try {
    return window.localStorage.getItem(SELECTED_WORKLIST_STORAGE_KEY) || DEFAULT_WORKLIST_ID;
  } catch {
    return DEFAULT_WORKLIST_ID;
  }
}

export function rememberSelectedWorklistId(worklistId: string) {
  try {
    window.localStorage.setItem(SELECTED_WORKLIST_STORAGE_KEY, worklistId);
  } catch {
    // Remembering the last worklist is a convenience; the panel works without storage.
  }
}
