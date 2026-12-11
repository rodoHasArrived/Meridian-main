/** Retained term values are text; decimal tokens must never pass through JavaScript Number. */
export type SecurityInstrumentTermState = "Present" | "Missing" | "Null" | "Invalid" | "Ambiguous";

export interface SecurityInstrumentTermField {
  path: string;
  key: string;
  label: string;
  group: string;
  declaredType: string | null;
  jsonType: string;
  state: SecurityInstrumentTermState;
  isDeclared: boolean;
  required: boolean;
  role: string | null;
  valueText: string | null;
  rawJson: string | null;
  unit: string | null;
  unitStatus: "Explicit" | "Unspecified" | "NotApplicable";
  unitPath: string | null;
  validationMessage: string | null;
  children: SecurityInstrumentTermField[];
}

export interface SecurityInstrumentTerms {
  securityId: string;
  assetClass: string;
  currency: string;
  version: number;
  effectiveFrom: string | null;
  effectiveTo: string | null;
  retrievedAtUtc: string;
  status: "Ready" | "ReviewRequired" | "Unsupported";
  fingerprint: string;
  termsFormat: string;
  assetClassTermsVersion: number;
  schema: {
    assetClass: string;
    writeVersion: number;
    readVersion: number;
    lotUnit: string | null;
    cashFlowBehavior: string | null;
    profileId: string | null;
    profileVersion: number | null;
    profileStatus: string | null;
  };
  source: {
    status: "Matched" | "Unavailable" | "VersionMismatch";
    summary: string;
    provenanceJson: string | null;
  };
  commonTermsJson: string | null;
  assetSpecificTermsJson: string | null;
  fields: SecurityInstrumentTermField[];
  diagnostics: string[];
}

export type SecurityMasterDeclaredExerciseStatus = "Resolved" | "Blocked";

export interface SecurityMasterScheduleBlocker {
  code: string;
  reason: string;
}

/**
 * Typed outcome of a record's declared call and put schedule. Absent for a record that declares
 * no schedule; `blockers` is empty when the schedule resolved.
 */
export interface SecurityMasterDeclaredExerciseOutcome {
  status: SecurityMasterDeclaredExerciseStatus;
  asOf: string;
  securityVersion: number | null;
  windowCount: number;
  blockers: SecurityMasterScheduleBlocker[];
  diagnostics: string[];
}

export interface SecurityMasterScheduleSummary {
  supportsCashflowSchedule: boolean;
  supportsFactorHistory: boolean;
  hasEconomicScheduleTerms: boolean;
  currentFactor: number | null;
  currentFactorDate: string | null;
  nextLifecycleDate: string | null;
  sourceSummary: string;
  summary: string;
  declaredExercise?: SecurityMasterDeclaredExerciseOutcome | null;
}

export interface SecurityMasterScheduleEvent {
  eventId: string;
  eventType: string;
  effectiveDate: string;
  payDate: string | null;
  accrualStartDate: string | null;
  accrualEndDate: string | null;
  expectedAmount: number | null;
  actualAmount: number | null;
  varianceAmount: number | null;
  factorStart: number | null;
  factorEnd: number | null;
  currency: string;
  postingStatus: string;
  sourceSystem: string;
  sourceRecordId: string | null;
  sourceAsOfUtc: string | null;
  sourceUpdatedBy: string | null;
  sourceReason: string | null;
  isDerivedFromEconomicTerms: boolean;
  isCurrentProjection: boolean;
}

export interface SecurityMasterFactorPoint {
  pointId: string;
  effectiveDate: string;
  factor: number;
  previousFactor: number | null;
  sourceSystem: string;
  sourceRecordId: string | null;
  sourceAsOfUtc: string | null;
  sourceUpdatedBy: string | null;
  sourceReason: string | null;
  isCurrentFactor: boolean;
}

export interface SecurityMasterScheduleProvenance {
  provenanceId: string;
  category: string;
  summary: string;
  effectiveDate: string | null;
  sourceSystem: string;
  sourceRecordId: string | null;
  sourceAsOfUtc: string | null;
  sourceUpdatedBy: string | null;
  sourceReason: string | null;
  streamVersion: number | null;
  eventType: string | null;
}
