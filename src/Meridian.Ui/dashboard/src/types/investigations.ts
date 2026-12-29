// Wire types for the signed-in operator's investigations (Meridian.Contracts.Workstation.InvestigationDtos).
// Investigations are personal working state: routes, labels, notes and the version each recognised
// record had when its page was added, and figures with the address they came from. They are never financial records, approvals or shared state.

import type { AmountPassportIdentity } from "./amount-passport";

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

/** One figure as the host read it when it was added. The amount is exact decimal text. */
export interface InvestigationFigure {
  figureId: string;
  label: string;
  source: AmountPassportIdentity;
  exactValue: string;
  currency: string;
  addedAt: string;
}

export interface HostInvestigation {
  investigationId: string;
  question: string;
  notes: string;
  revision: number;
  createdAt: string;
  updatedAt: string;
  pages: InvestigationPage[];
  /** Absent on hosts that do not keep figures. */
  figures?: InvestigationFigure[] | null;
}

export type InvestigationPageFreshnessStatus = "Unchanged" | "Changed" | "NoLongerAvailable" | "NotCheckable" | "Unavailable";

export interface InvestigationPageFreshness {
  route: string;
  status: InvestigationPageFreshnessStatus | string;
  detail: string;
  capturedFingerprint: string | null;
  currentFingerprint: string | null;
}

/** What a kept figure is now. The two amounts are compared only within one currency and scope. */
export interface InvestigationFigureFreshness {
  figureId: string;
  status: InvestigationPageFreshnessStatus | string;
  detail: string;
  capturedValue: string;
  currentValue: string | null;
  currency: string;
  currentSource: AmountPassportIdentity | null;
}

export interface InvestigationFreshness {
  investigationId: string;
  revision: number;
  checkedAt: string;
  pages: InvestigationPageFreshness[];
  figures?: InvestigationFigureFreshness[] | null;
}

export interface InvestigationProblem {
  code: string;
  message: string;
  currentRevision?: number | null;
}
