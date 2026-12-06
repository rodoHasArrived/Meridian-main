import { act, renderHook } from "@testing-library/react";
import { pauseStrategy } from "@/lib/api/trading-strategy.api";
import { buildSuccessfulVerifiedOperationOutcome } from "@/test/verified-operation-outcome";
import type { VerifiedOperationOutcome } from "@/types";
import { isSuccessfulReceipt, strategyLifecycleActionResult } from "./trading-screen.lifecycle-receipt";
import { useTradingConfirmViewModel, type TradingConfirmServices } from "./trading-screen.view-model";

const blocked = buildSuccessfulVerifiedOperationOutcome({
  operationId: "op-blocked",
  operationKind: "strategy.pause",
  state: "Blocked",
  isSuccessful: false,
  issues: [{ code: "strategy-not-running", message: "The strategy has no open run to pause.", severity: "Error", isBlocking: true }]
});

const withWarnings = buildSuccessfulVerifiedOperationOutcome({
  operationId: "op-warn",
  state: "CompletedWithWarnings",
  isSuccessful: true,
  issues: [{ code: "orders-open", message: "Two orders are still working.", severity: "Warning", isBlocking: false }]
});

function services(overrides: Partial<TradingConfirmServices>): TradingConfirmServices {
  return {
    cancelOrder: vi.fn(), cancelAllOrders: vi.fn(), closePosition: vi.fn(), updateExecutionCircuitBreaker: vi.fn(),
    pauseStrategy: vi.fn(), stopStrategy: vi.fn(),
    ...overrides
  };
}

async function confirm(api: TradingConfirmServices, kind: "pause-strategy" | "stop-strategy") {
  const { result } = renderHook(() => useTradingConfirmViewModel({ services: api }));
  act(() => result.current.openConfirm({ kind, strategyId: "strat-1" }));
  act(() => result.current.setReviewAcknowledged(true));
  await act(async () => result.current.executeConfirm());
  return result.current;
}

afterEach(() => vi.unstubAllGlobals());

describe("strategy lifecycle receipts", () => {
  it("shows a successful pause receipt as completed", async () => {
    const receipt = buildSuccessfulVerifiedOperationOutcome({ operationId: "op-1", completedAtUtc: "2026-11-20T15:30:00Z" });
    const vm = await confirm(services({ pauseStrategy: vi.fn().mockResolvedValue(receipt) }), "pause-strategy");
    expect(vm.state.result).toEqual({ actionId: "op-1", status: "Completed", message: "Strategy paused.", occurredAt: "2026-11-20T15:30:00Z" });
    expect(vm.resultPanel?.tone).toBe("success");
  });

  it("shows a stop that completed with warnings as completed and carries the warning", async () => {
    const vm = await confirm(services({ stopStrategy: vi.fn().mockResolvedValue(withWarnings) }), "stop-strategy");
    expect(vm.state.result?.status).toBe("Completed");
    expect(vm.state.result?.message).toBe("Strategy stopped. Two orders are still working.");
  });

  it("shows a returned blocked receipt as rejected with the service's reason", async () => {
    const vm = await confirm(services({ pauseStrategy: vi.fn().mockResolvedValue(blocked) }), "pause-strategy");
    expect(vm.state.result?.status).toBe("Rejected");
    expect(vm.state.result?.message).toBe("The strategy has no open run to pause.");
    expect(vm.resultPanel?.tone).toBe("warning");
  });

  it("reads the receipt from a 423 response instead of reporting the bare status", async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify(blocked), { status: 423, headers: { "Content-Type": "application/json" } }));
    vi.stubGlobal("fetch", fetchMock);
    const vm = await confirm(services({ pauseStrategy: (strategyId) => pauseStrategy(strategyId) }), "pause-strategy");
    expect(fetchMock.mock.calls[0][0]).toBe("/api/strategies/strat-1/pause");
    expect(vm.errorPanel).toBeNull();
    expect(vm.state.result?.status).toBe("Rejected");
    expect(vm.state.result?.message).toBe("The strategy has no open run to pause.");
  });

  it("carries the recovery instruction of a failed stop whose outcome is uncertain", async () => {
    const uncertain = buildSuccessfulVerifiedOperationOutcome({
      operationId: "op-uncertain",
      state: "Failed",
      isSuccessful: false,
      issues: [{ code: "external-state-requires-reconciliation", message: "The stop request failed before a retained terminal receipt was returned.", severity: "Error", isBlocking: false }],
      recovery: [{ actionId: "reconcile-before-retry", label: "Reconcile before retry", guidance: "Do not repeat the lifecycle command. Reconcile first.", retryable: false, requiresHumanAction: true, route: "/api/strategies/strat-1/reconcile", evidenceIds: [], artifactIds: [] }]
    });
    const vm = await confirm(services({ stopStrategy: vi.fn().mockResolvedValue(uncertain) }), "stop-strategy");
    expect(vm.state.result?.status).toBe("Rejected");
    expect(vm.state.result?.message).toBe("The stop request failed before a retained terminal receipt was returned. Do not repeat the lifecycle command. Reconcile first.");
  });

  it("still raises a failure whose body is not a receipt", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(JSON.stringify({ error: "Strategy lifecycle is not active." }), { status: 503 })));
    await expect(pauseStrategy("strat-1")).rejects.toThrow("Strategy lifecycle is not active.");
  });

  it("falls back to the state when the receipt carries no success flag", () => {
    const { isSuccessful: _omitted, ...withoutFlag } = withWarnings;
    expect(isSuccessfulReceipt(withoutFlag as VerifiedOperationOutcome)).toBe(true);
    expect(isSuccessfulReceipt({ ...withoutFlag, state: "Failed" } as VerifiedOperationOutcome)).toBe(false);
    expect(strategyLifecycleActionResult("stop", { ...blocked, issues: [] }).message).toBe("The strategy was not stopped. The service gave no reason.");
  });
});
