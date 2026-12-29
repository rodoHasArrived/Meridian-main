import { act, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { buildOperatingScopeFromSearch, operatingScopeDimensionsForRoute } from "@/app-shell.operating-scope";
import { getTradingWorkspace } from "@/lib/api";
import {
  buildOrderPreview, buildOrderSubmitRequest, buildTradingBlotterViewModel, buildTradingConfirmDialogState,
  createTradingConfirmState, updateOrderTicketForm, useOrderTicketViewModel, useTradingConfirmViewModel, validateOrderTicketForm
} from "@/screens/trading-screen.view-model";
import { accountA, accountB, integrityPortfolio, partialCancellation } from "@/test/financial-integrity-fixtures";
import { ticketPreview } from "@/test/order-ticket";
import { installScenario } from "@/test/scenarios";

// All ticket checks and cancellation outcomes use local simulations.
describe("0.07 · Current-session orders opened from a historical deep link", () => {
  const route = "/trading/orders?symbol=ZZTEST&asOf=2026-04-28";
  const scope = buildOperatingScopeFromSearch(new URL(route, "https://example.invalid").search);
  const applied = operatingScopeDimensionsForRoute(route);

  it("retains both dimensions while the current blotter includes MSFT", async () => {
    installScenario("integrity.orders");
    const blotter = buildTradingBlotterViewModel({ data: await getTradingWorkspace() });
    expect(blotter.orderRows.map(row => row.symbol)).toContain("MSFT");
    expect(scope.queryParams.map(param => param.value)).toEqual(["ZZTEST", "2026-04-28"]);
  });

  it("does not label symbol or historical date as applied filters", () => {
    expect(applied.filter(key => key === "symbol" || key === "window")).toEqual([]);
  });
});

describe("0.11–0.12 · Reviewing a sell ticket", () => {
  const limit = { symbol: "AAPL", quantity: 10, side: "Sell", type: "Limit", limitPrice: 125 } as const;
  const preview = buildOrderPreview({ form: limit, risk: null, positions: [], positionsAvailable: false });

  it("requires a new trigger when changing a limit order to a stop market", () => {
    const stop = updateOrderTicketForm(limit, "type", "StopMarket");
    expect(stop.limitPrice).toBeNull();
    expect(validateOrderTicketForm(stop)).toMatch(/stop price/i);
    const priced = updateOrderTicketForm(stop, "stopPrice", "120.125");
    expect(buildOrderSubmitRequest(priced)).toEqual({
      symbol: "AAPL", side: "Sell", type: "StopMarket", quantity: 10, stopPrice: "120.125"
    });
  });

  it("does not assume an unknown position is flat", () => {
    expect(preview.effect).toBeNull();
    expect(preview.resultingSignedQuantity).toBeNull();
    expect(preview.notional).toBeNull();
    expect(preview.ariaSummary).toMatch(/impact is unavailable/i);
  });

  describe("Reviewing a server-checked Paper ticket", () => {
    afterEach(() => { vi.useRealTimers(); });

    it.each([
      { reason: "a reduction becomes a reversal", account: accountA, quantity: "5", projected: "-5", effect: "flip-to-short" },
      { reason: "the account changes with identical holdings", account: accountB, quantity: "20", projected: "10", effect: "reduce-long" }
    ])("invalidates acknowledgement when $reason", async ({ account, quantity, projected, effect }) => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date("2026-11-30T21:00:00Z"));
      const position = integrityPortfolio().positions[0];
      const sell = { symbol: "AAPL", side: "Sell", type: "Market", quantity: "10" } as const;
      const services = {
        submitOrder: vi.fn(),
        previewOrder: vi.fn()
          .mockResolvedValueOnce(ticketPreview({ ...sell, fundAccountId: accountA }, { currentQuantity: "20", projectedQuantity: "10" }))
          .mockResolvedValueOnce(ticketPreview({ ...sell, fundAccountId: account }, {
            currentQuantity: quantity, projectedQuantity: projected, revision: "review-v2"
          }))
      };
      const { result, rerender } = renderHook(({ quantity, account }) => useOrderTicketViewModel({
        services, positions: [{ ...position, quantity }], positionsAvailable: true, fundAccountId: account
      }), { initialProps: { quantity: "20", account: accountA } });
      act(() => {
        result.current.openTicket();
        result.current.updateField("symbol", "AAPL");
        result.current.updateField("side", "Sell");
        result.current.updateField("quantity", "10");
      });
      await act(async () => { await vi.advanceTimersByTimeAsync(300); });
      expect(result.current.preview.effect).toBe("reduce-long");
      act(() => result.current.setAcknowledged(true));
      expect(result.current.canSubmit).toBe(true);
      const staleSubmit = result.current.submitOrder;

      rerender({ quantity, account });
      expect(result.current.acknowledgement.checked).toBe(false);
      expect(result.current.canSubmit).toBe(false);
      expect(result.current.preview.effect).toBeNull();
      if (account !== accountA) {
        expect(result.current.controls.symbol.value).toBe("");
        expect(result.current.controls.quantity.value).toBe("");
        act(() => {
          result.current.openTicket();
          result.current.updateField("symbol", "AAPL");
          result.current.updateField("side", "Sell");
          result.current.updateField("quantity", "10");
        });
      }
      await act(async () => { await staleSubmit(); await vi.advanceTimersByTimeAsync(300); });
      expect(services.previewOrder).toHaveBeenCalledTimes(2);
      expect(result.current.preview.effect).toBe(effect);
      expect(result.current.acknowledgement.checked).toBe(false);
      expect(result.current.canSubmit).toBe(false);
      await act(async () => { await result.current.submitOrder(); });
      expect(services.submitOrder).not.toHaveBeenCalled();
    });
  });
});

