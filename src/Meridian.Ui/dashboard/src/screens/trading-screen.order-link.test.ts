import { act, renderHook } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { buildTradingBlotterViewModel, useTradingBlotterViewModel } from "@/screens/trading-screen.view-model";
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

/** The row behind the shared detail pane, where Cancel acts. */
const shownRow = (blotter: ReturnType<typeof useTradingBlotterViewModel>) =>
  blotter.selectedExecutionKind === "fill" ? blotter.selectedFillRowId : blotter.selectedOrderRowId;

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
    expect(blotter.executionEmptyText).toBe("The linked order is not listed among open orders or recent fills.");
  });

  it("follows the operator's own selection after the link was opened", () => {
    expect(buildTradingBlotterViewModel({ data, requestedOrderId: "linked", selectedOrderId: "first-0" }).selectedOrderRowId).toBe("first-0");
  });

  const renderLinked = (requestedOrderId: string | null) => renderHook(
    (props: { data: TradingWorkspaceResponse; requestedOrderId: string | null }) => useTradingBlotterViewModel(props.data, null, props.requestedOrderId),
    { initialProps: { data, requestedOrderId } }
  );

  it.each([null, "first"])("opens a new link over an order picked earlier (earlier link: %s)", (earlier) => {
    const { result, rerender } = renderLinked(earlier);
    act(() => result.current.selectOrder("first-0"));
    expect(shownRow(result.current)).toBe("first-0");
    rerender({ data, requestedOrderId: "linked" });
    expect(result.current.selectedOrderRowId).toBe("linked-1");
    expect(shownRow(result.current)).toBe("linked-1");
  });

  it("opens a new link over a fill picked earlier", () => {
    const { result, rerender } = renderLinked(null);
    act(() => result.current.selectFill("fill-older"));
    expect(result.current.selectedExecutionKind).toBe("fill");
    rerender({ data, requestedOrderId: "linked" });
    expect(result.current.selectedExecutionKind).toBe("order");
    expect(shownRow(result.current)).toBe("linked-1");
  });

  it("returns to the link, never another order, when the picked order leaves the list", () => {
    const { result, rerender } = renderLinked("linked");
    act(() => result.current.selectFill("fill-older"));
    act(() => result.current.selectOrder("first-0"));
    rerender({ data: { ...data, openOrders: [order("other"), order("linked")] } as unknown as TradingWorkspaceResponse, requestedOrderId: "linked" });
    expect(shownRow(result.current)).toBe("linked-1");
    act(() => result.current.selectOrder("other-0"));
    rerender({ data: { ...data, openOrders: [order("third")] } as unknown as TradingWorkspaceResponse, requestedOrderId: "linked" });
    expect(result.current.selectedExecution).toBeNull();
  });
});
