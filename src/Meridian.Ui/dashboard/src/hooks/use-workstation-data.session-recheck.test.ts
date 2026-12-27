import { act, renderHook, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useWorkstationData } from "@/hooks/use-workstation-data";
import * as api from "@/lib/api";
import * as authApi from "@/lib/api/auth.api";
import * as operatorApi from "@/lib/api/operator-workstation.api";
import { createApiErrorFromResponseBody } from "@/lib/api-errors";
import { SESSION_RECHECK_TIMEOUT_MS } from "@/lib/session-recheck";
import type { SessionInfo, WorkspaceKey } from "@/types";

vi.mock("@/lib/api/auth.api", () => ({ getSignedInOperator: vi.fn() }));
vi.mock("@/lib/api/operator-workstation.api", () => ({ getCrossScreenCounts: vi.fn() }));
vi.mock("@/lib/api", () => {
  const reads = [
    "getAccountingWorkspace", "getAlpacaConnectionStatus", "getBrokerageHouseholdPortfolio", "getDataWorkspace",
    "getFeatureCapabilities", "getLedgerMappingWorkbench", "getOperationsApprovalPolicyMatrix", "getOperationsCloseCalendar",
    "getPortfolioMultiAssetCoverage", "getPortfolioWorkspace", "getProviderConnections", "getProviderReadiness",
    "getProviderRoutingBindings", "getProviderRoutingConnections", "getProviderRoutingTrustSnapshots", "getReportingWorkspace",
    "getRobinhoodConnectionStatus", "getRolePermissionCatalog", "getSecurityAssetProfiles", "getSession", "getStrategyWorkspace",
    "getSystemStatus", "getTradingWorkspace", "getWorkflowLibrary", "getWorkflowPresets", "getWorkstationWorkflowSummary"
  ];
  return {
    ...Object.fromEntries(reads.map((name) => [name, vi.fn()])),
    hasDevelopmentFixtureUsage: vi.fn(() => false),
    resetDevelopmentFixtureUsage: vi.fn(),
    setFeatureCapability: vi.fn()
  };
});

const session: SessionInfo = {
  activeWorkspace: "trading", commandCount: 1, displayName: "Desk", environment: "paper", role: "Admin"
};
const refused = (path: string, status = 401) => createApiErrorFromResponseBody(path, status, JSON.stringify({ title: "Unauthorized" }));
const workspaceReads = () => [
  api.getStrategyWorkspace, api.getTradingWorkspace, api.getPortfolioWorkspace, api.getDataWorkspace,
  api.getAccountingWorkspace, api.getReportingWorkspace
];

