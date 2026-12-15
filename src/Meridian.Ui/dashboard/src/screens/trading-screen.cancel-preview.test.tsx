import { act, renderHook, waitFor } from "@testing-library/react";
import { ApiError } from "@/lib/api-errors";
import type { TradingActionResult } from "@/types";
import { buildTradingConfirmDialogState, createTradingConfirmState, useTradingConfirmViewModel, type TradingConfirmServices } from "./trading-screen.view-model";
import { cancelAllDisabledReason, type CancelAllPreview } from "./trading-screen.cancel-preview";

const capability: CancelAllPreview = {
  scope: "ConfiguredOrderManager",
  scopeDescription: "The entire order manager, including other accounts and strategies. Table filters do not limit cancellation.",
  verificationLimit: "Broker-only orders may not appear in this count.",
  eligible: true,
  openOrderCount: 2,
  orderIds: ["order-a", "order-b"],
  observedAt: "2026-11-11T12:00:00Z"
};

const completed: TradingActionResult = {
  actionId: "cancel-1",
  status: "Completed",
  message: "Local book cleared.",
  occurredAt: "2026-11-11T12:00:01Z",
  requested: 2,
  cancelled: 2,
  stillWorking: [],
  brokerVerified: true
};

function services() {
  return {
    getCancelAllPreview: vi.fn<() => Promise<CancelAllPreview>>().mockResolvedValue(capability),
    cancelAllOrders: vi.fn<() => Promise<TradingActionResult>>().mockResolvedValue(completed),
    cancelOrder: vi.fn(), closePosition: vi.fn(), pauseStrategy: vi.fn(), stopStrategy: vi.fn(), updateExecutionCircuitBreaker: vi.fn()
  } satisfies TradingConfirmServices;
}

const cancel = { kind: "cancel-all" } as const;
function withResult(overrides: Partial<TradingActionResult>) {
  return buildTradingConfirmDialogState({
    ...createTradingConfirmState(cancel),
    result: { ...completed, ...overrides }
  });
}

it("requires an authoritative order manager review even after acknowledgement", () => {
  const state = buildTradingConfirmDialogState(createTradingConfirmState(cancel, true));
  expect(state.canConfirm).toBe(false);
  expect(state.acknowledgement.disabled).toBe(true);
  expect(state.confirmDisabledReason).toContain("scope and permission");
});

it.each([
  null,
  { ...capability, scope: "VisibleOrders" },
  { ...capability, verificationLimit: "" },
  { ...capability, observedAt: "missing" },
  { ...capability, openOrderCount: 1 },
  { ...capability, orderIds: ["duplicate", "duplicate"] },
  { ...capability, orderIds: ["blank", " "] },
  { ...capability, orderIds: null },
  { ...capability, eligible: false }
])("blocks missing, contradictory or unauthorized preview %#", preview => {
  expect(cancelAllDisabledReason(preview as CancelAllPreview | null)).toBeTruthy();
});

it("requires review even with zero tracked orders since the sweep may discover broker-only work", () => {
  const state = buildTradingConfirmDialogState({
    ...createTradingConfirmState(cancel), cancelAllPreview: { ...capability, openOrderCount: 0, orderIds: [] }
  });
  expect(state.description).toContain("0 open orders");
  expect(state.description).toContain("Broker-only orders");
  expect(state.canConfirm).toBe(false);
  expect(state.acknowledgement.disabled).toBe(false);
});

