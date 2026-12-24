import type { IntercompanyConfirmationParty } from "./intercompany-confirmations";

/** Intercompany settlement of a confirmed balance (ADR-039). Amounts arrive as exact decimal strings and are never recomputed here. */
export type IntercompanySettlementStatus = "Proposed" | "ApprovedByPartyOne" | "ApprovedByPartyTwo" | "Approved" | "Rejected" | "Cancelled";
export type IntercompanySettlementAction = "Propose" | "Approve" | "Reject" | "Cancel";

export interface IntercompanySettlementSide {
  entityId: string; ledgerBookId: string; role: "Receivable" | "Payable"; confirmedSignedBalance: string;
  confirmedSideDigest: string; offsetAccountNodeId: string | null;
}

export interface IntercompanySettlementInstruction {
  instructionId: string; tenantId: string; companyId: string | null; accountingArrangementId: string; intercompanyAgreementId: string;
  confirmationId: string; confirmationVersion: number; confirmationBalanceDigest: string; asOf: string; settlementDate: string;
  currency: string; amount: string; confirmedAmount: string; partyOne: IntercompanySettlementSide; partyTwo: IntercompanySettlementSide;
  version: number; status: IntercompanySettlementStatus; nettingRunId?: string | null;
  partyOneCompanyId?: string | null; partyTwoCompanyId?: string | null;
  events: { eventId: string; requestId: string; action: IntercompanySettlementAction; party: IntercompanyConfirmationParty | null; actor: string; recordedAt: string; reason: string | null }[];
}

/** Drafts prepared for the sides the caller holds, and each side not drafted with the reason. Nothing is posted. */
export interface IntercompanySettlementDraftResult {
  instructionId: string; skipped: string[];
  drafts: { party: IntercompanyConfirmationParty; ledgerBookId: string; journalEntryId: string; alreadyRetained: boolean }[];
}

export interface IntercompanySettlementActionResult { instruction: IntercompanySettlementInstruction; drafts: IntercompanySettlementDraftResult | null }
