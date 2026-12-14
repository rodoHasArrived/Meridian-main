import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { describe, expect, it } from "vitest";
import type { StrategyBuilderBacktestResponse, StrategyBuilderTrade, StrategyDefinition } from "@/types";
import {
  BacktestDrawdownChart,
  BlockedSignals,
  DataCoverageStrip,
  SignalChartCard,
  SweepHeatmap,
  TradeDistribution,
  WalkForwardBars
} from "./strategy-builder-charts";

const definition = {
  instruments: [{ alias: "A", symbol: "AAA", constants: {} }, { alias: "B", symbol: "BBB", constants: {} }],
  parameters: { entry_z: 2, exit_z: 0.5 },
  rules: [{ name: "into_a", entry: "z > entry_z" }, { name: "into_b", entry: "z < -entry_z" }]
} as unknown as StrategyDefinition;

const violations = (audit: Awaited<ReturnType<typeof axe>>) =>
  audit.violations.map((violation) => `${violation.id}: ${violation.nodes.map((node) => node.target.join(" ")).join(", ")}`);

function trade(patch: Partial<StrategyBuilderTrade>): StrategyBuilderTrade {
  return {
    rule: "into_a", status: "Closed", entryDate: "2024-01-03", exitDate: "2024-01-04", exitReason: "z_reverted", closedDate: "2024-01-05",
    holdingDays: 1, notional: 1000, relativePnl: 12, commissions: 2, legs: [], return: 0.012, ...patch
  };
}

const result: StrategyBuilderBacktestResponse = {
  validation: { isRunnable: true, diagnostics: [] },
  seriesNames: ["spread", "z"],
  trades: [trade({}), trade({ rule: "into_b", entryDate: "2024-01-05", exitDate: "2024-01-08", closedDate: "2024-01-08", relativePnl: -5, return: -0.005, exitReason: "stop_loss" })],
  daily: {
    dates: ["2024-01-02", "2024-01-03", "2024-01-04", "2024-01-05", "2024-01-08"],
    series: { spread: [10, 12, 9, 4, 8], z: [0.2, 2.3, 0.1, -2.4, null] },
    closes: { A: [25, 25.2, 25.1, null, 25.4], B: [24, 24.1, 24.3, 24.2, 24] }
  }
};

describe("SignalChartCard", () => {
  it("draws the entry series with its thresholds and trade markers over each instrument's close", async () => {
    const user = userEvent.setup();
    const { container } = render(<SignalChartCard result={result} definition={definition} />);
    const card = within(screen.getByTestId("strategy-builder-signal-chart"));

    expect(card.getByRole("checkbox", { name: "Draw z" })).toBeChecked();
    expect(card.getByRole("checkbox", { name: "Draw spread" })).not.toBeChecked();
    const chart = card.getByRole("img", { name: "Signal chart with trade entries and exits" });
    expect(chart).toHaveAccessibleDescription(/2 trade entries and 2 exits are marked\./);
    expect([...container.querySelectorAll("[data-threshold]")].map((node) => node.getAttribute("data-threshold"))).toEqual(["entry_z = 2", "-entry_z = -2"]);
    expect(container.querySelectorAll("[data-chart-markers] polygon")).toHaveLength(4);
    expect(card.getByRole("table", { name: "Trades marked on the signal chart, with z on the day" })).toBeInTheDocument();
    expect(card.getByRole("img", { name: "A · AAA close" })).toHaveAccessibleDescription(/1 day without a bar is a gap in the line\./);
    expect(card.getByText(/with gaps on the 1 day it printed no bar/)).toBeInTheDocument();

    // A second series joins the first on the same axis.
    await user.click(card.getByRole("checkbox", { name: "Draw spread" }));
    expect(container.querySelectorAll("[data-series='spread'], [data-series='z']")).toHaveLength(2);

    // Thresholds: mirror off, another parameter on, then removed.
    await user.click(card.getByRole("checkbox", { name: "Also draw entry_z at its negative value" }));
    expect(container.querySelectorAll("[data-threshold]")).toHaveLength(1);
    await user.selectOptions(card.getByLabelText("Parameter"), "exit_z");
    await user.click(card.getByRole("button", { name: "Add threshold line" }));
    expect(container.querySelector("[data-threshold='exit_z = 0.5']")).not.toBeNull();
    await user.click(card.getByRole("button", { name: "Remove the exit_z threshold line" }));
    expect(container.querySelector("[data-threshold='exit_z = 0.5']")).toBeNull();
  });

  it("reads one day out when the crosshair is moved with the keyboard", async () => {
    const user = userEvent.setup();
    render(<SignalChartCard result={result} definition={definition} />);
    const readout = screen.getByTestId("strategy-builder-signal-readout");
    expect(readout).toHaveTextContent("Point at the chart");
    screen.getAllByRole("slider")[0]!.focus();
    await user.keyboard("{Home}{ArrowRight}");
    expect(readout).toHaveTextContent("2024-01-03 · z 2.3 · A close 25.20 · B close 24.10 · into_a entered on 2024-01-03");
    await user.keyboard("{ArrowRight}{ArrowRight}");
    expect(readout).toHaveTextContent("A close no bar");
  });

  it("says why there is no chart when the result carries no daily series", () => {
    render(<SignalChartCard result={{ ...result, daily: null }} definition={definition} />);
    expect(screen.getByText(/carries no day-by-day series/)).toBeInTheDocument();
    expect(screen.queryByRole("img")).not.toBeInTheDocument();
  });

  it("still draws without the run's definition, with no thresholds to offer", () => {
    render(<SignalChartCard result={result} definition={null} />);
    expect(screen.getByRole("checkbox", { name: "Draw spread" })).toBeChecked();
    expect(screen.getByLabelText("Parameter")).toBeDisabled();
    expect(screen.getByRole("img", { name: "A close" })).toBeInTheDocument();
  });

  it("has no detectable accessibility violations", async () => {
    const { container } = render(<SignalChartCard result={result} definition={definition} />);
    expect(violations(await axe(container))).toEqual([]);
  });
});

