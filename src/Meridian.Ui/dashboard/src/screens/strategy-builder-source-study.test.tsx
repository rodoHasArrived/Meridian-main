import { fireEvent, render, screen, within } from "@testing-library/react";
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
    expect(within(trades).getByRole("row", { name: /dip BETA No disputed close flagged that day\. Inspect prior days and other prices\. \+2,080\.00/ })).toBeVisible();
    expect(pair).toHaveTextContent("It does not prove why the rule fired on one and not the other.");
    expect(screen.getByText("Only daily closes are compared between sources.")).toBeVisible();
  });

  it("orders dated input, rule, fill and equity differences without rounding the closes or inferring causality", () => {
    const pair = disputed.comparisons![0]!;
    const gap = { date: "2021-03-17", firstEquity: 99740, secondEquity: 100000, difference: 260 };
    render(<SourceComparisonResults stale={false} result={{
      ...disputed, comparisons: [{
        ...pair, prices: [{ ...pair.prices[0]!, sharedDays: 29, onlyInSecond: 1 }],
        impact: {
          firstRepeatedSessions: false, secondRepeatedSessions: false, sharedDates: 29, firstOnlyDates: 0, secondOnlyDates: 1, ambiguousDates: 0, differentDates: 18,
          firstDisputedClose: { date: "2021-03-15", alias: "X", symbol: "DIP", firstClose: "94.000000000000001", secondClose: "96" },
          firstOneSidedClose: { date: "2021-03-01", alias: "X", symbol: "DIP", firstClose: null, secondClose: "0" },
          firstOneSidedEntry: { date: "2021-03-15", rule: "dip", takenBy: "ALPHA" },
          firstDifference: gap, widestDifference: { date: "2021-03-31", firstEquity: 99740, secondEquity: 102080, difference: 2340 },
          lastShared: { date: "2021-04-09", firstEquity: 99740, secondEquity: 102080, difference: 2340 },
          firstMaxDrawdown: 0.0026, secondMaxDrawdown: 0, firstFillCount: 2, secondFillCount: 2, differentFillDates: 4,
          firstFillDifference: "2021-03-16", commissionDifference: 0, beforeCommissionDifference: 2340, incomplete: true, needsReview: true
        }
      }]
    }} />);
    fireEvent.click(screen.getByText(/First differences by session/));
    const trace = screen.getByRole("list", { name: "First differences for ALPHA and BETA" });
    const rows = within(trace).getAllByRole("listitem");
    expect(rows).toHaveLength(5);
    expect(rows[0]).toHaveTextContent(/2021-03-01.*One-sided close.*DIP \(X\).*ALPHA no close.*BETA 0/);
    expect(rows[1]).toHaveTextContent(/2021-03-15.*Close gap above tolerance.*ALPHA 94\.000000000000001.*BETA 96/);
    expect(rows[2]).toHaveTextContent(/2021-03-15.*Entry decision.*dip.*ALPHA only/);
    expect(rows[3]).toHaveTextContent(/2021-03-16.*Simulated fills differ/);
    expect(rows[4]).toHaveTextContent(/2021-03-17.*Equity differs at a shared close/);
    expect(screen.getByText(/Dates cannot establish cause/)).toBeVisible();
    expect(screen.queryByText(/First sessions unavailable/)).toBeNull();
  });

  it("shows a recovered loss despite identical decisions and final P&L", () => {
    const gap = { date: "2021-03-17", firstEquity: 99375, secondEquity: 87500, difference: -11875 };
    render(<SourceComparisonResults stale={false} result={{
      ...disputed, asStored: null, datasetIdentity: "sealed-synthetic-1", warnings: [],
      runs: ["ALPHA", "BETA"].map((source) => ({
        source, status: "Ran", coverage: [{ symbol: "DIP", source, bars: 30 }], missingSymbols: [],
        summary: { ...summary(-625), maxDrawdownPercent: source === "ALPHA" ? 0.00625 : 0.125 },
        ruleContribution: -625, entries: 1, closedTrades: 1
      })),
      comparisons: [{
        first: "ALPHA", second: "BETA", agreement: "Identical", sharedEntries: 1, onlyInFirst: 0, onlyInSecond: 0,
        exitDifferences: 0, netPnlDifference: 0, totalReturnDifference: 0, netPnlSignDiffers: false,
        prices: [{ alias: "X", symbol: "DIP", sharedDays: 30, disputedDays: 1, onlyInFirst: 0, onlyInSecond: 0,
          largestDifferenceBasisPoints: 2122.91, largestDifferenceDate: "2021-03-17", firstClose: 99, secondClose: 80 }],
        entryDifferences: [], impact: {
          firstRepeatedSessions: false, secondRepeatedSessions: false, sharedDates: 30, firstOnlyDates: 0, secondOnlyDates: 0, ambiguousDates: 0, differentDates: 1,
          firstDifference: gap, widestDifference: gap, lastShared: { date: "2021-04-09", firstEquity: 99375, secondEquity: 99375, difference: 0 },
          firstMaxDrawdown: 0.00625, secondMaxDrawdown: 0.125, firstFillCount: 2, secondFillCount: 2, differentFillDates: 0,
          firstFillDifference: null, commissionDifference: 0, beforeCommissionDifference: 0, incomplete: false, needsReview: true
        }
      }]
    }} />);

    expect(screen.getByTestId("strategy-builder-source-headline")).toHaveTextContent("Similar ending P&L needs a closer look");
    expect(screen.getByText("Sealed dataset sealed-synthetic-1")).toBeVisible();
    fireEvent.click(screen.getByText(/Review equity and fills/));
    expect(screen.getByText(/First sessions unavailable for disputed closes/)).toBeVisible();
    expect(screen.getByRole("list", { name: "First differences for ALPHA and BETA" })).not.toHaveTextContent("Close gap above tolerance");
    const table = screen.getByRole("table", { name: "Equity observations for ALPHA and BETA" });
    expect(within(table).getByRole("row", { name: /Widest gap.*99,375.00.*87,500.00.*-11,875.00/ })).toBeVisible();
    expect(within(table).getByRole("row", { name: /Last shared close.*99,375.00.*99,375.00.*0.00/ })).toBeVisible();
    expect(screen.getByText(/0.625% for ALPHA and 12.5% for BETA/)).toBeVisible();
    expect(screen.getByText(/Dates with different fills 0/)).toBeVisible();
  });

  it("shows disputes below 0.01 bp even when both numeric closes round to 100", () => {
    const pair = disputed.comparisons![0]!;
    const price = { ...pair.prices[0]!, disputedDays: 1, largestDifferenceBasisPoints: 0, firstClose: 100, secondClose: 100 };
    render(<SourceComparisonResults stale={false} result={{
      validation, priceToleranceBasisPoints: 0,
      runs: ["ALPHA", "BETA"].map(source => ({
        source, status: "Ran", coverage: ["DIP", "ABC"].map(symbol => ({ symbol, source, bars: 30 })),
        missingSymbols: [], summary: summary(0), entries: 1, closedTrades: 1
      })),
      comparisons: [{
        first: "ALPHA", second: "BETA", agreement: "Identical", sharedEntries: 1, onlyInFirst: 0, onlyInSecond: 0,
        exitDifferences: 0, netPnlDifference: 0, totalReturnDifference: 0, netPnlSignDiffers: false,
        prices: [price, { ...price, alias: "Y", symbol: "ABC" }], entryDifferences: [],
        impact: {
          firstRepeatedSessions: false, secondRepeatedSessions: false, sharedDates: 30, firstOnlyDates: 0, secondOnlyDates: 0,
          ambiguousDates: 0, differentDates: 0, firstDifference: null, widestDifference: null,
          lastShared: { date: "2021-04-09", firstEquity: 100000, secondEquity: 100000, difference: 0 },
          firstDisputedClose: { date: "2021-03-15", alias: "X", symbol: "DIP", firstClose: "100.000000000000001", secondClose: "100.000000000000002" },
          firstMaxDrawdown: 0, secondMaxDrawdown: 0, firstFillCount: 2, secondFillCount: 2, differentFillDates: 0,
          firstFillDifference: null, commissionDifference: 0, beforeCommissionDifference: 0, incomplete: false, needsReview: false
        }
      }]
    }} />);
    const table = screen.getByRole("table", { name: /Closes compared/ });
    expect(within(table).getByRole("row", { name: /DIP/ })).toHaveTextContent("<0.01 bp");
    expect(within(table).getByRole("row", { name: /DIP/ })).toHaveTextContent("100.000000000000001 against 100.000000000000002");
    expect(within(table).getByRole("row", { name: /ABC/ })).toHaveTextContent("Exact closes unavailable at this precision");
    expect(table).not.toHaveTextContent("100 against 100");
  });

  it("shows repeated sessions, truncated fill coverage and tiny nonzero differences without suggesting a match", () => {
    render(<SourceComparisonResults stale={false} result={{
      ...disputed, comparisons: [{ ...disputed.comparisons![0]!, impact: {
        firstRepeatedSessions: false, secondRepeatedSessions: true, sharedDates: 0, firstOnlyDates: 1, secondOnlyDates: 1,
        firstOneSidedEntry: { date: "2021-03-15", rule: "dip", takenBy: "OTHER" },
        ambiguousDates: 1, differentDates: 0, firstDifference: null, widestDifference: null, lastShared: null,
        firstMaxDrawdown: null, secondMaxDrawdown: 0, firstFillCount: 5001, secondFillCount: 2,
        differentFillDates: null, firstFillDifference: null, commissionDifference: -0.00000001,
        beforeCommissionDifference: 2339.99999999, incomplete: true, needsReview: true
      } }]
    }} />);
    fireEvent.click(screen.getByText(/Incomplete comparison/));
    expect(screen.getByText(/Repeated sessions in BETA/)).toBeVisible();
    expect(screen.getByText(/Fill comparison unavailable/)).toBeVisible();
    expect(screen.queryByRole("list", { name: /First differences for/ })).toBeNull();
    expect(screen.getByText(/No shared session with complete observations/)).toBeVisible();
    expect(screen.getByText(/change in commissions/)).toHaveTextContent("-1.00E-8");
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

  it("filters pair detail without hiding the overall finding or omitted sources", () => {
    const pair = disputed.comparisons![0]!;
    render(<SourceComparisonResults stale={false} result={{
      ...disputed, storedSources: ["ALPHA", "BETA", "GAMMA", "DELTA"],
      comparisons: [pair, { ...pair, second: "GAMMA", prices: [{ ...pair.prices[0]!, sharedDays: 0, disputedDays: 0, onlyInFirst: 30 }] }]
    }} />);
    expect(screen.getByText(/Stored sources left out/)).toHaveTextContent("DELTA");
    const select = screen.getByRole("combobox", { name: /Show pairs/ });
    fireEvent.change(select, { target: { value: "coverage" } });
    expect(screen.getByText(/Showing 1 of 2 pairs/)).toBeVisible();
    expect(screen.getByText(/One-sided dates/)).toHaveTextContent("No shared closes");
    expect(screen.queryByRole("region", { name: "ALPHA against BETA" })).toBeNull();
    fireEvent.change(select, { target: { value: "disputed" } });
    expect(screen.getByRole("region", { name: "ALPHA against BETA" })).toBeVisible();
    expect(screen.getByTestId("strategy-builder-source-headline")).toHaveTextContent("changes sign");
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
    expect(screen.getByTestId("strategy-builder-source-results")).toHaveTextContent("Comparison inputs have changed");
  });
});