it("keeps all reviewed manager identities, rechecks the same population and reports an incomplete cancellation", async () => {
  const api = services();
  api.cancelAllOrders.mockResolvedValueOnce({
    ...completed, status: "Partial", message: "One order still working.", cancelled: 1,
    stillWorking: [{ orderId: "order-b", symbol: "MSFT", reason: "Broker rejected cancellation" }]
  });
  const { result } = renderHook(() => useTradingConfirmViewModel({ services: api, fundAccountId: "selected-account" }));
  act(() => result.current.openConfirm(cancel));
  await waitFor(() => expect(result.current.description).toContain("2 open orders"));
  expect(result.current.description).toContain("including other accounts and strategies");
  expect(result.current.description).toContain("filters do not limit");
  expect(result.current.state.cancelAllPreview?.orderIds).toEqual(["order-a", "order-b"]);
  api.getCancelAllPreview.mockResolvedValueOnce({ ...capability, orderIds: ["order-b", "order-a"] });
  act(() => result.current.setReviewAcknowledged(true));
  const submit = result.current.executeConfirm;
  await act(async () => { await Promise.all([submit(), submit()]); });
  expect(api.getCancelAllPreview).toHaveBeenCalledTimes(2);
  expect(api.cancelAllOrders).toHaveBeenCalledWith();
  expect(api.cancelAllOrders).toHaveBeenCalledTimes(1);
  expect(api.updateExecutionCircuitBreaker).not.toHaveBeenCalled();
  expect(result.current.resultPanel?.tone).toBe("warning");
  expect(result.current.resultPanel?.cancellation?.survivors).toEqual(result.current.state.result?.stillWorking);
  expect(result.current.state.result?.stillWorking).toHaveLength(1);
  expect(result.current.statusAnnouncement).toContain("Recovery required");
});

it("does not restore a preview after its confirmation is closed", async () => {
  const api = services();
  let resolve!: (value: CancelAllPreview) => void;
  api.getCancelAllPreview.mockImplementation(() => new Promise((done) => { resolve = done; }));
  const { result } = renderHook(() => useTradingConfirmViewModel({ services: api }));
  act(() => result.current.openConfirm(cancel));
  act(() => result.current.setReviewAcknowledged(true));
  expect(result.current.acknowledgement.checked).toBe(false);
  act(() => result.current.closeConfirm());
  await act(async () => resolve(capability));
  expect(result.current.open).toBe(false);
  expect(result.current.state.cancelAllPreview).toBeUndefined();
  expect(api.cancelAllOrders).not.toHaveBeenCalled();
});

it.each([
  { ...capability, orderIds: ["order-a", "new-order"] },
  { ...capability, eligible: false, unavailableReason: "Permission revoked." }
])("blocks dispatch when a re-read reveals changed evidence or permission %#", async revised => {
  const api = services();
  api.getCancelAllPreview.mockResolvedValueOnce(capability).mockResolvedValueOnce(revised);
  const { result } = renderHook(() => useTradingConfirmViewModel({ services: api }));
  await act(async () => result.current.openConfirm(cancel));
  act(() => result.current.setReviewAcknowledged(true));
  await act(() => result.current.executeConfirm());
  expect(result.current.errorPanel?.text).toContain("Cancellation was not sent.");
  expect(result.current.canConfirm).toBe(false);
  expect(result.current.acknowledgement.checked).toBe(false);
  expect(api.cancelAllOrders).not.toHaveBeenCalled();
});

it("invalidates a captured confirmation immediately when permission disappears", async () => {
  const api = services();
  const { result, rerender } = renderHook((block: string | null) =>
    useTradingConfirmViewModel({ services: api, cancellationBlock: block }), { initialProps: null as string | null });
  await act(async () => result.current.openConfirm(cancel));
  act(() => result.current.setReviewAcknowledged(true));
  const prior = result.current.executeConfirm;
  rerender("Permission revoked.");
  expect(result.current.errorPanel?.text).toBe("Permission revoked.");
  expect(result.current.state.cancelAllPreview).toBeUndefined();
  rerender(null);
  await act(() => prior());
  expect(api.getCancelAllPreview).toHaveBeenCalledTimes(1);
  expect(api.cancelAllOrders).not.toHaveBeenCalled();
});

it("does not reuse a previous submit callback after reopening the same action", async () => {
  const api = services();
  const { result } = renderHook(() => useTradingConfirmViewModel({ services: api }));
  await act(async () => result.current.openConfirm(cancel));
  act(() => result.current.setReviewAcknowledged(true));
  const submitPriorReview = result.current.executeConfirm;
  act(() => result.current.closeConfirm());
  await act(async () => result.current.openConfirm(cancel));
  act(() => result.current.setReviewAcknowledged(true));
  expect(result.current.canConfirm).toBe(true);
  await act(() => submitPriorReview());
  expect(api.getCancelAllPreview).toHaveBeenCalledTimes(2);
  expect(api.cancelAllOrders).not.toHaveBeenCalled();
});

