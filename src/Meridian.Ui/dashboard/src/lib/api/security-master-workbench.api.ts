/**
 * Client functions for the Security Master Passport Workbench governed-write surface (Phase 4 UI slice 1).
 *
 * Thin wrappers over the shared dashboard fetch helpers so aborts, headers, and backend problem-detail
 * handling stay aligned with the rest of the workstation. Identity is server-derived: the acting
 * principal (and, on approve, the reviewer) is resolved from the session and overwrites the body, so
 * these request inputs deliberately omit `actor`/`reviewer`-on-approve. The path `securityId` is
 * authoritative, so it is passed as an argument rather than trusted from the body.
 */

import { apiGetJson, apiPostJson } from "@/lib/api";
import { isApiError } from "@/lib/api-errors";
import { postJsonDocument } from "@/lib/api/http-client";
import { stringifyExactJson } from "@/lib/exact-json";
import type { SecurityValidationIssue } from "@/types/security-master-trust";
import {
  securityMasterWorkbenchApproveEndpoint,
  securityMasterWorkbenchCorrectionWindowEndpoint,
  securityMasterWorkbenchCreateEndpoint,
  securityMasterWorkbenchDiscardEndpoint,
  securityMasterWorkbenchFieldEndpoint,
  securityMasterWorkbenchPendingRevisionsEndpoint,
  securityMasterWorkbenchHistoricalIdentifierWindowEndpoint,
  securityMasterWorkbenchPublishEndpoint,
  securityMasterWorkbenchResolveConflictEndpoint,
  securityMasterWorkbenchSubmitEndpoint
} from "@/lib/workstation-endpoints";

export type SecurityMasterRevisionState = "Draft" | "Submitted" | "Approved" | "Published" | "Rejected";

/** One governed revision awaiting action, across securities (review inbox). */
export interface SecurityMasterPendingRevision {
  revisionId: string;
  securityId: string;
  state: SecurityMasterRevisionState;
  actor: string;
  createdAt: string;
  updatedAt: string;
  fieldPath: string | null;
  fieldValue: string | null;
  justification: string | null;
  fundProfileId: string | null;
  baseVersion: number | null;
  ageHours: number;
  /** Set on a review D3 "Use B" draft: the conflict it adopts a candidate for (open until it publishes). */
  conflictId?: string | null;
  /** The source whose value a "Use B" draft adopts. */
  conflictCandidateSource?: string | null;
  /** Readable summary of a creation or identity proposal. The original document remains in fieldValue. */
  proposedSummary?: string | null;
  /** When the change takes effect, as the drafter stated it. */
  effectiveFrom?: string | null;
  /** The approval workflow the revision was submitted to; absent on a draft. */
  workflowId?: string | null;
  draftedBy?: string | null;
  /** The impact receipt retained with the approval, which publication must reuse. */
  impactReceiptId?: string | null;
}

/** The period an approved correction would govern (ADR-034). */
export interface SecurityCorrectionWindow {
  securityId: string;
  revisionId: string;
  fieldPath: string | null;
  governsFrom: string;
  /** When the value stops applying; null when no recorded change ends it. */
  governsUntil: string | null;
  endedByVersion: number | null;
  approvedValue: string | null;
  valueAfterEnd: string | null;
  /** Other terms that take their latest value from the effective date too. */
  otherTermsRestated: string[];
}

/** Withdraws an abandoned Draft or gate-rejected Submitted revision. `actor` is server-derived. */
export interface DiscardSecurityMasterRevisionInput {
  revisionId: string;
  reason?: string | null;
}

export interface SecurityMasterChangeHistoryItem {
  changeId: string;
  streamVersion: number;
  eventType: string;
  changedAtUtc: string;
  effectiveAtUtc: string | null;
  actor: string;
  origin: string;
  sourceSystem: string;
  sourceRecordId: string | null;
  reason: string | null;
  summary: string;
  changedFields: string[];
  changedFieldsSummary: string;
  /** ADR-034 valid time: instant the event's full state applies from; absent for non-economic entries. */
  validFromUtc?: string | null;
  /** Exclusive end of the governed period as known now; absent when open-ended or never governing. */
  validToUtc?: string | null;
  /** Later same-valid-from recording that replaced this event for its whole period (a correction). */
  supersededByStreamVersion?: number | null;
  /** False when the event changed only identifiers or display data and so governs no period. */
  assertsTerms?: boolean | null;
}

