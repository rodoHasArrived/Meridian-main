import { describe, expect, it } from "vitest";
import { buildTradingBlotterViewModel } from "@/screens/trading-screen.view-model";
import type { TradingWorkspaceResponse } from "@/types";

const order = (orderId: string) => ({
  orderId, symbol: "QQQ", side: "Buy", type: "Limit", quantity: "10", limitPrice: "1.00", status: "Accepted", submittedAt: "14:00:00 UTC"
});
const fill = (orderId: string) => ({
  fillId: `fill-${orderId}`, orderId, symbol: "QQQ", side: "Buy", quantity: "10", price: "1.00", venue: "—", timestamp: "14:00:00 UTC"
});
const data = {
  metrics: [], positions: [], positionsAvailable: true, ordersAvailable: true,
  openOrders: [order("first"), order("linked")], fills: [fill("older"), fill("done")],
  brokerage: { account: "PAPER-1", provider: "Example", environment: "paper", connection: "Connected", lastHeartbeat: "now", orderIngress: "", fillFeed: "", notes: "" }
} as unknown as TradingWorkspaceResponse;

describe("orderId link", () => {
  it("opens the linked open order instead of the first one", () => {
    const blotter = buildTradingBlotterViewModel({ data, requestedOrderId: "linked" });
    expect(blotter.selectedOrderRowId).toBe("linked-1");
    expect(blotter.selectedExecutionKind).toBe("order");
  });

  it("opens the fill when the linked order has completed", () => {
    const blotter = buildTradingBlotterViewModel({ data, requestedOrderId: "done" });
    expect(blotter.selectedFillRowId).toBe("fill-done");
    expect(blotter.selectedExecutionKind).toBe("fill");
  });

  it("selects nothing when the linked order is not listed, so Cancel never targets another order", () => {
    const blotter = buildTradingBlotterViewModel({ data, requestedOrderId: "gone" });
    expect(blotter).toMatchObject({ selectedOrder: null, selectedFill: null, selectedOrderRowId: null });
  });

  it("follows the operator's own selection after the link was opened", () => {
    expect(buildTradingBlotterViewModel({ data, requestedOrderId: "linked", selectedOrderId: "first-0" }).selectedOrderRowId).toBe("first-0");
  });
});
