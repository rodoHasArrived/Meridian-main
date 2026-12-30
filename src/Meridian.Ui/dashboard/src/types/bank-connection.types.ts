/** One bank login linked through Plaid, as GET /api/plaid/items returns it. The host blanks tokens, cursors and raw errors. */
export interface BankConnectionItem {
  itemId: string;
  institutionName: string;
  /** The host may send the name or its number. */
  status: string | number;
  statusName?: string;
  mappingPending?: boolean;
  linkedAt: string;
  /** When transactions last arrived in full; null when no sync has finished. */
  lastSyncedAt: string | null;
  /** The latest transaction sync has not finished: it failed, was held, or is still running. */
  transactionsSyncIncomplete: boolean;
  /** When the bank's consent ends, once the bank has stated it. Null means it was not stated. */
  consentExpiresAt: string | null;
}

/** One account on a linked bank login. `mask` is the bank's own last digits. */
export interface BankConnectionAccount {
  itemId: string;
  plaidAccountId: string;
  name: string;
  mask: string | null;
}
