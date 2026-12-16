import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { ApiError } from "@/lib/api-errors";
import * as coveredCallApi from "@/lib/api/covered-call.api";
import { CoveredCallScreen } from "@/screens/covered-call-screen";
import { COVERED_CALL_CHAIN_DETAIL_PANEL_ID } from "@/screens/covered-call-screen.view-model";
import type { CoveredCallChainPreview, CoveredCallRunHandle, CoveredCallRunResult, CoveredCallRunSummary } from "@/lib/covered-call";

vi.mock("@/lib/api/covered-call.api", () => ({
  startCoveredCallBacktest: vi.fn(),
  getCoveredCallRunStatus: vi.fn(),
  getCoveredCallRunResult: vi.fn(),
  cancelCoveredCallRun: vi.fn(),
  previewCoveredCallChain: vi.fn(),
  listCoveredCallRuns: vi.fn()
}));

const chainPreview: CoveredCallChainPreview = {
  underlyingSymbol: "SPY",
  asOf: "2024-01-01",
  underlyingPrice: 500,
  totalContractsScanned: 2,
  filtersPassed: 1,
  candidates: [
    {
      strike: 505,
      expiration: "2024-02-16",
      daysToExpiration: 32,
      bid: 2.41,
      ask: 2.58,
      delta: 0.31,
      impliedVolatility: 0.22,
      openInterest: 1040,
      volume: 122,
      meetsAllFilters: true,
      rejectReason: null
    },
    {
      strike: 510,
      expiration: "2024-02-16",
      daysToExpiration: 32,
      bid: 1.71,
      ask: 1.95,
      delta: 0.42,
      impliedVolatility: null,
      openInterest: 84,
      volume: 12,
      meetsAllFilters: false,
      rejectReason: "Open interest below minimum"
    }
  ]
};

const completedRunResult: CoveredCallRunResult = {
  runId: "run-1",
  underlyingSymbol: "SPY",
  from: "2024-01-01",
  to: "2024-06-30",
  label: null,
  metrics: {
    cagr: 0.1,
    annualizedVolatility: 0.15,
    sharpeRatio: 0.7,
    sortinoRatio: 0.9,
    calmarRatio: 1.8,
    maxDrawdownPct: -0.05,
    winRate: 0.7,
    assignmentRate: 0.05,
    averageHoldingDays: 20,
    totalOptionTrades: 5,
    assignedTrades: 0,
    totalPremiumCollected: 1500,
    totalOptionPnl: 800,
    upCapture: 0.6,
    downCapture: 0.9,
    monthlyVar1Pct: -0.08,
    monthlyVar5Pct: -0.05,
    monthlyCVar5Pct: -0.06,
    returnSkewness: 0,
    returnKurtosis: 3,
    annualizedTurnover: 8
  },
  equityCurve: [],
  trades: [],
  openPositionsAtEnd: []
};

const completedRunWithTrades: CoveredCallRunResult = {
  ...completedRunResult,
  equityCurve: [
    { date: "2024-01-02", strategyEquity: 100000, underlyingEquity: 100000 },
    { date: "2024-03-28", strategyEquity: 104250, underlyingEquity: 103100 }
  ],
  trades: [
    {
      strike: 505,
      expiration: "2024-02-16",
      contracts: 2,
      multiplier: 100,
      entryDate: "2024-01-10",
      entryCredit: 2.35,
      exitDate: "2024-01-24",
      exitDebit: 0.75,
      exitReason: "TakeProfit",
      entryImpliedVolatility: 0.22,
      netPnlPerContract: 160,
      totalNetPnl: 320,
      holdingDays: 14,
      isWin: true,
      wasAssigned: false
    },
    {
      strike: 510,
      expiration: "2024-03-15",
      contracts: 1,
      multiplier: 100,
      entryDate: "2024-02-01",
      entryCredit: 1.9,
      exitDate: "2024-02-12",
      exitDebit: 3.3,
      exitReason: "Assigned",
      entryImpliedVolatility: null,
      netPnlPerContract: -140,
      totalNetPnl: -140,
      holdingDays: 11,
      isWin: false,
      wasAssigned: true
    }
  ]
};