export interface SecurityMasterEditResult {
  /** Dedicated approval workflow assigned on submission. */
  workflowId?: string | null;
  securityId: string;
  revisionId: string;
  newVersion: number;
  state: SecurityMasterRevisionState;
  changeEntry: SecurityMasterChangeHistoryItem;
}

export interface SecurityMasterConflictResolution {
  conflictId: string;
  policyWinnerSource: string;
  chosenWinnerSource: string;
  isPolicyDeviation: boolean;
  reason: string;
  newVersion: number;
  /** Set when choosing a non-current value staged a governed draft instead of resolving immediately. */
  pendingRevisionId?: string | null;
}

export interface RestatementCandidate {
  reportId: string;
  priorVersionReportId: string;
  periodLabel: string;
  summary: string;
  changedLines: unknown[];
}

/** What publishing an approved revision did to the canonical (golden) record. */
export type SecurityMasterCanonicalMergeOutcomeKind =
  | "NotApplicable"
  | "OverlayOnly"
  | "AlreadyCanonical"
  | "Merged";

export interface SecurityMasterCanonicalMergeOutcome {
  outcome: SecurityMasterCanonicalMergeOutcomeKind;
  detail: string;
  canonicalVersion: number | null;
}

export interface SecurityMasterPublishResult {
  securityId: string;
  revisionId: string;
  newVersion: number;
  /** A missing decision is unknown, even when the candidate list is empty. */
  restatementRequired?: boolean | null;
  restatementCandidates: RestatementCandidate[];
  invalidatedProjections: string[];
  /** Null when no publish handler reported a canonical-merge outcome. */
  canonicalMerge?: SecurityMasterCanonicalMergeOutcome | null;
}

/** Effective-dated edit to a single passport field. `actor` is server-derived and not supplied here. */
export interface UpdateSecurityFieldInput {
  expectedVersion: number;
  fieldPath: string;
  newValue: string | null;
  effectiveFrom: string;
  justification: string;
  sourceRecordId?: string | null;
  fundProfileId?: string | null;
  correlationId?: string | null;
}

/**
 * Proposes a historical identifier window: an identifier the security carried before it was ingested.
 * Imports stamp identifier validity with the ingest time, so history before that date is staged as a
 * governed Draft that an independent reviewer approves. `actor` is server-derived (the caller is the
 * recorded proposer and cannot review or approve the window). Dates are ISO-8601 instants.
 */
export interface ProposeHistoricalIdentifierWindowInput {
  expectedVersion: number;
  kind: string;
  value: string;
  provider?: string | null;
  validFrom: string;
  validTo?: string | null;
  evidenceReference: string;
  justification: string;
  fundProfileId?: string | null;
}

/** Operator resolution of a source conflict. A deviation from the policy winner must be acknowledged. */
export interface ResolveSourceConflictInput {
  conflictId: string;
  expectedVersion: number;
  chosenWinnerSource: string;
  reason: string;
  acknowledgePolicyDeviation?: boolean;
  fundProfileId?: string | null;
  correlationId?: string | null;
}

/** Submit a draft into the governed approval gate. `workflowId` is required by the endpoint. */
export interface SubmitSecurityMasterRevisionInput {
  revisionId: string;
  note?: string | null;
  fundProfileId?: string | null;
  workflowId: string;
  expectedWorkflowVersion: number;
  reviewer: string;
  reportPackId?: string | null;
}

/** Approve a submitted revision. `actor`/`reviewer` are server-derived (the caller is the reviewer). */
export interface ApproveSecurityMasterRevisionInput {
  revisionId: string;
  workflowId: string;
  expectedWorkflowVersion: number;
  rationale: string;
  reportPackId: string;
  correlationId?: string | null;
  impactReceiptId?: string | null;
  /** The correction's end date as shown to the operator; required when a later change ends it. */
  acknowledgedGovernsUntil?: string | null;
}

/** Publish an approved revision. `actor` is server-derived. */
export interface PublishSecurityMasterRevisionInput {
  revisionId: string;
  correlationId?: string | null;
  impactReceiptId?: string | null;
  /** The correction's end date as shown to the operator; required when a later change ends it. */
  acknowledgedGovernsUntil?: string | null;
}