describe("useWorkstationData session recheck", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    for (const read of Object.values(api)) {
      if (vi.isMockFunction(read)) vi.mocked(read as () => unknown).mockReset().mockImplementation(async () => ({ marker: "loaded" }));
    }
    vi.mocked(api.hasDevelopmentFixtureUsage).mockReturnValue(false);
    vi.mocked(api.getSession).mockResolvedValue(session);
    vi.mocked(operatorApi.getCrossScreenCounts).mockResolvedValue({
      asOf: "2026-01-01T00:00:00Z", openOrders: 3, providers: null, openBreaks: 2
    } as never);
  });
  afterEach(() => { vi.useRealTimers(); });

  async function loaded(activeWorkspace: WorkspaceKey = "trading") {
    const view = renderHook((props: { activeWorkspace: WorkspaceKey }) => useWorkstationData(props), { initialProps: { activeWorkspace } });
    await waitFor(() => expect(view.result.current.refreshStatus.inFlight).toBe(false));
    await waitFor(() => expect(view.result.current.strategy).not.toBeNull());
    return view;
  }

  it("keeps every other workspace when one read answers 401 and the session still stands", async () => {
    vi.mocked(api.getRolePermissionCatalog).mockRejectedValue(refused("/api/auth/roles"));
    const { result } = await loaded();

    expect(result.current.session).toEqual(session);
    expect(result.current.trading).not.toBeNull();
    expect(result.current.portfolio).not.toBeNull();
    expect(result.current.crossScreenCounts?.openOrders).toBe(3);
    expect(result.current.rolePermissionCatalog).toBeNull();
    // The refusal belongs to Settings, and does not tell a signed-in operator that the session ended.
    expect(result.current.workspaceErrors.trading).toBeUndefined();
    expect(result.current.workspaceErrors.settings).toMatch(/still signed in/);
    // One read in the batch, one recheck.
    expect(api.getSession).toHaveBeenCalledTimes(2);
  });

  it.each([
    ["another user on the same desk and role", { username: "second", identity: "second" }, "first"],
    ["no one", null, "first"],
    ["an unconfirmed operator before and after the refusal", null, null]
  ] as const)("clears every figure when the session stands but belongs to %s", async (_who, caller, operatorIdentity) => {
    const onOperatorChanged = vi.fn();
    const view = renderHook(() => useWorkstationData({ activeWorkspace: "trading", operatorIdentity, onOperatorChanged }));
    await waitFor(() => expect(view.result.current.strategy).not.toBeNull());
    await waitFor(() => expect(view.result.current.refreshStatus.inFlight).toBe(false));
    vi.mocked(authApi.getSignedInOperator).mockResolvedValue(caller as never);
    vi.mocked(api.getTradingWorkspace).mockRejectedValueOnce(refused("/api/workstation/trading"));

    await act(() => view.result.current.refreshTrading());

    expect(view.result.current.session).toBeNull();
    expect(view.result.current.portfolio).toBeNull();
    expect(view.result.current.accounting).toBeNull();
    expect(view.result.current.error).toMatch(/different user is now signed in/);
    expect(onOperatorChanged).toHaveBeenCalledTimes(1);
  });

  it("keeps the workspace when the same user is confirmed, and clears it when who is signed in cannot be read", async () => {
    const view = renderHook(() => useWorkstationData({ activeWorkspace: "trading", operatorIdentity: "first" }));
    await waitFor(() => expect(view.result.current.strategy).not.toBeNull());
    await waitFor(() => expect(view.result.current.refreshStatus.inFlight).toBe(false));
    vi.mocked(authApi.getSignedInOperator).mockResolvedValue({ username: "first", identity: "first" });
    vi.mocked(api.getTradingWorkspace).mockRejectedValue(refused("/api/workstation/trading"));

    await act(() => view.result.current.refreshTrading());
    expect(view.result.current.portfolio).not.toBeNull();

    vi.mocked(authApi.getSignedInOperator).mockRejectedValue(new Error("offline"));
    await act(() => view.result.current.refreshTrading());
    expect(view.result.current.portfolio).toBeNull();
  });

  it("withdraws a read refused with 401 even though the session stands", async () => {
    const { result } = await loaded();
    vi.mocked(api.getTradingWorkspace).mockRejectedValueOnce(refused("/api/workstation/trading"));

    await act(() => result.current.refreshTrading());

    expect(result.current.trading).toBeNull();
    expect(result.current.tradingReadStatus).toBe("denied");
    expect(result.current.crossScreenCounts?.openOrders).toBeNull();
    expect(result.current.portfolio).not.toBeNull();
    expect(result.current.session).toEqual(session);
  });

  it("clears everything when the recheck confirms that the session has ended", async () => {
    const { result } = await loaded();
    vi.mocked(api.getTradingWorkspace).mockRejectedValueOnce(refused("/api/workstation/trading"));
    vi.mocked(api.getSession).mockRejectedValueOnce(refused("/api/workstation/session"));

    await act(() => result.current.refreshTrading());

    expect(result.current.session).toBeNull();
    expect(result.current.portfolio).toBeNull();
    expect(result.current.strategy).toBeNull();
    expect(result.current.crossScreenCounts).toBeNull();
    expect(result.current.tradingReadStatus).toBe("denied");
    expect(result.current.error).toBe("Session expired or Meridian sign-in is required.");
  });

  it.each([
    ["the host fails", () => Promise.reject(refused("/api/workstation/session", 503))],
    ["the answer is empty", () => Promise.resolve(null as never)]
  ])("clears everything when the recheck cannot be completed because %s", async (_reason, answer) => {
    const { result } = await loaded();
    vi.mocked(api.getTradingWorkspace).mockRejectedValueOnce(refused("/api/workstation/trading"));
    vi.mocked(api.getSession).mockImplementationOnce(answer);

    await act(() => result.current.refreshTrading());

    expect(result.current.session).toBeNull();
    expect(result.current.portfolio).toBeNull();
    expect(result.current.error).toBe("Session expired or Meridian sign-in is required.");
  });

  it("clears everything when the recheck stays silent, including after the operator changed page", async () => {
    const { result, rerender } = await loaded();
    vi.useFakeTimers();
    vi.mocked(api.getTradingWorkspace).mockRejectedValueOnce(refused("/api/workstation/trading"));
    vi.mocked(api.getSession).mockImplementationOnce(() => new Promise<never>(() => undefined));
    await act(async () => { void result.current.refreshTrading(); await vi.advanceTimersByTimeAsync(0); });
    expect(result.current.portfolio).not.toBeNull();
    rerender({ activeWorkspace: "strategy" });

    // The page that is now open asks nothing again: its own reads are still fresh.
    vi.mocked(api.getSession).mockRejectedValue(refused("/api/workstation/session"));
    await act(async () => { await vi.advanceTimersByTimeAsync(SESSION_RECHECK_TIMEOUT_MS); });

    expect(result.current.session).toBeNull();
    expect(result.current.portfolio).toBeNull();
    expect(result.current.strategy).toBeNull();
  });

  it("does not reload every workspace on each page change when one status read keeps failing", async () => {
    vi.mocked(api.getSystemStatus).mockRejectedValue(refused("/api/status", 500));
    const { rerender } = await loaded();
    const before = workspaceReads().map((read) => vi.mocked(read).mock.calls.length);
    expect(before).toEqual([1, 1, 1, 1, 1, 1]);

    for (const activeWorkspace of ["portfolio", "strategy", "data", "reporting"] as const) {
      rerender({ activeWorkspace });
      await act(async () => { await Promise.resolve(); });
    }

    expect(workspaceReads().map((read) => vi.mocked(read).mock.calls.length)).toEqual(before);
    // The failed read itself is asked for again on each visit.
    expect(vi.mocked(api.getSystemStatus).mock.calls.length).toBeGreaterThan(1);
  });

  it("refreshes only the visited workspace once its figures are stale", async () => {
    const { rerender } = await loaded();
    const now = Date.now();
    vi.spyOn(Date, "now").mockReturnValue(now + 60_000);

    rerender({ activeWorkspace: "strategy" });
    await act(async () => { await Promise.resolve(); });

    expect(workspaceReads().map((read) => vi.mocked(read).mock.calls.length)).toEqual([2, 1, 1, 1, 1, 1]);
    expect(operatorApi.getCrossScreenCounts).toHaveBeenCalledTimes(2);
    vi.mocked(Date.now).mockRestore();
  });
});
