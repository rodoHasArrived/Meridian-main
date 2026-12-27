import type {
  CorporateAction,
  CorporateActionCaseScope,
  CorporateActionCaseStatus,
  CorporateActionSourceProposalState,
} from "./workstation-7";

export interface CorporateActionInboxAcceptRequest {
  proposalId: string;
  expectedVersion: number;
  idempotencyKey: string;
  scope: CorporateActionCaseScope;
}

export interface CorporateActionAudit {
  auditId: string;
  securityId: string;
  corporateActionId: string;
  eventType: string;
  sourceSystem: string;
  actor: string;
  recordedAtUtc: string;
  sourceRecordId: string | null;
  reason: string | null;
  correlationId: string | null;
}

export interface CorporateActionRestatementEvidenceLink {
  evidenceId: string;
  label: string;
  route: string | null;
  source: string;
  capturedAtUtc?: string | null;
}

export interface CorporateActionRestatementChangedLine {
  lineKey: string;
  previousValue: string;
  currentValue: string;
  evidenceLinks?: CorporateActionRestatementEvidenceLink[] | null;
}

export interface CorporateActionRestatementCandidate {
  reportId: string;
  priorVersionReportId: string;
  periodLabel: string;
  summary: string;
  changedLines: CorporateActionRestatementChangedLine[];
}

export interface CorporateActionRestatementResult {
  restatementRequired: boolean;
  candidates: CorporateActionRestatementCandidate[];
  evaluationStatus?: "Evaluated" | "PendingPeriodValidation" | string;
}

export interface CorporateActionConflictCandidate {
  source: string;
  value: unknown;
  evidenceReference?: string | null;
}

export interface CorporateActionConflict {
  conflictId: string;
  caseId: string;
  field: string;
  description: string;
  candidates: CorporateActionConflictCandidate[];
  state: "Open" | "Resolved" | "Waived" | string;
  resolution?: string | null;
  caseVersion: number;
  recordedBy: string;
  recordedAtUtc: string;
  resolvedBy?: string | null;
  resolvedAtUtc?: string | null;
  resolutionEvidenceReference?: string | null;
  resolutionEvidenceHash?: string | null;
}

export interface CorporateActionInboxAcceptResult {
  corporateAction: CorporateAction;
  audit: CorporateActionAudit;
  restatement?: CorporateActionRestatementResult | null;
  proposal?: {
    proposalId: string;
    state: CorporateActionSourceProposalState;
    version: number;
  } | null;
  case?: {
    caseId: string;
    proposalId: string;
    corporateActionId: string;
    securityId: string;
    scope: CorporateActionCaseScope;
    state: CorporateActionCaseStatus;
    version: number;
    assignedTo?: string | null;
  } | null;
  initialTransition?: {
    transitionId: string;
    caseId: string;
    fromState?: string | null;
    toState: CorporateActionCaseStatus;
    expectedVersion: number;
    resultingVersion: number;
    actor: string;
    reason: string;
    idempotencyKey: string;
    occurredAtUtc: string;
    correlationId?: string | null;
  } | null;
  sourceConflict?: CorporateActionConflict | null;
  replayed?: boolean;
}

/** One lot held the day before an ex-date. A null cost is unknown, never zero. */
export interface CorporateActionImpactLot {
  ledgerBookId: string;
  bookName: string;
  taxLotRecordId: string;
  lotId: string;
  holdingDate: string;
  side: string;
  openQuantity: number;
  quantityBasis: string | null;
  costBasis: number | null;
  currency: string;
}

export interface CorporateActionImpactJournal {
  journalEntryId: string;
  ledgerBookId: string;
  bookName: string;
  periodId: string;
  periodLabel: string | null;
  periodStatus: string | null;
  accountingDate: string;
  description: string;
  totalDebits: number;
  currency: string;
  link: string;
  linkReason: string;
}

export interface CorporateActionImpactIssue {
  code: string;
  message: string;
  ledgerBookId?: string | null;
}

/** What a source proposal could affect. `isReadComplete` means every read succeeded, not that the list covers every effect. */
export interface CorporateActionImpactPreview {
  proposalId: string;
  proposalVersion: number;
  securityId: string;
  isCorrection: boolean;
  proposedAction: CorporateAction;
  supersededAction: CorporateAction | null;
  holdingDates: string[];
  journalsFrom: string | null;
  searchedBookCount: number;
  lots: CorporateActionImpactLot[];
  /** Different lots; a lot held on two dates has two rows. */
  lotCount: number;
  lotRowCount: number;
  journals: CorporateActionImpactJournal[];
  journalCount: number;
  isReadComplete: boolean;
  issues: CorporateActionImpactIssue[];
  generatedAtUtc: string;
}
