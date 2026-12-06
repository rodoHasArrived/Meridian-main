import { act, render, renderHook, screen, waitFor, within } from "@testing-library/react";
import { buildStrategyInterventionPreview } from "@/test/strategy-intervention-preview";
import { buildSuccessfulVerifiedOperationOutcome } from "@/test/verified-operation-outcome";
import { VALUE_STATE_LABELS } from "@/lib/format";
import {
  buildInterventionPreviewDisplay,
  interventionConfirmBlock,
  interventionPreviewFailureText,
  loadInterventionPreview,
  readStrategyInterventionPreview
} from "./trading-screen.intervention-preview";
import { StrategyInterventionPreviewPanel } from "./trading-screen.intervention-preview.view";
import { useTradingConfirmViewModel, type TradingConfirmServices } from "./trading-screen.view-model";

function services(overrides: Partial<TradingConfirmServices> = {}): TradingConfirmServices {
  return {
    cancelOrder: vi.fn(), cancelAllOrders: vi.fn(), closePosition: vi.fn(), updateExecutionCircuitBreaker: vi.fn(),
    getStrategyInterventionPreview: vi.fn().mockResolvedValue(buildStrategyInterventionPreview()),
    pauseStrategy: vi.fn().mockResolvedValue(buildSuccessfulVerifiedOperationOutcome()),
    stopStrategy: vi.fn().mockResolvedValue(buildSuccessfulVerifiedOperationOutcome()),
    ...overrides
  };
}

afterEach(() => vi.unstubAllGlobals());

describe("intervention preview display", () => {
  it("groups effects and builds order and position rows", () => {
    const display = buildInterventionPreviewDisplay(buildStrategyInterventionPreview());
    expect(display.statusText).toBe("Running");
    expect(display.runText).toBe("run-paper-7 (paper run)");
    expect(display.will).toEqual(["The run is closed to new orders and ends."]);
    expect(display.willNot).toHaveLength(1);
    expect(display.blocks).toEqual(["A paper run is not recorded as completed while it has working orders. Cancel them first."]);
    expect(display.orders.rows).toEqual([{ orderId: "ord-1", symbol: "MSFT", side: "Buy", type: "Limit", remainingText: "60 of 100", limitText: "414.20", status: "Partially filled" }]);
    expect(display.positions.rows).toEqual([{ symbol: "AAPL", quantityText: "-25" }]);
    expect(display.authorizationText).toBeNull();
    expect(display.refusal).toBeNull();
  });

  it("reports withheld rows, a market order without a limit and the live authorization", () => {
    const base = buildStrategyInterventionPreview();
    const display = buildInterventionPreviewDisplay({
      ...base,
      runMode: "Live",
      workingOrders: { ...base.workingOrders, withheldCount: 2, orders: [{ ...base.workingOrders.orders[0], type: "Market", limitPrice: null }] },
      authorization: { state: "Active", detail: "The live authorization retained for this run is in force." }
    });
    expect(display.orders.withheldText).toBe("2 order(s) are not shown because your access does not cover their account.");
    expect(display.orders.rows[0].limitText).toBe(VALUE_STATE_LABELS.notApplicable);
    expect(display.authorizationText).toBe("Active. The live authorization retained for this run is in force.");
  });

  it("never turns an unreadable source into zero rows with a zero count", () => {
    const base = buildStrategyInterventionPreview();
    const preview = {
      ...base,
      workingOrders: { ...base.workingOrders, state: "unavailable" as const, count: null, withheldCount: null, orders: [], detail: "The order manager is not active, so open orders could not be read." },
      positions: { ...base.positions, state: "unavailable" as const, count: null, positions: [], detail: "No portfolio is registered for this run on this host. Its positions are unknown, not flat." },
      authorization: { state: "unavailable" as const, detail: "The retained live authorization could not be read." }
    };
    const display = buildInterventionPreviewDisplay(preview);
    expect(display.orders).toEqual({ detail: "The order manager is not active, so open orders could not be read.", rows: [], withheldText: null });
    expect(display.positions.detail).toContain("unknown, not flat");
    expect(display.authorizationText).toBe("The retained live authorization could not be read.");

    render(<StrategyInterventionPreviewPanel load={{ status: "loaded", preview }} />);
    const panel = screen.getByRole("region", { name: "What this command will affect" });
    expect(within(panel).getByText("The order manager is not active, so open orders could not be read.")).toBeInTheDocument();
    expect(within(panel).queryByRole("table")).not.toBeInTheDocument();
    expect(panel.textContent).not.toMatch(/\b0 (open )?(order|position)/);
  });

  it("never holds the confirm button: not while loading, after a failed load, or on an expected refusal", () => {
    expect(interventionConfirmBlock(undefined)).toBeNull();
    expect(interventionConfirmBlock({ status: "loading" })).toBeNull();
    expect(interventionConfirmBlock({ status: "failed", message: "down" })).toBeNull();
    expect(interventionConfirmBlock({ status: "loaded", preview: buildStrategyInterventionPreview() })).toBeNull();
    expect(interventionConfirmBlock({
      status: "loaded",
      preview: buildStrategyInterventionPreview({ commandAccepted: false, commandRefusal: "The strategy has no open run to pause." })
    })).toBeNull();
  });

  it("turns a failed read into a failed state with the service's reason", async () => {
    await expect(loadInterventionPreview(() => Promise.reject(new Error("Strategy lifecycle is not active.")))).resolves
      .toEqual({ status: "failed", message: "Strategy lifecycle is not active." });
    expect(interventionPreviewFailureText("Strategy lifecycle is not active."))
      .toBe("The preview could not be loaded: Strategy lifecycle is not active. The command can still be sent; nothing is known about open orders or positions.");
  });

  it("requests the preview for the action and rejects a body that is not a preview", async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify(buildStrategyInterventionPreview()), { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);
    await expect(readStrategyInterventionPreview("strat 1", "stop")).resolves.toMatchObject({ runId: "run-paper-7" });
    expect(fetchMock.mock.calls[0][0]).toBe("/api/strategies/strat%201/intervention-preview?action=stop");

    fetchMock.mockResolvedValue(new Response(JSON.stringify({ strategyId: "strat 1", error: "Strategy is not registered." }), { status: 404 }));
    await expect(readStrategyInterventionPreview("strat 1", "pause")).rejects.toThrow("Strategy is not registered.");
    fetchMock.mockResolvedValue(new Response("{}", { status: 200 }));
    await expect(readStrategyInterventionPreview("strat 1", "pause")).rejects.toThrow("could not read");
  });
});

