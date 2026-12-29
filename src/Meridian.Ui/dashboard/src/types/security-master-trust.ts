export interface SecurityMasterTrustSnapshotEconomicDefinition {
  version: number;
  assetClass: string;
  currency: string;
}

/** The fields the browser reads from `SecurityMasterTrustPostureDto`. */
export interface SecurityMasterTrustPosture {
  tone: "Unknown" | "Blocked" | "Review" | "Trusted" | string;
  trustScore: number;
  summary: string;
  openConflictCount: number;
}

export type SecurityValidationSeverity = "Info" | "Warning" | "Error" | "Critical";

/** Mirrors `SecurityValidationIssueDto`: one reason, the fields it concerns and what to do about it. */
export interface SecurityValidationIssue {
  severity: SecurityValidationSeverity | string;
  code: string;
  title: string;
  message: string;
  affectedFields: string[];
  suggestedAction: string;
}

/** Mirrors `SecurityValidationReportDto`. The verdict and counts are the server's. */
export interface SecurityValidationReport {
  evaluatedAtUtc: string;
  hasBlockingIssues: boolean;
  criticalIssueCount: number;
  errorIssueCount: number;
  issues: SecurityValidationIssue[];
}
