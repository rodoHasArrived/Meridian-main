// Provider usage-rights assessment returned by the analysis export (ExportUsageRightsAssessment in Meridian.Contracts).

/** One contributing provider's declared usage rights for an export's intended use. */
export interface ExportSourceUsageRights {
  sourceId: string;
  outcome: "entitled" | "assumed-internal" | "not-entitled" | "rights-not-established" | "unattributed" | string;
  permittedUses: string[] | null;
  declarationBasis: string;
  fileCount: number;
  blocking: boolean;
  detail: string;
}

/** Whether retained market data may leave Meridian for an intended use; operator declarations, not verified licences. */
export interface ExportUsageRightsAssessment {
  intendedUse: string;
  status: "permitted" | "permitted-with-assumptions" | "review-required" | string;
  isPermitted: boolean;
  sources: ExportSourceUsageRights[];
  summary: string;
  remediation: string | null;
  basis: string;
}