describe("pause and stop confirmation with a preview", () => {
  it("lets a stop be sent before the preview has answered", async () => {
    const api = services({ getStrategyInterventionPreview: vi.fn().mockReturnValue(new Promise(() => undefined)) });
    const { result } = renderHook(() => useTradingConfirmViewModel({ services: api }));
    act(() => result.current.openConfirm({ kind: "stop-strategy", strategyId: "strat-1" }));
    expect(result.current.state.interventionPreview?.status).toBe("loading");
    act(() => result.current.setReviewAcknowledged(true));
    expect(result.current.canConfirm).toBe(true);
    await act(async () => result.current.executeConfirm());
    expect(api.stopStrategy).toHaveBeenCalledWith("strat-1");
  });

  it("loads the preview on open and allows confirmation once it is acknowledged", async () => {
    const api = services();
    const { result } = renderHook(() => useTradingConfirmViewModel({ services: api }));
    act(() => result.current.openConfirm({ kind: "stop-strategy", strategyId: "strat-1" }));
    expect(result.current.canConfirm).toBe(false);
    expect(result.current.confirmDisabledReason).toBe("Review and acknowledge the trading action before confirming.");
    await waitFor(() => expect(result.current.state.interventionPreview?.status).toBe("loaded"));
    expect(api.getStrategyInterventionPreview).toHaveBeenCalledWith("strat-1", "stop");
    act(() => result.current.setReviewAcknowledged(true));
    expect(result.current.canConfirm).toBe(true);
    await act(async () => result.current.executeConfirm());
    expect(api.stopStrategy).toHaveBeenCalledWith("strat-1");
    expect(result.current.state.result?.status).toBe("Completed");
  });

  it("shows an expected refusal but still lets the command be sent", async () => {
    const api = services({
      getStrategyInterventionPreview: vi.fn().mockResolvedValue(buildStrategyInterventionPreview({ commandAccepted: false, commandRefusal: "The strategy has no open run to pause." }))
    });
    const { result } = renderHook(() => useTradingConfirmViewModel({ services: api }));
    act(() => result.current.openConfirm({ kind: "pause-strategy", strategyId: "strat-1" }));
    await waitFor(() => expect(result.current.state.interventionPreview?.status).toBe("loaded"));
    act(() => result.current.setReviewAcknowledged(true));
    expect(result.current.canConfirm).toBe(true);
    await act(async () => result.current.executeConfirm());
    expect(api.pauseStrategy).toHaveBeenCalledWith("strat-1");
  });

  it("keeps the command available when the preview cannot be loaded", async () => {
    const api = services({ getStrategyInterventionPreview: vi.fn().mockRejectedValue(new Error("Strategy lifecycle is not active.")) });
    const { result } = renderHook(() => useTradingConfirmViewModel({ services: api }));
    act(() => result.current.openConfirm({ kind: "pause-strategy", strategyId: "strat-1" }));
    await waitFor(() => expect(result.current.state.interventionPreview).toEqual({ status: "failed", message: "Strategy lifecycle is not active." }));
    expect(result.current.errorPanel).toBeNull();
    act(() => result.current.setReviewAcknowledged(true));
    expect(result.current.canConfirm).toBe(true);
    await act(async () => result.current.executeConfirm());
    expect(api.pauseStrategy).toHaveBeenCalledWith("strat-1");
  });

  it("does not attach a preview that arrives after the confirmation is closed", async () => {
    let resolve!: (value: ReturnType<typeof buildStrategyInterventionPreview>) => void;
    const api = services({ getStrategyInterventionPreview: vi.fn().mockImplementation(() => new Promise((done) => { resolve = done; })) });
    const { result } = renderHook(() => useTradingConfirmViewModel({ services: api }));
    act(() => result.current.openConfirm({ kind: "stop-strategy", strategyId: "strat-1" }));
    act(() => result.current.closeConfirm());
    await act(async () => resolve(buildStrategyInterventionPreview()));
    expect(result.current.open).toBe(false);
    expect(result.current.state.interventionPreview).toBeUndefined();
  });
});

