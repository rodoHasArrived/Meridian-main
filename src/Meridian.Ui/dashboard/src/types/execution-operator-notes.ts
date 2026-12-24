// Wire types for operator remarks on the execution audit trail (Meridian.Contracts.Workstation.ExecutionOperatorNoteDtos).

export type BrokerNoteSource = "Phone" | "Portal";

/** What the operator was told by the broker. It is not broker evidence and settles nothing. */
export interface BrokerOutcomeNote {
  auditId: string;
  orderId: string;
  source: BrokerNoteSource | string;
  observedAt: string;
  text: string;
  actor: string;
  recordedAt: string;
}

export interface BrokerOutcomeNotes {
  accountId: string;
  asOf: string;
  hasMore: boolean;
  notes: BrokerOutcomeNote[];
}

export interface OperatorActionReason {
  auditId: string;
  actionId: string;
  actionAuditId: string;
  action: string;
  reason: string;
  actor: string;
  recordedAt: string;
}
