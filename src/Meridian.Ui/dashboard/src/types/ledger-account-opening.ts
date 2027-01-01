/** Server-owned opening of one account in a ledger book. Amounts and quantities are exact plain decimal text. */
export interface LedgerAccountOpening {
  ledgerBookId: string;
  bookName: string;
  currency: string;
  accounts: LedgerAccountOpeningAccount[];
  accountId: string | null;
  statementDate: string | null;
  lotFileId: string | null;
  statementDates: string[];
  lotFiles: LedgerAccountOpeningLotFile[];
  /** The recent listing was truncated or a retained header could not be read. */
  lotFileListIncomplete?: boolean;
  /** Null until an account with an accepted statement is chosen. */
  review: LedgerAccountOpeningReview | null;
  canPost: boolean;
}

export interface LedgerAccountOpeningAccount {
  accountId: string;
  displayName: string;
  institution: string | null;
}

export interface LedgerAccountOpeningLotFile {
  lotFileId: string;
  fileName: string;
  externalAccount: string | null;
  stagedAtUtc: string;
  stagedBy: string;
}

export interface LedgerAccountOpeningReview {
  status: "Ready" | "Blocked" | "Posted";
  openingDate: string;
  cash: string | null;
  securitiesCost: string;
  total: string | null;
  positions: LedgerAccountOpeningPosition[];
  lots: LedgerAccountOpeningLot[];
  blockers: string[];
  notes: string[];
  selfAttested: boolean;
  attestation: string;
  reviewToken: string | null;
  posted?: LedgerAccountOpeningPosted | null;
}

export interface LedgerAccountOpeningPosition {
  symbol: string;
  name: string | null;
  /** Null in a posted receipt or when a statement does not list the holding. */
  statementQuantity: string | null;
  /** Null when no lot is stated for the holding. */
  lotQuantity: string | null;
  cost: string | null;
  lots: number;
  /** In a receipt this denotes original acceptance. The journals cannot supply a fresh comparison. */
  matches: boolean;
}

export interface LedgerAccountOpeningLot {
  symbol: string;
  lotId: string;
  acquiredDate: string;
  holdingPeriodStart: string;
  quantity: string;
  cost: string;
  /** Acquisition journal in the posting period. Older responses and previews omit it. */
  journalEntryId?: string | null;
}

export interface LedgerAccountOpeningPosted {
  journalEntryId: string;
  periodId: string;
  postedAtUtc: string;
  postedBy: string | null;
  journals: number;
}

export interface PostLedgerAccountOpeningRequest {
  accountId: string;
  statementDate: string;
  lotFileId: string | null;
  reviewToken: string;
}
