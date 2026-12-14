// Amendment and renewal workflow (ADR-036). Mirrors Meridian.Contracts.Ledger.IntercompanyAmendmentDtos.
export interface AgreementFieldChange { field: string; before?: string | null; after?: string | null }
export interface AgreementProposalChanges { agreementId: string; proposalId: string; baseAgreementVersion?: number | null; changes: AgreementFieldChange[] }
export type ProfileRepinOutcome = "Drafted" | "AlreadyPinned" | "Skipped";
export interface ProfileRepinResult {
  agreementId: string; agreementVersion: number; payloadHash: string; effectiveFrom: string; effectiveTo?: string | null;
  profiles: { arrangementId: string; arrangementReference: string; templateKind: string; outcome: ProfileRepinOutcome; detail?: string | null;
    revisionId?: string | null; version?: number | null; previousAgreementVersion?: number | null }[];
}
export type ObligationHorizonStatus = "Proposed" | "Active" | "Rejected" | "Superseded";
export interface ObligationHorizonSetting {
  settingId: string; tenantId: string; companyId?: string | null; expiryHorizonDays: number; version: number; status: ObligationHorizonStatus;
  activeFrom?: string | null; events: { eventId: string; requestId: string; action: string; actor: string; recordedAt: string; reason?: string | null }[];
}
export interface ObligationHorizon { expiryHorizonDays: number; settingId?: string | null; version?: number | null; settings: ObligationHorizonSetting[] }
