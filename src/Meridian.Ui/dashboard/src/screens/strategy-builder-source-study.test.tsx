import { render, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import type { StrategyBuilderBacktestSummary, StrategyBuilderProviderSensitivityResponse } from "@/types";
import { SourceComparisonResults } from "@/screens/strategy-builder-source-study";

const validation = { isRunnable: true, diagnostics: [] };
const summary = (netPnl: number): StrategyBuilderBacktestSummary => ({
  initialCapital: 100_000, finalEquity: 100_000 + netPnl, netPnl, totalReturn: netPnl / 100_000, annualizedReturn: 0,
  sharpeRatio: null, maxDrawdownPercent: 0, totalTrades: 1, winRate: null, totalCommissions: 0, cashEventIncome: 0, fillCount: 2, tradingDays: 30
});

const disputed: StrategyBuilderProviderSensitivityResponse = {
  validation,
  priceToleranceBasisPoints: 10,
  asStored: summary(-100),
  runs: [
    { source: "ALPHA", status: "Ran", coverage: [{ symbol: "DIP", source: "ALPHA", bars: 30 }], missingSymbols: [], summary: summary(-260), ruleContribution: -260, entries: 1, closedTrades: 1 },
    { source: "BETA", status: "Ran", coverage: [{ symbol: "DIP", source: "BETA", bars: 30 }], missingSymbols: [], summary: summary(2080), ruleContribution: 2080, entries: 1, closedTrades: 1 },
    { source: "GAMMA", status: "IncompleteCoverage", coverage: [], missingSymbols: ["DIP"] }
  ],
  comparisons: [{
    first: "ALPHA", second: "BETA", agreement: "DifferentTrades", sharedEntries: 0, onlyInFirst: 1, onlyInSecond: 1, exitDifferences: 0,
    netPnlDifference: 2340, totalReturnDifference: 0.0234, netPnlSignDiffers: true, ruleContributionSignDiffers: true,
    prices: [{ alias: "X", symbol: "DIP", sharedDays: 30, disputedDays: 2, onlyInFirst: 0, onlyInSecond: 0, largestDifferenceBasisPoints: 210.53, largestDifferenceDate: "2021-03-15", firstClose: 94, secondClose: 96 }],
    entryDifferences: [
      { rule: "dip", entryDate: "2021-03-15", takenBy: "ALPHA", cause: "PriceDisputedThatDay", relativePnl: -260 },
      { rule: "dip", entryDate: "2021-03-29", takenBy: "BETA", cause: "EarlierDifference", relativePnl: 2080 }
    ]
  }],
  warnings: ["Only daily closes are compared between sources."]
};

describe("SourceComparisonResults", () => {
  it("shows each source's own result, the disputed closes and the trades only one source made", () => {
    render(<SourceComparisonResults result={disputed} stale={false} />);

    expect(screen.getByTestId("strategy-builder-source-headline")).toHaveTextContent("The result changes sign with the source");
    expect(screen.getByTestId("strategy-builder-source-as-stored")).toHaveTextContent("On every stored bar, whatever its source");

    const bySource = screen.getByRole("table", { name: "Result by data source" });
    expect(within(bySource).getByRole("row", { name: /ALPHA Ran DIP 30 -260\.00/ })).toBeVisible();
    expect(within(bySource).getByRole("row", { name: /BETA Ran DIP 30 \+2,080\.00/ })).toBeVisible();
    // A source that lacks an instrument has no result to show, and says why.
    const gamma = within(bySource).getByRole("row", { name: /GAMMA/ });
    expect(gamma).toHaveTextContent("Not run: no bars for DIP");
    expect(gamma).toHaveTextContent("None");

    const pair = screen.getByRole("region", { name: "ALPHA against BETA" });
    expect(within(pair).getByText("Different trades")).toBeVisible();
    expect(pair).toHaveTextContent("0 entered by both, 1 only on ALPHA, 1 only on BETA");
    expect(pair).toHaveTextContent("One run made money and the other lost it.");
    const closes = within(pair).getByRole("table", { name: /Closes compared, ALPHA against BETA, at a tolerance of 10 bp/ });
    expect(within(closes).getByRole("row", { name: /DIP \(X\) 30 2 0 0 210\.53 bp/ })).toBeVisible();
    const trades = within(pair).getByRole("table", { name: "Trades only one of ALPHA and BETA entered" });
    expect(within(trades).getByRole("row", { name: /dip ALPHA Their closes differ by more than the tolerance -260\.00/ })).toBeVisible();
    expect(within(trades).getByRole("row", { name: /dip BETA Their closes agree; the difference is from an earlier day or that day's other prices \+2,080\.00/ })).toBeVisible();
    expect(pair).toHaveTextContent("It does not prove why the rule fired on one and not the other.");
    expect(screen.getByText("Only daily closes are compared between sources.")).toBeVisible();
  });

  it("says there is nothing to compare when one source holds the bars, without calling that agreement", () => {
    render(<SourceComparisonResults stale={false} result={{
      validation, priceToleranceBasisPoints: 10, asStored: summary(50),
      runs: [{ source: "ALPHA", status: "Ran", coverage: [{ symbol: "DIP", source: "ALPHA", bars: 30 }], missingSymbols: [], summary: summary(50), entries: 0, closedTrades: 0 }],
      comparisons: []
    }} />);

    expect(screen.getByTestId("strategy-builder-source-headline")).toHaveTextContent("Nothing to compare");
    expect(screen.getByTestId("strategy-builder-source-headline")).toHaveTextContent("says nothing about whether another source would agree");
    expect(screen.queryByText("The sources agree")).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: /against/ })).not.toBeInTheDocument();
  });

  it("shows a refused study's reason and no result tables", () => {
    render(<SourceComparisonResults stale={false} result={{
      validation, priceToleranceBasisPoints: 10, error: "No stored bars of this definition's instruments came from GAMMA. Stored sources: ALPHA."
    }} />);

    expect(screen.getByRole("alert")).toHaveTextContent("The source comparison did not complete");
    expect(screen.getByRole("alert")).toHaveTextContent("Stored sources: ALPHA.");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.queryByTestId("strategy-builder-source-headline")).not.toBeInTheDocument();
  });

  it("marks a result stale once the definition or settings moved on", () => {
    render(<SourceComparisonResults result={disputed} stale />);
    expect(screen.getByTestId("strategy-builder-source-results")).toHaveTextContent(/changed/i);
  });
});
