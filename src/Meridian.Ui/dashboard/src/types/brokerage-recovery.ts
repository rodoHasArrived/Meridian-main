export interface TradingBrokerageRecoveryPortfolio {
  cash: number | null;
  buyingPower: number | null;
  portfolioValue: number | null;
  currency: string | null;
  positionCount: number;
  observedAt: string | null;
  expiresAt?: string | null;
  lastAttemptedAt: string | null;
  lastSuccessfulAt: string | null;
  isComplete: boolean;
  isFresh: boolean;
  isConsistent: boolean;
  warnings: string[];
}

export interface TradingBrokerageRecoveryRun {
  runId: string;
  strategyId: string;
  status: string;
  detail: string;
}

/**
 * A retained order whose broker outcome is not established. Quantities are the last state the
 * host fully processed; the broker may have filled or cancelled more.
 */
export interface TradingBrokerageOrderAwaitingEvidence {
  orderId: string;
  brokerOrderId: string | null;
  symbol: string;
  side: string;
  quantity: number;
  filledQuantity: number;
  unconfirmedQuantity: number;
  lastKnownStatus: string;
  uncertainty: "SubmissionOutcome" | "CancelOutcome" | "AmendmentOutcome" | "WorkingOrderUnverified" | "TerminalOutcomeUnverified" | (string & {});
  detail: string;
  strategyId: string | null;
  runId: string | null;
  createdAt: string;
  lastUpdatedAt: string | null;
}

export interface TradingBrokerageRecovery {
  fundAccountId: string | null;
  providerId: string | null;
  externalAccountId: string | null;
  status: "Ready" | "Blocked";
  detail: string;
  portfolio: TradingBrokerageRecoveryPortfolio | null;
  affectedRuns: TradingBrokerageRecoveryRun[];
  blockingReasons: string[];
  /** Null or absent when the order book could not be read: unknown, not none. */
  ordersAwaitingBrokerEvidence?: TradingBrokerageOrderAwaitingEvidence[] | null;
}
