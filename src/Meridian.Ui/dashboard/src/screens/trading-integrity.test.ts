import { act, renderHook } from "@testing-library/react";
import { beforeAll, describe, expect, it, vi } from "vitest";
import { buildOperatingScopeFromSearch, operatingScopeDimensionsForRoute } from "@/app-shell.operating-scope";
import { getTradingWorkspace } from "@/lib/api";
import {
  buildOrderPreview, buildOrderSubmitRequest, buildTradingBlotterViewModel, buildTradingConfirmDialogState,
  createTradingConfirmState, updateOrderTicketForm, useOrderTicketViewModel, useTradingConfirmViewModel, validateOrderTicketForm
} from "@/screens/trading-screen.view-model";
import { accountA, accountB, integrityPortfolio, partialCancellation } from "@/test/financial-integrity-fixtures";
import { installScenario } from "@/test/scenarios";

// Task 0.01 expected failures cover existing defects. Promote to ordinary tests with each fix.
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

  it.fails("does not label symbol or historical date as applied filters", () => {
    expect(applied.filter(key => key === "symbol" || key === "window")).toEqual([]);
  });
});

describe("0.11–0.12 · Reviewing a sell ticket", () => {
  const limit = { symbol: "AAPL", quantity: 10, side: "Sell", type: "Limit", limitPrice: 125 } as const;
  const stop = updateOrderTicketForm(limit, "type", "Stop");
  const request = validateOrderTicketForm(stop) ? null : buildOrderSubmitRequest(stop);
  const preview = buildOrderPreview({ form: limit, risk: null, positions: [], positionsAvailable: false });

  it.fails("does not submit a generic Stop using a previous limit as the trigger", () => {
    expect(request?.type).not.toBe("Stop");
  });

  it("does not assume an unknown position is flat", () => {
    expect(preview.effect).toBeNull();
    expect(preview.resultingSignedQuantity).toBeNull();
    expect(preview.notional).toBeNull();
    expect(preview.ariaSummary).toMatch(/impact is unavailable/i);
  });

  describe("Reviewing a server-checked Paper ticket", () => {
    async function reviewThenRefresh(account: string, quantity: string) {
      const position = integrityPortfolio().positions[0];
      const evaluatedAt = "2026-11-30T21:00:00Z";
      const services = {
        submitOrder: vi.fn(),
        previewOrder: vi.fn().mockResolvedValue({
          fingerprint: "sell-10", evaluatedAt, expiresAt: "2026-11-30T21:01:00Z",
          canSubmit: true, requiresApproval: false, checks: []
        })
      };
      vi.useFakeTimers();
      vi.setSystemTime(new Date(evaluatedAt));
      const ticket = renderHook(({ quantity, account }) => useOrderTicketViewModel({
        services, positions: [{ ...position, quantity }], fundAccountId: account
      }), { initialProps: { quantity: "20", account: accountA } });
      try {
        act(() => {
          ticket.result.current.openTicket();
          ticket.result.current.updateField("symbol", "AAPL");
          ticket.result.current.updateField("side", "Sell");
          ticket.result.current.updateField("quantity", "10");
        });
        await act(async () => { await vi.advanceTimersByTimeAsync(300); });
        expect(ticket.result.current.preview.effect).toBe("reduce-long");
        act(() => ticket.result.current.setAcknowledged(true));
        expect(ticket.result.current.canSubmit).toBe(true);

        ticket.rerender({ quantity, account });
        expect(services.submitOrder).not.toHaveBeenCalled();
        return ticket.result.current;
      } finally {
        ticket.unmount();
        vi.useRealTimers();
      }
    }

    let afterReversal: boolean;
    beforeAll(async () => {
      const ticket = await reviewThenRefresh(accountA, "5");
      expect(ticket.preview.effect).toBe("flip-to-short");
      afterReversal = ticket.acknowledgement.checked;
    });

    it.fails("invalidates acknowledgement when a reduction becomes a reversal", () => {
      expect(afterReversal).toBe(false);
    });

    it("invalidates acknowledgement when account changes with identical holdings", async () => {
      const ticket = await reviewThenRefresh(accountB, "20");
      expect(ticket.acknowledgement.checked).toBe(false);
      expect(ticket.canSubmit).toBe(false);
    });
  });
});

describe("0.13 · Configured sweep with incomplete broker evidence", () => {
  const dialog = createTradingConfirmState({ kind: "cancel-all" });
  const before = buildTradingConfirmDialogState(dialog);
  const unverified = buildTradingConfirmDialogState({
    ...dialog, result: { ...partialCancellation, status: "Completed", stillWorking: [], brokerViewUnavailable: true }
  });

  it("does not promise a session-only sweep", () => {
    expect(before.description).toContain("including other accounts and strategies");
    expect(before.acknowledgement.description).toContain("entire OMS open book");
  });

  it("keeps every surviving order and reason in the dialog's recovery state", async () => {
    const services = {
      getCancelAllPreview: vi.fn().mockResolvedValue({
        observedAt: "2026-11-30T20:59:59Z", orderIds: partialCancellation.stillWorking?.map(order => order.orderId)
      }),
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

  it.fails("withholds success when local completion lacks broker verification", () => {
    expect(unverified.resultPanel?.tone).not.toBe("success");
  });
});