describe("BacktestDrawdownChart", () => {
  it("draws strategy and baseline drawdown with a table alternative", () => {
    render(<BacktestDrawdownChart equity={[
      { date: "2024-01-02", equity: 100, baselineEquity: 100 }, { date: "2024-01-03", equity: 90, baselineEquity: 98 },
      { date: "2024-01-04", equity: 95, baselineEquity: 99 }
    ]} />);
    expect(screen.getByRole("img", { name: "Drawdown from peak equity" })).toHaveAccessibleDescription(/Deepest -10\.0% on 2024-01-03/);
    expect(screen.getByText("Strategy drawdown", { selector: "span" })).toBeInTheDocument();
    expect(screen.getByText("Baseline drawdown", { selector: "span" })).toBeInTheDocument();
    expect(within(screen.getByRole("table", { name: "Drawdown from peak by day" })).getAllByRole("row")).toHaveLength(4);
  });

  it("renders nothing for too few days", () => {
    const { container } = render(<BacktestDrawdownChart equity={[{ date: "2024-01-02", equity: 100 }]} />);
    expect(container).toBeEmptyDOMElement();
  });
});

describe("TradeDistribution", () => {
  it("draws both histograms, the running P&L and P&L by exit reason", async () => {
    const { container } = render(<TradeDistribution trades={result.trades} statistics={{
      byExitReason: [
        { reason: "z_reverted", trades: 1, wins: 1, relativePnl: 12, averageReturn: 0.012 },
        { reason: "stop_loss", trades: 1, wins: 0, relativePnl: -5, averageReturn: -0.005 }
      ]
    } as never} />);
    expect(screen.getByRole("img", { name: "Closed trades by return" })).toBeInTheDocument();
    expect(screen.getByRole("img", { name: "Closed trades by trading days held" })).toBeInTheDocument();
    expect(screen.getByRole("img", { name: "Cumulative closed-trade P&L by close date" })).toHaveAccessibleDescription(/ends at \+7\.00/);
    expect(screen.getByRole("img", { name: "Relative P&L by exit reason" })).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Relative P&L by exit reason" })).toBeInTheDocument();
    expect(violations(await axe(container))).toEqual([]);
  });

  it("says so when no trade closed, and renders nothing for a response without trades", () => {
    const { rerender, container } = render(<TradeDistribution trades={[trade({ status: "Open" })]} statistics={null} />);
    expect(screen.getByText("No trades closed in this period, so there is nothing to distribute.")).toBeInTheDocument();
    expect(screen.queryByRole("img")).not.toBeInTheDocument();
    rerender(<TradeDistribution trades={null} statistics={null} />);
    expect(container).toBeEmptyDOMElement();
  });

  it("explains a single closed trade has no running total", () => {
    render(<TradeDistribution trades={[trade({})]} statistics={null} />);
    expect(screen.getByText("Fewer than two trades closed, so there is no running total to draw.")).toBeInTheDocument();
    expect(screen.getByRole("img", { name: "Closed trades by return" })).toBeInTheDocument();
  });
});