const completedRunWithOpenPositions: CoveredCallRunResult = {
  ...completedRunResult,
  openPositionsAtEnd: [
    {
      positionId: "pos-505",
      strike: 505,
      expiration: "2024-02-16",
      contracts: 2,
      multiplier: 100,
      entryDate: "2024-01-10",
      entryCredit: 2.35,
      markToClose: 0.75,
      currentDelta: 0.31,
      currentDte: 21,
      unrealisedPnl: 320,
      premiumCaptured: 0.68
    },
    {
      positionId: "pos-510",
      strike: 510,
      expiration: "2024-03-15",
      contracts: 1,
      multiplier: 100,
      entryDate: "2024-02-01",
      entryCredit: 1.9,
      markToClose: 3.3,
      currentDelta: 0.42,
      currentDte: 44,
      unrealisedPnl: -140,
      premiumCaptured: 0.42
    }
  ]
};

const historicalRun: CoveredCallRunSummary = {
  runId: "run-history-1",
  underlyingSymbol: "SPY",
  from: "2024-01-01",
  to: "2024-06-30",
  label: "Income sleeve",
  status: "Completed",
  startedAt: "2024-07-01T14:05:00Z",
  endedAt: "2024-07-01T14:06:00Z",
  cagr: 0.1234,
  sharpeRatio: 1.42,
  winRate: 0.73
};

function renderCoveredCallScreen() {
  return render(
    <MemoryRouter>
      <CoveredCallScreen />
    </MemoryRouter>
  );
}

function fillRequiredRunFields() {
  fireEvent.change(screen.getByLabelText(/Min strike/i), { target: { value: "500" } });
  fireEvent.change(screen.getByLabelText(/Evidence reference declaration/i), {
    target: { value: "evidence://evidence-vault/ev-0123456789abcdef01234567" }
  });
}

