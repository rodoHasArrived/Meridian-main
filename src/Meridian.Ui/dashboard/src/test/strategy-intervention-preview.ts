import type { StrategyInterventionPreview } from "@/types";

/** A stop preview for a paper run with one working order, one position and a blocking condition. */
export function buildStrategyInterventionPreview(overrides: Partial<StrategyInterventionPreview> = {}): StrategyInterventionPreview {
  return {
    strategyId: "mean-reversion-fx-01",
    action: "stop",
    observedAt: "2026-11-20T15:30:00Z",
    status: "Running",
    runId: "run-paper-7",
    runMode: "Paper",
    commandAccepted: true,
    commandRefusal: null,
    workingOrders: {
      state: "observed",
      count: 1,
      partiallyFilledCount: 1,
      withheldCount: 0,
      otherRunCount: 0,
      orders: [{
        orderId: "ord-1", symbol: "MSFT", side: "Buy", type: "Limit", quantity: 100, filledQuantity: 40, remainingQuantity: 60,
        limitPrice: 414.2, stopPrice: null, status: "PartiallyFilled", createdAt: "2026-11-20T15:00:00Z"
      }],
      detail: "1 open order(s) for this run."
    },
    positions: {
      state: "observed",
      count: 1,
      rowsWithheld: false,
      positions: [{ symbol: "AAPL", quantity: -25 }],
      detail: "The run's portfolio holds 1 open position(s)."
    },
    authorization: { state: "not-applicable", detail: "Live authorization applies only to a live run." },
    effects: [
      { code: "run-ends", applies: "will", text: "The run is closed to new orders and ends." },
      { code: "orders-not-cancelled", applies: "will-not", text: "Stopping does not cancel the 1 order(s) already sent for execution. Cancel them separately." },
      { code: "paper-completion-needs-no-working-orders", applies: "blocks", text: "A paper run is not recorded as completed while it has working orders. Cancel them first." }
    ],
    warnings: [],
    approvalQueue: {
      state: "observed-empty",
      count: 0,
      awaitingDecisionCount: 0,
      approvedNotSentCount: 0,
      beingSentCount: 0,
      withheldCount: 0,
      otherRunCount: 0,
      orders: [],
      detail: "The approval queue holds no order for this run."
    },
    ...overrides
  };
}