/** One identifier of a security to create. */
export interface SecurityCreationIdentifierInput {
  kind: string;
  value: string;
  isPrimary: boolean;
  validFrom: string;
  provider?: string | null;
}

/**
 * The create request a governed creation draft applies (review Priority 3). Common and asset-specific
 * terms are plain JSON documents, as the create route takes them.
 */
export interface SecurityCreationInput {
  securityId?: string | null;
  assetClass: string;
  commonTerms: Record<string, unknown>;
  assetSpecificTerms: Record<string, unknown>;
  identifiers: SecurityCreationIdentifierInput[];
  effectiveFrom: string;
  sourceSystem: string;
  updatedBy: string;
  sourceRecordId?: string | null;
  reason?: string | null;
}

/** Stage a new security as a governed creation draft. `actor` is server-derived. */
export interface ProposeSecurityCreationInput {
  security: SecurityCreationInput;
  evidenceReference?: string | null;
  justification: string;
  fundProfileId?: string | null;
}

/**
 * Stages a new security as a governed creation draft (`POST /api/security-master/workbench/create`). The
 * server validates the terms as the create would; the draft then follows submit → approve → publish.
 */
export function proposeSecurityCreation(
  input: ProposeSecurityCreationInput,
  signal?: AbortSignal
): Promise<SecurityMasterEditResult> {
  // The server binds the proposer from the session; an empty actor keeps the body well-formed.
  return postJsonDocument<SecurityMasterEditResult>(securityMasterWorkbenchCreateEndpoint(), stringifyExactJson({ ...input, actor: "" }), { signal });
}

/** The structured reasons a creation was refused, or none when the failure carried only a message. */
export function readSecurityCreationIssues(error: unknown): SecurityValidationIssue[] {
  if (!isApiError(error) || !error.responseBody) return [];
  try {
    const body = JSON.parse(error.responseBody) as { issues?: unknown };
    return Array.isArray(body.issues) ? body.issues.filter(isValidationIssue) : [];
  } catch {
    return [];
  }
}

function isValidationIssue(value: unknown): value is SecurityValidationIssue {
  const issue = value as Partial<SecurityValidationIssue> | null;
  return typeof issue === "object" && issue !== null
    && typeof issue.code === "string" && typeof issue.message === "string" && Array.isArray(issue.affectedFields);
}

export function updateSecurityField(
  securityId: string,
  input: UpdateSecurityFieldInput,
  signal?: AbortSignal
): Promise<SecurityMasterEditResult> {
  return apiPostJson<SecurityMasterEditResult>(securityMasterWorkbenchFieldEndpoint(securityId), input, { signal });
}

export function proposeHistoricalIdentifierWindow(
  securityId: string,
  input: ProposeHistoricalIdentifierWindowInput,
  signal?: AbortSignal
): Promise<SecurityMasterEditResult> {
  return apiPostJson<SecurityMasterEditResult>(
    securityMasterWorkbenchHistoricalIdentifierWindowEndpoint(securityId),
    input,
    { signal }
  );
}

export function resolveSourceConflict(
  securityId: string,
  input: ResolveSourceConflictInput,
  signal?: AbortSignal
): Promise<SecurityMasterConflictResolution> {
  return apiPostJson<SecurityMasterConflictResolution>(
    securityMasterWorkbenchResolveConflictEndpoint(securityId),
    input,
    { signal }
  );
}

export function submitSecurityMasterRevision(
  securityId: string,
  input: SubmitSecurityMasterRevisionInput,
  signal?: AbortSignal
): Promise<SecurityMasterEditResult> {
  return apiPostJson<SecurityMasterEditResult>(securityMasterWorkbenchSubmitEndpoint(securityId), input, { signal });
}

export function approveSecurityMasterRevision(
  securityId: string,
  input: ApproveSecurityMasterRevisionInput,
  signal?: AbortSignal
): Promise<SecurityMasterEditResult> {
  return apiPostJson<SecurityMasterEditResult>(securityMasterWorkbenchApproveEndpoint(securityId), input, { signal });
}

export function publishSecurityMasterRevision(
  securityId: string,
  input: PublishSecurityMasterRevisionInput,
  signal?: AbortSignal
): Promise<SecurityMasterPublishResult> {
  return apiPostJson<SecurityMasterPublishResult>(securityMasterWorkbenchPublishEndpoint(securityId), input,
    { signal, requireCompleteResponse: true });
}

