import { act, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { ServerOrderPreview } from "@/lib/api/execution-workflows.api";
import { accountB } from "@/test/financial-integrity-fixtures";
import { paperOrderTerms, ticketAccount, ticketPreview } from "@/test/order-ticket";
import type { ExecutionControlSnapshot, OrderSubmitRequest, TradingRiskState } from "@/types";
import {
  buildOrderSubmitRequest, buildOrderTicketState, updateOrderTicketForm, useOrderTicketViewModel, validateOrderTicketForm
} from "./trading-screen.view-model";

const stopLimit = {
  symbol: "MSFT", side: "Buy", type: "StopLimit", quantity: "9007199254740993.125",
  stopPrice: "199.999999999999999999", limitPrice: "200.000000000000000001"
} as const;

describe("stop order terms", () => {
  it("preserves exact trigger and limit prices in both the review text and request", () => {
    const state = buildOrderTicketState({ form: stopLimit, open: true, phase: "idle", orderId: null, errorText: null });
    expect(state.controls.stopPrice?.value).toBe(stopLimit.stopPrice);
    expect(state.controls.limitPrice?.value).toBe(stopLimit.limitPrice);
    expect(state.requirementText).toContain("trigger of 199.999999999999999999");
    expect(state.requirementText).toContain("limit of 200.000000000000000001");
    expect(buildOrderSubmitRequest(state.form, ticketAccount)).toEqual({ ...stopLimit, fundAccountId: ticketAccount });
  });

  it.each(["stopPrice", "limitPrice"] as const)("requires a positive, representable %s independently", field => {
    for (const text of ["", "0", "-12", "1e2", "0.00000000000000000000000000001", "79228162514264337593543950336"]) {
      const form = updateOrderTicketForm(stopLimit, field, text);
      expect(form[field]).toBeNull();
      expect(validateOrderTicketForm(form)).toMatch(field === "stopPrice" ? /stop price/i : /limit price/i);
      expect(() => buildOrderSubmitRequest({ ...stopLimit, [field]: text })).toThrow();
    }
  });

  it("discards incompatible prices, even after returning to the previous type", () => {
    const market = updateOrderTicketForm(stopLimit, "type", "Market");
    expect(buildOrderSubmitRequest(market)).toEqual({ symbol: "MSFT", side: "Buy", type: "Market", quantity: stopLimit.quantity });
    expect(updateOrderTicketForm(market, "type", "StopLimit")).toMatchObject({ stopPrice: null, limitPrice: null });
    const triggerOnly = updateOrderTicketForm(stopLimit, "type", "StopMarket");
    expect(triggerOnly).toMatchObject({ stopPrice: stopLimit.stopPrice, limitPrice: null });
    const limitOnly = updateOrderTicketForm(triggerOnly, "type", "Limit");
    expect(limitOnly).toMatchObject({ stopPrice: null, limitPrice: null });
    expect(() => buildOrderSubmitRequest(limitOnly)).toThrow(/limit price/i);
  });

  it("refuses legacy Stop and cross-account requests at the command boundary", () => {
    const legacy = { ...stopLimit, type: "Stop" } as unknown as OrderSubmitRequest;
    expect(() => buildOrderSubmitRequest(legacy)).toThrow(/supported order type/i);
    expect(() => buildOrderSubmitRequest({ ...stopLimit, fundAccountId: ticketAccount }, accountB)).toThrow(/account/i);
  });
});

function servicesForTicket() {
  return {
    submitOrder: vi.fn(),
    loadOrderTerms: vi.fn().mockResolvedValue(paperOrderTerms()),
    previewOrder: vi.fn<(request: OrderSubmitRequest, signal?: AbortSignal) => Promise<ServerOrderPreview>>()
      .mockImplementation(async request => ticketPreview(request, { currentQuantity: "0", projectedQuantity: "10" }))
  };
}

async function advance(ms = 300) {
  await act(async () => { await vi.advanceTimersByTimeAsync(ms); });
}

async function review(services = servicesForTicket(), fundAccountId = ticketAccount) {
  type Evidence = { risk?: TradingRiskState; controls?: ExecutionControlSnapshot };
  const initialProps: Evidence = {};
  const hook = renderHook(({ risk, controls }: Evidence) => useOrderTicketViewModel({
    services, fundAccountId, risk, controls, positionsAvailable: true, ordersAvailable: true
  }), { initialProps });
  const { result } = hook;
  act(() => result.current.openTicket());
  await advance(0);
  act(() => {
    result.current.updateField("symbol", "AAPL");
    result.current.updateField("quantity", "10");
  });
  await advance();
  return { ...hook, services };
}

describe("server-checked order review", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date("2026-11-30T21:00:00Z"));
  });
  afterEach(() => { vi.useRealTimers(); });

  it("discards a late preview after the operator changes instrument", async () => {
    let resolve!: (value: ServerOrderPreview) => void;
    const services = servicesForTicket();
    services.previewOrder.mockImplementationOnce(() => new Promise(done => { resolve = done; }));
    const { result } = await review(services);
    const [oldRequest, signal] = services.previewOrder.mock.calls[0];
    act(() => result.current.updateField("symbol", "MSFT"));
    expect(signal?.aborted).toBe(true);
    await advance();
    act(() => result.current.setAcknowledged(true));
    expect(result.current.canSubmit).toBe(true);
    await act(async () => {
      resolve(ticketPreview(oldRequest, { currentQuantity: "-5", projectedQuantity: "5", revision: "obsolete" }));
    });
    expect(result.current.serverPreview?.impact?.symbol).toBe("MSFT");
    expect(result.current.preview.effect).toBe("open-long");
    expect(result.current.acknowledgement.checked).toBe(true);
    expect(services.submitOrder).not.toHaveBeenCalled();
  });

  it.each([["side", "Sell"], ["quantity", "12.5"]] as const)(
    "invalidates a reviewed ticket immediately after a %s change", async (field, value) => {
      const { result, services } = await review();
      act(() => result.current.setAcknowledged(true));
      expect(result.current.canSubmit).toBe(true);
      const submit = result.current.submitOrder;
      act(() => result.current.updateField(field, value));
      expect(result.current.acknowledgement.checked).toBe(false);
      expect(result.current.preview.effect).toBeNull();
      await act(async () => { await submit(); });
      await advance();
      expect(services.previewOrder.mock.lastCall?.[0][field]).toBe(value);
      expect(result.current.canSubmit).toBe(false);
      expect(services.submitOrder).not.toHaveBeenCalled();
    }
  );

  it("invalidates the review while refreshed risk evidence is pending and respects a new refusal", async () => {
    const { result, rerender, services } = await review();
    act(() => result.current.setAcknowledged(true));
    expect(result.current.canSubmit).toBe(true);
    const previous = result.current.submitOrder;
    services.previewOrder.mockImplementationOnce(async request => ticketPreview(request, { revision: "blocked" }, {
      canSubmit: false, checks: [{ code: "RISK", status: "blocked", message: "Drawdown restriction" }]
    }));
    rerender({ risk: { state: "Constrained", summary: "Drawdown restriction", activeGuardrails: ["Drawdown"],
      netExposure: "$0", grossExposure: "$0", var95: "$0", maxDrawdown: "12%", buyingPowerUsed: "50%" } });
    expect(result.current.acknowledgement.checked).toBe(false);
    expect(result.current.canSubmit).toBe(false);
    await act(async () => { await previous(); });
    await advance();
    expect(result.current.serverPreview?.canSubmit).toBe(false);
    expect(result.current.preview.warnings).toContainEqual(expect.objectContaining({ id: "risk-constrained" }));
    act(() => result.current.setAcknowledged(true));
    await act(async () => { await result.current.submitOrder(); });
    expect(services.submitOrder).not.toHaveBeenCalled();
  });

  it("revokes review when the circuit breaker opens despite an affirmative server check", async () => {
    const { result, services, rerender } = await review();
    act(() => result.current.setAcknowledged(true));
    const previous = result.current.submitOrder;
    expect(result.current.canSubmit).toBe(true);
    const asOf = "2026-11-30T21:00:00Z";
    rerender({ controls: {
      version: 2, asOf, defaultMaxPositionSize: null, manualOverrides: [], symbolPositionLimits: {},
      circuitBreaker: { isOpen: true, reason: "Trading halted", changedBy: "operator", changedAt: asOf }
    } });
    await act(async () => { await previous(); });
    await advance();
    expect(result.current.acknowledgement.checked).toBe(false);
    expect(result.current.submitDisabledReason).toMatch(/circuit breaker/i);
    act(() => result.current.setAcknowledged(true));
    await act(async () => { await result.current.submitOrder(); });
    expect(services.submitOrder).not.toHaveBeenCalled();
  });

  it("requires fresh evidence and another review once a preview expires", async () => {
    const { result, services } = await review();
    act(() => result.current.setAcknowledged(true));
    expect(result.current.canSubmit).toBe(true);
    const previous = result.current.submitOrder;
    await advance(31_000);
    expect(result.current.serverPreviewExpired).toBe(true);
    expect(result.current.acknowledgement.checked).toBe(false);
    expect(result.current.preview.effect).toBeNull();
    await act(async () => { await previous(); await result.current.submitOrder(); });
    expect(services.submitOrder).not.toHaveBeenCalled();
    act(() => result.current.refreshServerPreview());
    await advance(0);
    await advance();
    expect(result.current.serverPreviewExpired).toBe(false);
    expect(result.current.preview.effect).toBe("open-long");
    expect(result.current.canSubmit).toBe(false);
    act(() => result.current.setAcknowledged(true));
    expect(result.current.canSubmit).toBe(true);
  });

  it.each([
    { problem: "wrong account", impact: { fundAccountId: accountB } },
    { problem: "changed mode", impact: { executionMode: "Live" } },
    { problem: "empty revision", impact: { revision: "" } },
    { problem: "missing impact", response: { impact: null } },
    { problem: "invalid expiry", response: { expiresAt: "unknown" } }
  ])("blocks a nominally successful check with $problem", async ({ impact, response }) => {
    const services = servicesForTicket();
    services.previewOrder.mockImplementationOnce(async request => ticketPreview(request, {
      currentQuantity: "0", projectedQuantity: "10", ...impact
    }, response));
    const { result } = await review(services);
    expect(services.previewOrder).toHaveBeenCalledOnce();
    expect(result.current.preview.effect).toBeNull();
    act(() => result.current.setAcknowledged(true));
    expect(result.current.canSubmit).toBe(false);
    await act(async () => { await result.current.submitOrder(); });
    expect(services.submitOrder).not.toHaveBeenCalled();
  });

  it("blocks a reviewed type when the refreshed route no longer supports it", async () => {
    const { result, services } = await review();
    act(() => {
      result.current.updateField("type", "StopLimit");
      result.current.updateField("stopPrice", "120.01");
      result.current.updateField("limitPrice", "121.05");
    });
    await advance();
    act(() => result.current.setAcknowledged(true));
    expect(result.current.canSubmit).toBe(true);
    const previous = result.current.submitOrder;
    services.loadOrderTerms.mockResolvedValueOnce(paperOrderTerms({ orderTypes: ["Market", "StopMarket"] }));
    services.previewOrder.mockClear();
    act(() => result.current.refreshServerPreview());
    await advance(0);
    await advance();
    expect(result.current.acknowledgement.checked).toBe(false);
    expect(result.current.controls.type.invalid).toBe(true);
    expect(result.current.canSubmit).toBe(false);
    await act(async () => { await previous(); await result.current.submitOrder(); });
    expect(services.previewOrder).not.toHaveBeenCalled();
    expect(services.submitOrder).not.toHaveBeenCalled();
  });

  it("retains a late paper intent only for its original account", async () => {
    const key = "operator-race";
    const storageKey = `meridian.workstation.paper-order-intent.v1.${key}.${ticketAccount}`;
    const services = servicesForTicket();
    let loseResponse!: (error: Error) => void;
    services.submitOrder.mockImplementationOnce(() => new Promise((_, reject) => { loseResponse = reject; }));
    const { result, rerender } = renderHook(({ account }) => useOrderTicketViewModel({
      services, fundAccountId: account, scopedPaperIntentKey: key
    }), { initialProps: { account: ticketAccount } });
    try {
      act(() => result.current.openTicket());
      await advance(0);
      act(() => {
        result.current.updateField("symbol", "MSFT");
        result.current.updateField("quantity", "10");
      });
      await advance();
      act(() => result.current.setAcknowledged(true));
      let pending!: Promise<void>;
      act(() => { pending = result.current.submitOrder(); });
      const original = services.submitOrder.mock.calls[0][0];
      expect(original.intentId).toBeTruthy();

      rerender({ account: accountB });
      await act(async () => { loseResponse(new TypeError("Offline")); await pending; });
      expect(result.current.controls.symbol.value).toBe("");
      expect(result.current.phase).toBe("idle");
      expect(result.current.canSubmit).toBe(false);
      await act(async () => { await result.current.submitOrder(); });
      expect(services.submitOrder).toHaveBeenCalledTimes(1);

      rerender({ account: ticketAccount });
      expect(result.current.phase).toBe("reconciliation");
      services.submitOrder.mockResolvedValueOnce({ success: true, orderId: "paper-1", intentStatus: "Retained" });
      await act(async () => { await result.current.submitOrder(); });
      expect(services.submitOrder.mock.calls[1][0]).toEqual(original);
      expect(window.sessionStorage.getItem(storageKey)).toBeNull();
    } finally {
      window.sessionStorage.removeItem(storageKey);
    }
  });

  it.each(["all", "invalid", "00000000-0000-0000-0000-000000000000"])("never previews or submits for account %s", async account => {
    const { result, services } = await review(servicesForTicket(), account);
    act(() => result.current.setAcknowledged(true));
    expect(result.current.canSubmit).toBe(false);
    await act(async () => { await result.current.submitOrder(); });
    expect(services.previewOrder).not.toHaveBeenCalled();
    expect(services.submitOrder).not.toHaveBeenCalled();
  });
});
