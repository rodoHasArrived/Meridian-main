export type LedgerBookOperationMode = "SeparateReviewers" | "SinglePerson";

export interface LedgerBookOperationDeclaration {
  ledgerBookId: string;
  sequence: number;
  mode: LedgerBookOperationMode;
  declaredBy: string;
  reason: string;
  recordedAtUtc: string;
}

/** Who may approve one book's work, and every change of that setting, newest first. */
export interface LedgerBookOperation {
  ledgerBookId: string;
  mode: LedgerBookOperationMode;
  sequence: number;
  canChange: boolean;
  history: LedgerBookOperationDeclaration[];
}

export interface ChangeLedgerBookOperationRequest {
  mode: LedgerBookOperationMode;
  expectedSequence: number;
  reason: string;
}