describe("StrategyInterventionPreviewPanel", () => {
  it("shows the blocking condition, the effect groups, the order table and signed positions", () => {
    render(<StrategyInterventionPreviewPanel load={{ status: "loaded", preview: buildStrategyInterventionPreview({ warnings: ["1 open order(s) name this strategy but not its current run."] }) }} />);
    expect(within(screen.getByRole("alert", { name: "Conditions that prevent a clean outcome" })).getByText(/not recorded as completed while it has working orders/)).toBeInTheDocument();
    expect(within(screen.getByRole("list", { name: "This will" })).getByText("The run is closed to new orders and ends.")).toBeInTheDocument();
    expect(within(screen.getByRole("list", { name: "This will not" })).getByText(/does not cancel the 1 order/)).toBeInTheDocument();
    const table = screen.getByRole("table", { name: "Open orders for this run" });
    expect(within(table).getByText("MSFT")).toBeInTheDocument();
    expect(within(table).getByText("60 of 100")).toBeInTheDocument();
    expect(within(table).getByText("Partially filled")).toBeInTheDocument();
    expect(within(screen.getByRole("list", { name: "Open positions for this run" })).getByText("AAPL -25")).toBeInTheDocument();
    expect(screen.getByText("run-paper-7 (paper run)")).toBeInTheDocument();
    expect(within(screen.getByRole("list", { name: "Preview warnings" })).getByText(/name this strategy but not its current run/)).toBeInTheDocument();
    expect(screen.queryByText("Live authorization")).not.toBeInTheDocument();
  });

  it("states the refusal and the load failure in words", () => {
    const { rerender } = render(<StrategyInterventionPreviewPanel load={{ status: "loaded", preview: buildStrategyInterventionPreview({ commandAccepted: false, commandRefusal: "The strategy has no open run to pause." }) }} />);
    expect(screen.getByText("The strategy has no open run to pause.")).toBeInTheDocument();
    rerender(<StrategyInterventionPreviewPanel load={{ status: "failed", message: "Strategy lifecycle is not active." }} />);
    expect(screen.getByRole("status")).toHaveTextContent("The preview could not be loaded: Strategy lifecycle is not active. The command can still be sent; nothing is known about open orders or positions.");
  });
});