describe("CoveredCallScreen", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(coveredCallApi.previewCoveredCallChain).mockResolvedValue(chainPreview);
    vi.mocked(coveredCallApi.listCoveredCallRuns).mockResolvedValue([]);
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("aborts the pending history request when the screen unmounts", async () => {
    let rejectHistory!: (reason: unknown) => void;
    vi.mocked(coveredCallApi.listCoveredCallRuns).mockReturnValueOnce(
      new Promise((_, reject) => { rejectHistory = reject; })
    );
    const { unmount } = renderCoveredCallScreen();
    const signal = vi.mocked(coveredCallApi.listCoveredCallRuns).mock.calls[0][1];
    expect(signal).toBeInstanceOf(AbortSignal);
    expect(signal?.aborted).toBe(false);

    unmount();

    expect(signal?.aborted).toBe(true);
    await act(async () => rejectHistory(new DOMException("Navigation cancelled", "AbortError")));
  });

  it("renders chain preview rows with keyboard selection and a linked detail panel", async () => {
    renderCoveredCallScreen();

    fireEvent.change(screen.getByLabelText(/Min strike/i), { target: { value: "500" } });

    await waitFor(() => {
      expect(coveredCallApi.previewCoveredCallChain).toHaveBeenCalled();
    });

    const passingRow = await screen.findByRole("row", {
      name: "Inspect SPY 505.00 call expiring 2024-02-16. Status Pass."
    });
    const rejectedRow = await screen.findByRole("row", {
      name: "Inspect SPY 510.00 call expiring 2024-02-16. Status Open interest below minimum."
    });

    expect(passingRow).toHaveAttribute("aria-controls", COVERED_CALL_CHAIN_DETAIL_PANEL_ID);
    expect(passingRow).toHaveAttribute("aria-selected", "true");
    expect(rejectedRow).toHaveAttribute("aria-controls", COVERED_CALL_CHAIN_DETAIL_PANEL_ID);
    expect(rejectedRow).toHaveAttribute("aria-expanded", "false");

    rejectedRow.focus();
    fireEvent.keyDown(rejectedRow, { key: "Enter" });

    expect(rejectedRow).toHaveAttribute("aria-selected", "true");
    expect(rejectedRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", {
      name: "Selected covered-call candidate: SPY 510.00 call expiring 2024-02-16"
    })).toBeInTheDocument();
    expect(screen.getByText("This contract is excluded by the current filter set: Open interest below minimum.")).toBeInTheDocument();
  });

  it("keeps the run action disabled until required parameters are valid", async () => {
    renderCoveredCallScreen();

    const runButton = screen.getByRole("button", { name: "Run covered-call backtest" });
    expect(runButton).toBeDisabled();
    expect(runButton).toHaveAttribute("title", "Minimum strike must be greater than zero.");
    expect(runButton).toHaveAttribute("aria-describedby", "covered-call-run-command-feedback");
    expect(screen.getByText("Cannot run yet: Minimum strike must be greater than zero.")).toBeInTheDocument();

    await act(async () => {
      fillRequiredRunFields();
    });

    await waitFor(() => {
      expect(runButton).not.toBeDisabled();
      expect(runButton).not.toHaveAttribute("title", "Minimum strike must be greater than zero.");
      expect(runButton).not.toHaveAttribute("aria-describedby");
    });
    expect(screen.queryByText("Cannot run yet: Minimum strike must be greater than zero.")).not.toBeInTheDocument();

    await waitFor(() => {
      expect(coveredCallApi.previewCoveredCallChain).toHaveBeenCalled();
    });
  });

  it("renders structured chain preview failure details", async () => {
    vi.mocked(coveredCallApi.previewCoveredCallChain).mockRejectedValueOnce(
      new ApiError({
        path: "/api/covered-call/preview",
        status: 503,
        detail: "Preview service unavailable",
        validationIssues: [
          {
            field: "underlyingSymbol",
            label: "underlyingSymbol",
            messages: ["Underlying symbol is not routable for option-chain preview."]
          }
        ]
      })
    );

    renderCoveredCallScreen();

    fireEvent.change(screen.getByLabelText(/Min strike/i), { target: { value: "500" } });

    await waitFor(() => {
      expect(screen.getByText("Chain preview failed: Preview service unavailable")).toBeInTheDocument();
    });

    const detailPanel = screen.getByLabelText("Covered-call candidate detail unavailable");
    expect(within(detailPanel).getByText("Preview service unavailable")).toBeInTheDocument();
    expect(within(detailPanel).getByText("Meridian service returned 503. Open diagnostics for technical details.")).toBeInTheDocument();
    expect(within(detailPanel).getByText("underlyingSymbol: Underlying symbol is not routable for option-chain preview.")).toBeInTheDocument();
  });

  it("renders VM-owned scoring controls and includes them in the backtest request", async () => {
    vi.mocked(coveredCallApi.startCoveredCallBacktest).mockResolvedValue({
      runId: "run-scoring",
      queuedAt: "2024-07-01T00:00:00Z"
    });

    renderCoveredCallScreen();

    expect(screen.queryByLabelText("Scoring mode")).not.toBeInTheDocument();
    const advancedToggle = screen.getByRole("button", { name: "Show advanced controls" });
    expect(advancedToggle).toHaveAttribute("aria-expanded", "false");
    fireEvent.click(advancedToggle);
    expect(screen.getByRole("button", { name: "Hide advanced controls" })).toHaveAttribute("aria-expanded", "true");

    const scoringMode = screen.getByLabelText("Scoring mode");
    const depthBonusWeight = screen.getByLabelText("Depth bonus weight");
    const acceptanceCriterion = screen.getByLabelText(/Operator acceptance criterion/i);
    const retainedEvidenceReference = screen.getByLabelText(/Evidence reference declaration/i);

    expect(scoringMode).toHaveAttribute("id", "cc-scoringMode");
    expect(scoringMode).toHaveAttribute("aria-describedby", "cc-scoringMode-help");
    expect(screen.getByText("Relative ranks candidates by liquidity, depth, and premium quality; Basic keeps the plain filter score.")).toBeInTheDocument();
    expect(depthBonusWeight).toHaveAttribute("id", "cc-depthBonusWeight");
    expect(depthBonusWeight).toHaveAttribute("aria-describedby", "cc-depthBonusWeight-help");
    expect(acceptanceCriterion).toHaveValue("Operator must review the covered-call backtest evidence before promotion.");
    expect(retainedEvidenceReference).toHaveValue("");

    await act(async () => {
      fillRequiredRunFields();
      fireEvent.change(scoringMode, { target: { value: "Basic" } });
      fireEvent.change(depthBonusWeight, { target: { value: "0.12" } });
      fireEvent.change(retainedEvidenceReference, { target: { value: "evidence://evidence-vault/ev-0123456789abcdef01234567" } });
    });
    await waitFor(() => expect(screen.getByRole("button", { name: "Run covered-call backtest" })).not.toBeDisabled());

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Run covered-call backtest" }));
    });

    expect(coveredCallApi.startCoveredCallBacktest).toHaveBeenCalledWith(expect.objectContaining({
      minStrike: 500,
      scoringMode: "Basic",
      depthBonusWeight: 0.12,
      operatorAcceptanceCriteria: ["Operator must review the covered-call backtest evidence before promotion."],
      retainedEvidenceReferences: ["evidence://evidence-vault/ev-0123456789abcdef01234567"]
    }));
  });

  async function openMetrics(result: CoveredCallRunResult) {
    vi.mocked(coveredCallApi.listCoveredCallRuns).mockResolvedValue([historicalRun]);
    vi.mocked(coveredCallApi.getCoveredCallRunResult).mockResolvedValue({ ...result, runId: historicalRun.runId });
    renderCoveredCallScreen();
    const row = await screen.findByRole("row", { name: "Reload covered-call run run-history-1 for SPY" });
    row.focus();
    fireEvent.keyDown(row, { key: "Enter" });
    const panel = await screen.findByLabelText("Covered call run metrics");
    return (name: string) => within(panel).getByText(name, { selector: "dt" }).nextElementSibling?.textContent;
  }

  it.each([0, 1])("distinguishes zero trades and %i observation(s) from measured rates", async (points) => {
    const read = await openMetrics({
      ...completedRunResult,
      equityCurve: completedRunWithTrades.equityCurve.slice(0, points),
      metrics: {
        ...completedRunResult.metrics, annualizedRiskAvailable: null, totalOptionTrades: 0,
        totalPremiumCollected: 0, totalOptionPnl: 0, winRate: 0, assignmentRate: 0, cagr: 0, sharpeRatio: 0,
        sortinoRatio: 0, upCapture: 1, downCapture: 1, maxDrawdownPct: 0
      }
    });
    expect(read("Total trades")).toBe("0");
    for (const label of ["Win rate", "Assignment rate", "CAGR", "Sharpe", "Sortino", "Up capture", "Down capture"]) {
      expect(read(label)).toBe("Not available");
    }
    expect(read("Max DD")).toBe(points ? "0.00%" : "Not available");
    expect(screen.getByText(/Trade rates require a completed option trade/)).toBeVisible();
    expect(screen.getByText(/Return ratios require two daily equity observations/)).toBeVisible();
  });

  it.each([null, false])("retains measured zeros and full capture with evidence (annualized risk %s)", async (available) => {
    const read = await openMetrics({
      ...completedRunWithTrades,
      trades: [{ ...completedRunWithTrades.trades[1], exitReason: "StopLoss", wasAssigned: false }],
      metrics: {
        ...completedRunWithTrades.metrics, annualizedRiskAvailable: available, totalOptionTrades: 1,
        totalOptionPnl: -140, totalPremiumCollected: 190,
        winRate: 0, assignmentRate: 0, sortinoRatio: 0, upCapture: 1, downCapture: 0
      }
    });
    expect(read("Total trades")).toBe("1");
    expect(read("Win rate")).toBe("0.00%");
    expect(read("Assignment rate")).toBe("0.00%");
    expect(read("Up capture")).toBe("100.00%");
    expect(read("Down capture")).toBe("0.00%");
    expect(read("Sortino")).toBe("0.00");
    expect(screen.getByText(/A reported Sortino of zero/)).toBeVisible();
    expect(read("CAGR")).toBe(available === false ? "Not available" : "10.00%");
    expect(read("Sharpe")).toBe(available === false ? "Not available" : "0.70");
    expect(screen.queryByText(/Trade rates require/)).not.toBeInTheDocument();
    const chart = screen.getByRole("table", { name: "Covered-call equity chart data" });
    expect(within(chart).getByRole("row", { name: /Underlying-only benchmark/ }))
      .toHaveTextContent("Day-end portfolio equity before the option overlay.");
    expect(chart).not.toHaveTextContent(/initial underlying price/i);
  });

  it.each([
    { benchmark: [100, 100], up: false, down: false },
    { benchmark: [100, 105], up: true, down: false },
    { benchmark: [100, 95], up: false, down: true },
    { benchmark: [100, 95, 100], up: true, down: true },
    { benchmark: [0, 95], up: false, down: false }
  ])("requires evidence for unit capture in either direction ($benchmark)", async ({ benchmark, up, down }) => {
    const read = await openMetrics({
      ...completedRunResult,
      equityCurve: benchmark.map((value, index) => ({
        date: `2024-01-0${index + 1}`, strategyEquity: value, underlyingEquity: value
      })),
      metrics: { ...completedRunResult.metrics, upCapture: 1, downCapture: 1 }
    });
    expect(read("Up capture")).toBe(up ? "100.00%" : "Not available");
    expect(read("Down capture")).toBe(down ? "100.00%" : "Not available");
  });

  it("keeps a one-day opening loss when annualized risk is unavailable", async () => {
    const read = await openMetrics({
      ...completedRunResult,
      equityCurve: [{ date: "2024-01-02", strategyEquity: -5, underlyingEquity: 100 }],
      metrics: { ...completedRunResult.metrics, annualizedRiskAvailable: false, maxDrawdownPct: 1.05 }
    });
    expect(read("Max DD")).toBe("105.00%");
    expect(read("Sharpe")).toBe("Not available");
  });

  it("does not label zero volatility or invalid trade fractions as measured outcomes", async () => {
    const read = await openMetrics({
      ...completedRunWithTrades,
      metrics: { ...completedRunWithTrades.metrics, winRate: -0.01, assignmentRate: 1.01,
        annualizedRiskAvailable: true, annualizedVolatility: 0, sharpeRatio: 0 }
    });
    expect(read("Sharpe")).toBe("Not available");
    expect(read("CAGR")).toBe("10.00%");
    expect(read("Win rate")).toBe("Not available");
    expect(read("Assignment rate")).toBe("Not available");
  });

  it.each([-1, 0.25, Number.NaN])("withholds invalid trade counts and dependent rates (%s)", async (totalOptionTrades) => {
    const read = await openMetrics({
      ...completedRunResult, metrics: { ...completedRunResult.metrics, totalOptionTrades }
    });
    expect(read("Total trades")).toBe("Not available");
    expect(read("Win rate")).toBe("Not available");
    expect(read("Assignment rate")).toBe("Not available");
  });

  it("renders previous runs through dense-table rows and reloads a run from keyboard selection", async () => {
    vi.mocked(coveredCallApi.listCoveredCallRuns).mockResolvedValue([historicalRun]);
    vi.mocked(coveredCallApi.getCoveredCallRunResult).mockResolvedValue({
      ...completedRunResult,
      runId: historicalRun.runId,
      underlyingSymbol: historicalRun.underlyingSymbol
    });

    renderCoveredCallScreen();

    const historyTable = await screen.findByRole("table", { name: "Previous covered-call runs" });
    const historyRow = await screen.findByRole("row", {
      name: "Reload covered-call run run-history-1 for SPY"
    });

    expect(historyTable).toBeInTheDocument();
    expect(historyRow).toHaveAttribute("tabindex", "0");
    expect(screen.getByText("Jul 1, 2024, 14:05 UTC")).toBeInTheDocument();
    expect(screen.getByText("12.3%")).toBeInTheDocument();
    expect(screen.getByText("1.42")).toBeInTheDocument();

    historyRow.focus();
    fireEvent.keyDown(historyRow, { key: "Enter" });

    await waitFor(() => {
      expect(coveredCallApi.getCoveredCallRunResult).toHaveBeenCalledWith("run-history-1");
    });
    await screen.findByRole("navigation", { name: "Covered-call results next workflow" });
    expect(historyRow).toHaveAttribute("aria-selected", "true");
  });

  it("renders structured history-load diagnostics when previous runs fail to load", async () => {
    vi.mocked(coveredCallApi.listCoveredCallRuns).mockRejectedValue(new ApiError({
      path: "/api/covered-call/runs?limit=50",
      status: 503,
      title: "History store unavailable",
      detail: "Covered-call run history is temporarily offline."
    }));

    renderCoveredCallScreen();

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Previous covered-call runs failed to load: Covered-call run history is temporarily offline.");
    expect(within(alert).getByText("Meridian service returned 503. Open diagnostics for technical details.")).toBeInTheDocument();
    expect(within(alert).getByText("History store unavailable")).toBeInTheDocument();
  });

  it("renders submitting progress and a disabled cancel reason while the engine accepts the run", async () => {
    vi.mocked(coveredCallApi.startCoveredCallBacktest).mockReturnValue(new Promise<CoveredCallRunHandle>(() => {}));
    renderCoveredCallScreen();

    await act(async () => {
      fillRequiredRunFields();
    });
    await waitFor(() => expect(screen.getByRole("button", { name: "Run covered-call backtest" })).not.toBeDisabled());
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Run covered-call backtest" }));
    });

    expect(await screen.findByText("Submitting backtest")).toBeInTheDocument();
    expect(screen.getByText("Submitting covered-call run request to the strategy engine.")).toBeInTheDocument();
    expect(screen.getByRole("progressbar")).toHaveAttribute("aria-valuetext", "Submitting covered-call run request.");
    expect(screen.getByRole("progressbar")).toHaveAttribute("aria-busy", "true");

    const cancelButton = screen.getByRole("button", { name: "Cancel covered-call backtest run" });
    expect(cancelButton).toBeDisabled();
    expect(cancelButton).toHaveAttribute("title", "Run ID is not available until the engine accepts the request.");
    expect(cancelButton).toHaveAttribute("aria-describedby", "covered-call-cancel-command-feedback");
    expect(screen.getByText("Run ID is not available until the engine accepts the request.")).toBeInTheDocument();

    const backButton = screen.getByRole("button", { name: "Back" });
    expect(backButton).toBeDisabled();
    expect(backButton).toHaveAttribute(
      "title",
      "Wait until the strategy engine accepts the backtest request before leaving run progress."
    );
    expect(screen.getByRole("button", { name: "1. Configure" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "1. Configure" })).toHaveAttribute(
      "aria-describedby",
      "covered-call-stage-navigation-feedback"
    );
    expect(screen.getByRole("button", { name: "2. Run" })).toHaveAttribute("aria-current", "step");
    expect(screen.getByRole("button", { name: "3. Results" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "3. Results" })).toHaveAttribute(
      "aria-describedby",
      "covered-call-stage-navigation-feedback"
    );
    expect(screen.getByText("Wait until the strategy engine accepts the backtest request before leaving run progress.")).toBeInTheDocument();
    expect(screen.getByText("Submitting backtest")).toBeInTheDocument();
  });

  it("requires confirmation before cancelling an accepted covered-call run", async () => {
    vi.mocked(coveredCallApi.startCoveredCallBacktest).mockResolvedValue({
      runId: "run-1",
      queuedAt: "2024-07-01T00:00:00Z"
    });
    vi.mocked(coveredCallApi.cancelCoveredCallRun).mockResolvedValue({
      runId: "run-1",
      phase: "Cancelled",
      percentComplete: 0,
      currentBacktestDate: null,
      failureMessage: null
    });

    renderCoveredCallScreen();

    await act(async () => {
      fillRequiredRunFields();
    });
    await waitFor(() => expect(screen.getByRole("button", { name: "Run covered-call backtest" })).not.toBeDisabled());
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Run covered-call backtest" }));
    });

    const cancelButton = await screen.findByRole("button", { name: "Cancel covered-call backtest run" });
    expect(cancelButton).not.toBeDisabled();

    await act(async () => {
      fireEvent.click(cancelButton);
    });

    expect(coveredCallApi.cancelCoveredCallRun).not.toHaveBeenCalled();
    expect(screen.getByRole("button", {
      name: "Confirm cancel covered-call backtest run run-1. This stops the active backtest request."
    })).toBeInTheDocument();
    expect(screen.getByText("Cancel confirmation pending. Confirm cancel stops this covered-call backtest run.")).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", {
        name: "Confirm cancel covered-call backtest run run-1. This stops the active backtest request."
      }));
    });

    await waitFor(() => {
      expect(coveredCallApi.cancelCoveredCallRun).toHaveBeenCalledWith("run-1");
    });
  });

  it("renders results workflow handoffs after a completed run", async () => {
    vi.mocked(coveredCallApi.startCoveredCallBacktest).mockResolvedValue({
      runId: "run-1",
      queuedAt: "2024-07-01T00:00:00Z"
    });
    vi.mocked(coveredCallApi.getCoveredCallRunStatus).mockResolvedValue({
      runId: "run-1",
      phase: "Completed",
      percentComplete: 1,
      currentBacktestDate: null,
      failureMessage: null
    });
    vi.mocked(coveredCallApi.getCoveredCallRunResult).mockResolvedValue(completedRunResult);

    renderCoveredCallScreen();

    await act(async () => {
      fillRequiredRunFields();
    });
    await waitFor(() => expect(screen.getByRole("button", { name: "Run covered-call backtest" })).not.toBeDisabled());
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Run covered-call backtest" }));
    });

    await act(async () => {
      await Promise.resolve();
    });
    expect(coveredCallApi.startCoveredCallBacktest).toHaveBeenCalledTimes(1);

    expect(await screen.findByRole("navigation", { name: "Covered-call results next workflow" }, { timeout: 3000 })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Validate live quote evidence for SPY" })).toHaveAttribute(
      "href",
      "/data/quotes?symbol=SPY"
    );
    expect(screen.getByRole("link", { name: "Open Strategy Designer to refine covered-call payoff" })).toHaveAttribute(
      "href",
      "/strategy/designer"
    );
    expect(screen.getByRole("link", { name: "Open report packs to package covered-call run evidence" })).toHaveAttribute(
      "href",
      "/reporting/report-packs"
    );
  });

  it("renders completed trade timeline as selectable dense rows with a linked detail inspector", async () => {
    vi.mocked(coveredCallApi.listCoveredCallRuns).mockResolvedValue([historicalRun]);
    vi.mocked(coveredCallApi.getCoveredCallRunResult).mockResolvedValue(completedRunWithTrades);

    renderCoveredCallScreen();

    const historyRow = await screen.findByRole("row", {
      name: "Reload covered-call run run-history-1 for SPY"
    });
    fireEvent.click(historyRow);

    const tradeTable = await screen.findByRole("treegrid", { name: "SPY covered-call trade timeline" });
    const firstTrade = await screen.findByRole("row", {
      name: "Inspect SPY trade 1, entry 2024-01-10, exit 2024-01-24, strike 505.00, P&L 320.00, status Closed gain."
    });
    const assignedTrade = await screen.findByRole("row", {
      name: "Inspect SPY trade 2, entry 2024-02-01, exit 2024-02-12, strike 510.00, P&L -140.00, status Assigned."
    });

    expect(tradeTable).toBeInTheDocument();
    expect(within(tradeTable).getByRole("columnheader", { name: "Status" })).toBeInTheDocument();
    expect(within(tradeTable).getByText("Closed gain")).toBeInTheDocument();
    expect(firstTrade).toHaveAttribute("aria-selected", "true");
    expect(firstTrade).toHaveAttribute("aria-controls", "covered-call-trade-detail");
    expect(screen.getByRole("region", {
      name: "Selected covered-call trade 1: SPY 505.00 call"
    })).toBeInTheDocument();

    assignedTrade.focus();
    fireEvent.keyDown(assignedTrade, { key: "Enter" });

    expect(assignedTrade).toHaveAttribute("aria-selected", "true");
    expect(assignedTrade).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", {
      name: "Selected covered-call trade 2: SPY 510.00 call"
    })).toBeInTheDocument();
    expect(screen.getByText("Take profit")).toBeInTheDocument();
    expect(screen.getByText("Assigned; exit reason Assigned; -140.00 total net P&L.")).toBeInTheDocument();

    const equityChart = screen.getByRole("img", { name: "Covered-call strategy versus underlying equity curve" });
    expect(equityChart).toHaveAccessibleDescription(/2 points from 2024-01-02 to 2024-03-28\. Final strategy equity 104,250\.00/);
    const equityTable = screen.getByRole("table", { name: "Covered-call strategy versus underlying equity curve data" });
    expect(within(equityTable).getByRole("row", { name: /^2024-03-28 104,250\.00 103,100\.00$/ })).toBeInTheDocument();
  });

  it("renders payoff position controls and updates the selected short-call diagram", async () => {
    vi.mocked(coveredCallApi.listCoveredCallRuns).mockResolvedValue([historicalRun]);
    vi.mocked(coveredCallApi.getCoveredCallRunResult).mockResolvedValue(completedRunWithOpenPositions);

    renderCoveredCallScreen();

    fireEvent.click(await screen.findByRole("row", {
      name: "Reload covered-call run run-history-1 for SPY"
    }));

    const firstPosition = await screen.findByRole("button", {
      name: "Selected SPY 505.00 call expiring 2024-02-16 payoff diagram"
    });
    const secondPosition = screen.getByRole("button", {
      name: "Select SPY 510.00 call expiring 2024-03-15 payoff diagram"
    });

    expect(firstPosition).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("group", { name: "SPY 505.00 short-call payoff diagram" })).toBeInTheDocument();
    expect(screen.getByText("2 x 505.00 call expiring 2024-02-16 - short-call break-even about $507.35")).toBeInTheDocument();

    fireEvent.click(secondPosition);

    expect(await screen.findByRole("button", {
      name: "Selected SPY 510.00 call expiring 2024-03-15 payoff diagram"
    })).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("group", { name: "SPY 510.00 short-call payoff diagram" })).toBeInTheDocument();
    expect(screen.getByText("1 x 510.00 call expiring 2024-03-15 - short-call break-even about $511.90")).toBeInTheDocument();
  });

  it("renders structured run-reload diagnostics when a cached result cannot be reopened", async () => {
    vi.mocked(coveredCallApi.listCoveredCallRuns).mockResolvedValue([historicalRun]);
    vi.mocked(coveredCallApi.getCoveredCallRunResult).mockRejectedValue(new ApiError({
      path: "/api/covered-call/runs/run-history-1/result",
      status: 410,
      title: "Cached result expired",
      detail: "Run completed but the cached result has expired."
    }));

    renderCoveredCallScreen();

    fireEvent.click(await screen.findByRole("row", {
      name: "Reload covered-call run run-history-1 for SPY"
    }));

    const alert = await screen.findByText("Backtest issue");
    const banner = alert.closest("div")?.parentElement;
    expect(screen.getByText("Run completed but the cached result has expired.")).toBeInTheDocument();
    expect(screen.getByText("Meridian service returned 410. Open diagnostics for technical details.")).toBeInTheDocument();
    expect(screen.getByText("Cached result expired")).toBeInTheDocument();
    expect(banner).toBeInTheDocument();
  });
});
