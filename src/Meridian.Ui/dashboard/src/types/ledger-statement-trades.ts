import type { LedgerAccountOpeningAccount } from "./ledger-account-opening";

export type LedgerSaleMethod = "Fifo" | "Lifo" | "Hifo";

/** Purchases and sales that accepted statements show for one account and period. Amounts and quantities are exact plain decimal text. */
export interface LedgerStatementTrades {
  ledgerBookId: string;
  bookName: string;
  currency: string;
  accounts: LedgerAccountOpeningAccount[];
  accountId: string | null;
  periods: LedgerStatementTradesPeriod[];
  periodId: string | null;
  /** Null until an account is chosen. */
  review: LedgerStatementTradesReview | null;
  canPost: boolean;
}

export interface LedgerStatementTradesPeriod {
  periodId: string;
  label: string;
  startDate: string;
  endDate: string;
  open: boolean;
}

export interface LedgerStatementTradesReview {
  status: "Ready" | "Blocked" | "Complete";
  /** The account's own method can be one that statement trades cannot post by. */
  saleMethod: LedgerSaleMethod | "SpecificId" | "AverageCost";
  saleMethodFixed: boolean;
  trades: LedgerStatementTrade[];
  blockers: string[];
  notes: string[];
  selfAttested: boolean;
  attestation: string;
  reviewToken: string | null;
}

export interface LedgerStatementTrade {
  tradeId: string;
  tradeDate: string;
  settlementDate: string | null;
  status: "Ready" | "Blocked" | "Posted" | "MatchedToOrder" | "Excluded";
  side: "Buy" | "Sell";
  symbol: string;
  quantity: string;
  price: string | null;
  fees: string | null;
  netCash: string | null;
  cost: string | null;
  gain: string | null;
  lots: LedgerStatementTradeLot[];
  reason: string | null;
}

export interface LedgerStatementTradeLot {
  lotId: string;
  acquiredDate: string;
  quantity: string;
  cost: string;
}

export interface PostLedgerStatementTradesRequest {
  accountId: string;
  periodId: string;
  saleMethod: LedgerSaleMethod;
  reviewToken: string;
}