describe("0.13 · Configured sweep with incomplete broker evidence", () => {
  const dialog = createTradingConfirmState({ kind: "cancel-all" });
  const preview = {
    scope: "ConfiguredOrderManager" as const, eligible: true, observedAt: "2026-11-30T20:59:59Z",
    scopeDescription: "All open orders, including other accounts and strategies. Table filters do not limit cancellation.",
    verificationLimit: "Broker-only orders may be missing.",
    openOrderCount: 12, orderIds: partialCancellation.stillWorking?.map(order => order.orderId)
  };
  const before = buildTradingConfirmDialogState({ ...dialog, cancelAllPreview: preview });
  const unverified = buildTradingConfirmDialogState({
    ...dialog, result: { ...partialCancellation, status: "Completed", stillWorking: [], brokerViewUnavailable: true }
  });

  it("does not promise a session-only sweep", () => {
    expect(before.description).toContain("including other accounts and strategies");
    expect(before.acknowledgement.description).toContain("all orders in the configured manager");
  });

  it("keeps every surviving order and reason in the dialog's recovery state", async () => {
    const services = {
      getCancelAllPreview: vi.fn().mockResolvedValue(preview),
      cancelAllOrders: vi.fn().mockResolvedValue(partialCancellation),
      cancelOrder: vi.fn(), closePosition: vi.fn(), pauseStrategy: vi.fn(), stopStrategy: vi.fn(),
      updateExecutionCircuitBreaker: vi.fn()
    };
    const { result } = renderHook(() => useTradingConfirmViewModel({ services, fundAccountId: accountA }));
    await act(async () => result.current.openConfirm({ kind: "cancel-all" }));
    act(() => result.current.setReviewAcknowledged(true));
    await act(() => result.current.executeConfirm());
    expect(result.current.state.result?.stillWorking).toHaveLength(12);
    expect(result.current.state.result).toMatchObject(partialCancellation);
    expect(result.current.resultPanel?.tone).toBe("warning");
  });

  it("withholds success when local completion lacks broker verification", () => {
    expect(unverified.resultPanel?.tone).not.toBe("success");
  });
});
