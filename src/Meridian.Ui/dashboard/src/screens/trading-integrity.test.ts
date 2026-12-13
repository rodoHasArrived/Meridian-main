import { act, renderHook } from "@testing-library/react";
import { beforeAll, describe, expect, it } from "vitest";
import { buildOperatingScopeFromSearch, operatingScopeDimensionsForRoute } from "@/app-shell.operating-scope";
import { getTradingWorkspace } from "@/lib/api";
import {
  buildOrderPreview, buildOrderSubmitRequest, buildTradingBlotterViewModel, buildTradingConfirmDialogState,
  createTradingConfirmState, updateOrderTicketForm, useOrderTicketViewModel, validateOrderTicketForm
} from "@/screens/trading-screen.view-model";
import { accountA, accountB, integrityPortfolio, partialCancellation } from "@/test/financial-integrity-fixtures";
import { installScenario } from "@/test/scenarios";

// Task 0.01 expected failures cover existing defects. Promote to ordinary tests with each fix.
// All requests are fixture reads. Ticket review and cancellation tests send no commands.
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
  const preview = buildOrderPreview({ form: limit, risk: null, positions: [] });

  it.fails("does not submit a generic Stop using a previous limit as the trigger", () => {
    expect(request?.type).not.toBe("Stop");
  });

  it.fails("does not assume an unknown position is flat", () => {
    expect(preview.effect).toBeNull();
  });

  describe.each([
    { change: "a fill turns a reduction into a reversal", quantity: "5", account: accountA },
    { change: "the account changes with identical holdings", quantity: "20", account: accountB }
  ])("When $change", ({ quantity, account }) => {
    let reviewed: boolean;
    beforeAll(() => {
      const position = integrityPortfolio().positions[0];
      const ticket = renderHook(({ quantity, account }) => useOrderTicketViewModel({
        positions: [{ ...position, quantity }], fundAccountId: account
      }), { initialProps: { quantity: "20", account: accountA } });
      act(() => {
        ticket.result.current.openTicket();
        ticket.result.current.updateField("symbol", "AAPL");
        ticket.result.current.updateField("side", "Sell");
        ticket.result.current.updateField("quantity", "10");
        ticket.result.current.setAcknowledged(true);
      });
      expect(ticket.result.current.preview.effect).toBe("reduce-long");
      expect(ticket.result.current.acknowledgement.checked).toBe(true);
      ticket.rerender({ quantity, account });
      if (account === accountA) expect(ticket.result.current.preview.effect).toBe("flip-to-short");
      reviewed = ticket.result.current.acknowledgement.checked;
      ticket.unmount();
    });

    it.fails("invalidates the earlier acknowledgement", () => {
      expect(reviewed).toBe(false);
    });
  });
});

describe("0.13 · Configured sweep with incomplete broker evidence", () => {
  const dialog = createTradingConfirmState({ kind: "cancel-all" });
  const before = buildTradingConfirmDialogState(dialog);
  const partial = buildTradingConfirmDialogState({ ...dialog, result: partialCancellation });
  const unverified = buildTradingConfirmDialogState({
    ...dialog, result: { ...partialCancellation, status: "Completed", stillWorking: [], brokerViewUnavailable: true }
  });

  it.fails("does not promise a session-only sweep", () => {
    expect(before.description + before.acknowledgement.description).not.toContain("current session");
  });

  it.fails("keeps every surviving order and reason for recovery", () => {
    expect(partial.resultPanel).toMatchObject({ stillWorking: partialCancellation.stillWorking });
  });

  it.fails("withholds success when local completion lacks broker verification", () => {
    expect(unverified.resultPanel?.tone).not.toBe("success");
  });
});