it("invalidates a final in-flight scope check on account change", async () => {
  const api = services();
  let resolve!: (value: CancelAllPreview) => void;
  const { result, rerender } = renderHook((fundAccountId: string) =>
    useTradingConfirmViewModel({ services: api, fundAccountId }), { initialProps: "A" });
  await act(async () => result.current.openConfirm(cancel));
  act(() => result.current.setReviewAcknowledged(true));
  api.getCancelAllPreview.mockImplementationOnce(() => new Promise(done => { resolve = done; }));
  let pending!: Promise<void>;
  act(() => { pending = result.current.executeConfirm(); });
  rerender("B");
  await act(async () => { resolve(capability); await pending; });
  expect(result.current.open).toBe(false);
  expect(api.cancelAllOrders).not.toHaveBeenCalled();
});

it.each([
  [new ApiError({ path: "/cancel", status: 403 }), "Cancellation denied"],
  [new Error("Connection dropped"), "Cancellation outcome unknown"]
] as const)("requires review before any retry after dispatch failure %#", async (error, expected) => {
  const api = services();
  api.cancelAllOrders.mockRejectedValueOnce(error);
  const { result } = renderHook(() => useTradingConfirmViewModel({ services: api }));
  await act(async () => result.current.openConfirm(cancel));
  act(() => result.current.setReviewAcknowledged(true));
  await act(() => result.current.executeConfirm());
  expect(result.current.errorPanel?.text).toContain(expected);
  expect(result.current.statusAnnouncement).toContain(expected);
  expect(result.current.canConfirm).toBe(false);
  await act(() => result.current.executeConfirm());
  expect(api.cancelAllOrders).toHaveBeenCalledTimes(1);
});

it("preserves a receipt when the subsequent refresh fails", async () => {
  const api = services();
  const { result } = renderHook(() => useTradingConfirmViewModel({
    services: api, onActionSettled: () => Promise.reject(new Error("offline"))
  }));
  await act(async () => result.current.openConfirm(cancel));
  act(() => result.current.setReviewAcknowledged(true));
  await act(() => result.current.executeConfirm());
  expect(result.current.resultPanel?.actionId).toBe("cancel-1");
  expect(result.current.state.refreshWarning).toContain("Refresh failed");
  expect(result.current.canConfirm).toBe(false);
});

it.each<[Partial<TradingActionResult>, string, "success" | "warning"]>([
  [{}, "Cancellation complete", "success"],
  [{ localBookOnly: true, brokerVerified: false }, "Cancellation complete", "success"],
  [{ brokerVerified: false, brokerViewUnavailable: true }, "Local cancellation complete · Broker verification required", "warning"],
  [{ brokerVerified: undefined }, "Local cancellation complete · Broker verification required", "warning"],
  [{ brokerVerified: true, brokerViewUnavailable: true }, "Local cancellation complete · Broker verification required", "warning"],
  [{ status: "Accepted" }, "Cancellation pending", "warning"],
  [{ status: "Failed" }, "Cancellation failed", "warning"],
  [{ status: "Rejected" }, "Cancellation rejected", "warning"],
  [{ status: "Unknown" }, "Cancellation outcome unknown", "warning"],
  [{ stillWorking: null }, "Cancellation outcome unknown", "warning"],
  [{ stillWorking: [{ orderId: "order-b", symbol: "AAPL", reason: "Unresolved" }] }, "Recovery required", "warning"],
  [{ requested: 3 }, "Recovery required", "warning"],
  [{ cancelled: -1 }, "Recovery required", "warning"],
  [{ localBookOnly: true }, "Recovery required", "warning"],
  [{ evidenceRetained: false, evidenceError: "Persistence unavailable" }, "Cancellation complete", "warning"]
])("qualifies outcomes and broker evidence %#", (receipt, status, tone) => {
  const state = withResult(receipt);
  expect(state.resultPanel).toMatchObject({ status, tone, actionId: completed.actionId });
  expect(state.statusAnnouncement).toContain(status);
  expect(state.statusAnnouncement).toContain(completed.actionId);
  expect(state.statusAnnouncement).toContain(state.resultPanel?.cancellation?.broker);
  expect(state.canConfirm).toBe(false);
});