describe("BlockedSignals", () => {
  it("shows traded against blocked per rule with a table alternative and names the top blocker", async () => {
    const { container } = render(<BlockedSignals breakdown={[
      { rule: "into_a", entered: 26, blocked: [{ reason: "window_warming_up", count: 6 }] },
      { rule: "into_b", entered: 1, blocked: [{ reason: "no_volume", count: 3 }, { reason: "deviation_too_low", count: 6 }] },
      { rule: "quiet", entered: 0, blocked: [] }
    ]} />);
    const first = within(screen.getByRole("group", { name: "Entry signals of into_a" }));
    expect(first.getByText("32 entry signals: 26 traded, 6 blocked.")).toBeInTheDocument();
    expect(first.getByRole("img", { name: "Entry signals of into_a: traded against blocked, by reason" })).toBeInTheDocument();
    expect(first.getByText("26 · 81.3%")).toBeInTheDocument();
    expect(within(first.getByRole("table", { name: "Entry signals of into_a" })).getAllByRole("row")).toHaveLength(3);
    expect(first.queryByTestId("strategy-builder-top-blocker")).not.toBeInTheDocument();

    const second = within(screen.getByRole("group", { name: "Entry signals of into_b" }));
    expect(second.getByTestId("strategy-builder-top-blocker")).toHaveTextContent(
      "9 of this rule's 10 entry signals were blocked and 1 traded. The most frequent blocker was deviation_too_low: 6 signals, 60.0% of all."
    );
    expect(within(screen.getByRole("group", { name: "Entry signals of quiet" })).getByText("This rule raised no entry signals in the period.")).toBeInTheDocument();
    expect(violations(await axe(container))).toEqual([]);
  });

  it("renders nothing for a response without a breakdown", () => {
    const { container } = render(<BlockedSignals breakdown={undefined} />);
    expect(container).toBeEmptyDOMElement();
  });
});

describe("DataCoverageStrip", () => {
  it("draws a row per instrument and tabulates days with and without a bar", () => {
    const { container } = render(<DataCoverageStrip daily={result.daily} instruments={definition.instruments} />);
    expect(screen.getByRole("img", { name: "Days with a bar by instrument over the run" })).toHaveAccessibleDescription(/A · AAA: 4 of 5 trading days/);
    expect(container.querySelectorAll("[data-coverage-row='A'] rect")).toHaveLength(5);
    expect(container.querySelectorAll("[data-coverage-level='none']")).toHaveLength(1);
    const rows = within(screen.getByRole("table", { name: "Days with and without a bar by instrument" })).getAllByRole("row");
    expect(rows[1]).toHaveTextContent("A · AAA4180.0%1 day from 2024-01-05");
    expect(screen.getByText("No bar")).toBeInTheDocument();
  });

  it("renders nothing without daily series", () => {
    const { container } = render(<DataCoverageStrip daily={null} instruments={[]} />);
    expect(container).toBeEmptyDOMElement();
  });
});

describe("study charts", () => {
  it("explains the shading for a signed objective and for win rate", () => {
    const grid = {
      rowParameter: "window", columnParameter: "threshold", columnValues: [1],
      rows: [{ id: "window-10", value: 10, cells: [{ objective: 0.6, best: true, failed: false, share: 1 }] }]
    };
    const { rerender } = render(<SweepHeatmap grid={grid} objective="NetPnl" />);
    expect(screen.getByText(/shaded green and cells below zero red/)).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Net P&L by window and threshold" })).toHaveAttribute("data-heatmap-scale", "diverging");
    rerender(<SweepHeatmap grid={grid} objective="WinRate" />);
    expect(screen.getByText(/shaded more strongly the higher the objective/)).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Win rate by window and threshold" })).toHaveAttribute("data-heatmap-scale", "sequential");
  });

  it("says so when no walk-forward window has an objective", () => {
    render(<WalkForwardBars rows={[]} objective="NetPnl" />);
    expect(screen.getByText("No window produced an objective to compare.")).toBeInTheDocument();
  });
});