/** How long the proposed correction would govern; read before approval and again before publication. */
export function getSecurityCorrectionWindow(
  securityId: string,
  revisionId: string,
  signal?: AbortSignal
): Promise<SecurityCorrectionWindow> {
  return apiGetJson<SecurityCorrectionWindow>(securityMasterWorkbenchCorrectionWindowEndpoint(securityId, revisionId), { signal });
}

/**
 * A classified governed-write failure, so the editor can render the right recovery affordance:
 * a stale-version reload banner, a workflow prompt, or a generic validation message.
 */
export type WorkbenchWriteError =
  | { kind: "version-conflict"; currentVersion: number | null }
  | { kind: "revision-state-conflict"; message: string | null }
  | { kind: "field-already-staged"; stagedBy: string | null; revisionId: string | null; message: string | null }
  | { kind: "impact-review"; code: string; message: string | null }
  | { kind: "workflow-required" }
  | { kind: "unprocessable"; message: string | null }
  | { kind: "forbidden" }
  | { kind: "unauthorized" }
  | { kind: "unknown"; message: string };

interface WorkbenchErrorBody {
  error?: unknown;
  title?: unknown;
  detail?: unknown;
  currentVersion?: unknown;
  message?: unknown;
  stagedBy?: unknown;
  revisionId?: unknown;
}

function parseErrorBody(responseBody: string | null): WorkbenchErrorBody {
  if (!responseBody) {
    return {};
  }
  try {
    const parsed = JSON.parse(responseBody) as unknown;
    return typeof parsed === "object" && parsed !== null ? (parsed as WorkbenchErrorBody) : {};
  } catch {
    return {};
  }
}

/**
 * Lists revisions awaiting action, oldest first (default: Submitted and Approved): across every security,
 * or only `securityId`'s when given.
 */
export function listPendingSecurityMasterRevisions(
  states: readonly SecurityMasterRevisionState[] = ["Submitted", "Approved"],
  signal?: AbortSignal,
  securityId?: string | null
): Promise<SecurityMasterPendingRevision[]> {
  return apiGetJson<SecurityMasterPendingRevision[]>(securityMasterWorkbenchPendingRevisionsEndpoint(states, securityId), { signal });
}

/** Discards a revision so its staged overlay value no longer blocks the security's other edits. */
export function discardSecurityMasterRevision(
  securityId: string,
  input: DiscardSecurityMasterRevisionInput,
  signal?: AbortSignal
): Promise<SecurityMasterEditResult> {
  return apiPostJson<SecurityMasterEditResult>(securityMasterWorkbenchDiscardEndpoint(securityId), input, { signal });
}

/**
 * Maps a thrown {@link ApiError} from a workbench write to a discriminated recovery hint. Non-API errors
 * (network/abort) classify as `unknown` so callers always have a message to surface.
 */
export function classifyWorkbenchWriteError(error: unknown): WorkbenchWriteError {
  if (!isApiError(error)) {
    return { kind: "unknown", message: error instanceof Error ? error.message : "The request could not be completed." };
  }

  const body = parseErrorBody(error.responseBody);
  const code = typeof body.error === "string" ? body.error : typeof body.title === "string" ? body.title : null;
  const message = typeof body.message === "string" ? body.message : typeof body.detail === "string" ? body.detail : error.detail;
  if (code?.startsWith("Impact")) return { kind: "impact-review", code, message };

  switch (error.status) {
    case 401:
      return { kind: "unauthorized" };
    case 403:
      return { kind: "forbidden" };
    case 409:
      if (code === "field-already-staged") {
        return {
          kind: "field-already-staged",
          stagedBy: typeof body.stagedBy === "string" ? body.stagedBy : null,
          revisionId: typeof body.revisionId === "string" ? body.revisionId : null,
          message
        };
      }
      if (code === "version-conflict") {
        return {
          kind: "version-conflict",
          currentVersion: typeof body.currentVersion === "number" ? body.currentVersion : null
        };
      }
      return { kind: "revision-state-conflict", message };
    case 422:
      if (code === "workflow-required") {
        return { kind: "workflow-required" };
      }
      return { kind: "unprocessable", message };
    default:
      return { kind: "unknown", message: error.detail ?? `Request failed (${error.status}).` };
  }
}
