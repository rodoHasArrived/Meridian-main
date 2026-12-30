import { apiGetJson, apiPostJson } from "@/lib/api";
import { UI_API_ROUTES as routes } from "@/lib/ui-api-routes.generated";
import type { AccountingSystemImportDetail, ExternalGlMappingProfile, ExternalGlExportPackage } from "@/types";

export type ReviewScope = { providerId: string; fundProfileId: string; ledgerBookId: string };
export type ReviewPeriod = { periodId: string; label: string; startDate: string; endDate: string; status: string };
export type Selection = { periodId: string; importRevisionId?: string; openingImportRevisionId?: string; fetchProvider: boolean };

export type Revision = {
  kind: "Import" | "Mapping" | "Export"; revisionId: string; recordId: string; sequence: number;
  recordedAtUtc: string; status: string; connectionId?: string | null; contentHash?: string | null;
  actor?: string | null; periodStart?: string | null; periodEnd?: string | null;
};
export type RetainedEvidence = {
  revision: Revision; import?: AccountingSystemImportDetail | null; mapping?: ExternalGlMappingProfile | null;
  export?: ExternalGlExportPackage | null;
};
type GroupRequest = { externalAccountId: string; reportingPurpose: string };
type GroupDefinition = GroupRequest & {
  providerAccountType: string; meridianAccountType: string; balanceSign: string; currencyTreatment: string; members: string[];
};
export type ReviewPolicy = {
  groups?: GroupDefinition[] | null;
  policyId: string; chartRevisionId: string; connectionId: string; effectiveFrom: string; effectiveThrough: string;
  requiredForClose: boolean; profile: ExternalGlMappingProfile; currency: string; basis: string;
  preparedBy: string; certifiedBy?: string | null; approvalEvidence?: string | null; supersedesId?: string | null;
};
export type PolicyDraft = Pick<ReviewPolicy, "chartRevisionId" | "effectiveFrom" | "effectiveThrough" | "requiredForClose" | "supersedesId"> & {
  groups?: GroupRequest[];
  displayName: string; accounts: { meridianAccount: string; externalAccountId: string }[];
  dimensions: { profileId: string; displayName: string; providerId: string; meridianDimensions: Record<string, unknown>;
    externalDimensions: { externalGlDimensions: Record<string, string> } }[];
};

export type Bridge = { opening: string | null; debit: string; credit: string; closing: string; unexplained: string | null };
export type Variance = {
  group?: { definition: GroupDefinition; contributions: { meridianAccount: string; balance: Bridge | null }[] } | null;
  externalAccountId: string; externalAccountName: string; meridianAccounts: string[];
  meridian: Bridge; provider: Bridge; difference: Bridge; externalJournalIds: string[]; meridianJournalIds: string[];
  issues: string[]; firstObserved?: string | null; isMatched: boolean;
};
export type ReviewLine = { journalId: string; lineId: string; date: string; meridianAccount: string;
  externalAccountId: string | null; debit: string; credit: string; dimensions: Record<string, string> };
export type PeriodReview = {
  sourceReceipt?: Revision; openingReceipt?: Revision | null; accountingBasis?: string;
  selection: Selection; status: string; attempts: number; label: string; periodStart: string; periodEnd: string;
  policyId?: string | null; importRevisionId?: string | null; openingImportRevisionId?: string | null;
  ledgerRevision?: string | null; comparisonHash?: string | null; recovery?: string | null;
  comparison?: { currency: string; isReconciled: boolean; balanceBasis: string; issues: string[];
    accounts: Variance[]; ledgerActivity: ReviewLine[] } | null;
};
export type Run = { runId: string; requestId: string; requestedBy: string; createdAtUtc: string; status: string; periods: PeriodReview[] };
export type Verification = {
  importRevisionId: string; verifiedAtUtc: string; verifiedBy: string; status: string; trialBalanceReconciled: boolean;
  journals: { journalId: string; reference: string; status: string; providerJournalIds: string[]; expectedLines: number; observedLines: number }[];
};
export type Transfer = {
  packageId: string; periodId: string; runId: string; sourceRevisionId: string; currency: string; format: string;
  preparedBy: string; approvedBy?: string | null; status: string; debits: string; credits: string; fileHash: string;
  evidenceLinks: string[]; approvalReference?: string | null; verification?: Verification | null;
  documents: { journalId: string; reference: string; accountingDate: string; lines: ReviewLine[] }[];
};
export type ReviewWorkspace = {
  history: { total: number; revisions: Revision[]; offset: number; limit: number };
  periods: ReviewPeriod[]; policies: ReviewPolicy[]; transfers: Transfer[]; canCertify: boolean;
  runs: (Omit<Run, "periods"> & { total: number; completed: number; differences: number })[];
};

export function reviewApi(scope: ReviewScope) {
  function path(route: string, fields: Record<string, string> = {}) {
    return route + "?" + new URLSearchParams({ ...fields, ...scope }).toString();
  }
  const options = { allowDevelopmentFallback: false };
  return {
    workspace: (offset: number, signal: AbortSignal) =>
      apiGetJson<ReviewWorkspace>(path(routes.ExternalGlReviewWorkspace, { offset: String(offset) }), { ...options, signal }),
    revision: (revisionId: string, signal: AbortSignal) =>
      apiGetJson<RetainedEvidence>(path(routes.ExternalGlReviewRevision, { revisionId }), { ...options, signal }),
    run: (runId: string, signal: AbortSignal) => apiGetJson<Run>(path(routes.ExternalGlReviewRun, { runId }), { ...options, signal }),
    verificationHistory: (packageId: string, signal: AbortSignal) =>
      apiGetJson<Verification[]>(path(routes.ExternalGlReviewVerifications, { packageId }), { ...options, signal }),
    download: (packageId: string) => path(routes.ExternalGlReviewDownload, { packageId }),
    capture: (periodId: string) => apiPostJson<Revision>(path(routes.ExternalGlReviewCapture, { periodId }), undefined, options),
    draft: (draft: PolicyDraft) => apiPostJson<ReviewPolicy>(path(routes.ExternalGlReviewDraftPolicy), draft, options),
    certify: (policyId: string, approvalEvidence: string) =>
      apiPostJson<ReviewPolicy>(path(routes.ExternalGlReviewCertifyPolicy), { policyId, approvalEvidence }, options),
    start: (requestId: string, periods: Selection[]) =>
      apiPostJson<Run>(path(routes.ExternalGlReviewStart), { requestId, periods }, options),
    resume: (runId: string) => apiPostJson<Run>(path(routes.ExternalGlReviewResume, { runId }), undefined, options),
    prepare: (runId: string, periodId: string, journalIds: string[], evidenceLinks: string[]) =>
      apiPostJson<Transfer>(path(routes.ExternalGlReviewPrepareTransfer), { runId, periodId, journalIds, evidenceLinks }, options),
    approve: (packageId: string, expectedFileHash: string, approvalReference: string) =>
      apiPostJson<Transfer>(path(routes.ExternalGlReviewApproveTransfer), { packageId, expectedFileHash, approvalReference }, options),
    verify: (packageId: string, importRevisionId: string) =>
      apiPostJson<Transfer>(path(routes.ExternalGlReviewVerifyTransfer), { packageId, importRevisionId }, options)
  };
}
export type ReviewApi = ReturnType<typeof reviewApi>;
