/**
 * Personal saved worklists over the operator inbox (`/api/workstation/operator/worklists`).
 * A worklist only narrows the inbox the operator's permissions already admit; it never changes,
 * assigns or resolves a work item and never widens account scope.
 */
import type { OperatorWorkItem, OperatorWorkItemTone } from "./workstation-1";

export type OperatorWorklistSort = "Priority" | "Newest" | "Oldest";

export interface OperatorWorklistCriteria {
  kinds?: string[] | null;
  minimumTone?: OperatorWorkItemTone | null;
  workspaces?: string[] | null;
  textContains?: string | null;
  maxAgeHours?: number | null;
  sort?: OperatorWorklistSort | string | null;
}

export type OperatorWorklistCompatibilityOutcome = "KindRetired" | "FieldNotRecognized" | string;

export interface OperatorWorklistCompatibilityNotice {
  field: string;
  value: string;
  outcome: OperatorWorklistCompatibilityOutcome;
  detail: string;
}

export interface OperatorWorklist {
  worklistId: string;
  name: string;
  description: string | null;
  criteria: OperatorWorklistCriteria;
  revision: number;
  schemaVersion: number;
  isBuiltIn: boolean;
  createdAt: string | null;
  updatedAt: string | null;
  compatibility: OperatorWorklistCompatibilityNotice[];
}

export interface OperatorWorklistOptions {
  kinds: string[];
  tones: OperatorWorkItemTone[];
  sorts: OperatorWorklistSort[];
  maxWorklists: number;
  maxAgeHoursLimit: number;
  maxTextLength: number;
  authority: string;
}

export interface OperatorWorklistCatalog {
  worklists: OperatorWorklist[];
  options: OperatorWorklistOptions;
}

export interface OperatorWorklistSaveRequest {
  name: string;
  description?: string | null;
  criteria: OperatorWorklistCriteria;
  expectedRevision?: number | null;
}

export interface OperatorWorklistCriterionEffect {
  criterion: string;
  description: string;
  excludedCount: number;
}

export interface OperatorWorklistResult {
  worklistId: string | null;
  name: string | null;
  revision: number | null;
  asOf: string;
  items: OperatorWorkItem[];
  visibleInboxCount: number;
  matchedCount: number;
  criteria: OperatorWorklistCriterionEffect[];
  compatibility: OperatorWorklistCompatibilityNotice[];
  authority: string;
}

export interface OperatorWorklistProblem {
  code: string;
  message: string;
  currentRevision?: number | null;
}
