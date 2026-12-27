// Wire types for the signed-in operator's investigations (Meridian.Contracts.Workstation.InvestigationDtos).
// Investigations are personal working state: routes, labels, notes and the version each recognised
// record had when its page was added. They are never financial records, approvals or shared state.

export interface InvestigationRecordReference {
  recordType: "Instrument" | "ReconciliationCase" | "ReportRun" | string;
  recordId: string;
}

export interface InvestigationPage {
  route: string;
  label: string;
  addedAt: string;
  record?: InvestigationRecordReference | null;
  fingerprint?: string | null;
}

export interface HostInvestigation {
  investigationId: string;
  question: string;
  notes: string;
  revision: number;
  createdAt: string;
  updatedAt: string;
  pages: InvestigationPage[];
}

export type InvestigationPageFreshnessStatus = "Unchanged" | "Changed" | "NoLongerAvailable" | "NotCheckable" | "Unavailable";

export interface InvestigationPageFreshness {
  route: string;
  status: InvestigationPageFreshnessStatus | string;
  detail: string;
  capturedFingerprint: string | null;
  currentFingerprint: string | null;
}

export interface InvestigationFreshness {
  investigationId: string;
  revision: number;
  checkedAt: string;
  pages: InvestigationPageFreshness[];
}

export interface InvestigationProblem {
  code: string;
  message: string;
  currentRevision?: number | null;
}
