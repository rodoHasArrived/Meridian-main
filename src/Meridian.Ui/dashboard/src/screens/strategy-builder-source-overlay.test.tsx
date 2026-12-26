import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import type { StrategyBuilderBacktestSummary, StrategyBuilderProviderSensitivityResponse } from "@/types";
import { SourceEquityOverlay } from "@/screens/strategy-builder-source-overlay";
import { buildDayCloseRows, buildSourceOverlay, pairKey } from "@/screens/strategy-builder-source-overlay.view-model";

const summary = (netPnl: number): StrategyBuilderBacktestSummary => ({
  initialCapital: 100_000, finalEquity: 100_000 + netPnl, netPnl, totalReturn: netPnl / 100_000, annualizedReturn: 0,
  sharpeRatio: null, maxDrawdownPercent: 0, totalTrades: 1, winRate: null, totalCommissions: 0, cashEventIncome: 0, fillCount: 2, tradingDays: 4
});

const days = ["2021-03-12", "2021-03-15", "2021-03-16", "2021-03-17"];
const curve = (values: number[]) => values.map((equity, index) => ({ date: days[index], equity }));

const study: StrategyBuilderProviderSensitivityResponse = {
  validation: { isRunnable: true, diagnostics: [] },
  priceToleranceBasisPoints: 10,
  runs: [
    { source: "ALPHA", status: "Ran", coverage: [], missingSymbols: [], summary: summary(-260), equity: curve([100_000, 100_000, 99_900, 99_740]), equityDays: 4 },
    // BETA's curve was thinned by the service: it held more days than it returned.
    { source: "BETA", status: "Ran", coverage: [], missingSymbols: [], summary: summary(2080), equity: [{ date: days[0], equity: 100_000 }, { date: days[3], equity: 102_080 }], equityDays: 4 },
    { source: "GAMMA", status: "IncompleteCoverage", coverage: [], missingSymbols: ["DIP"] }
  ],
  comparisons: [{
    first: "ALPHA", second: "BETA", agreement: "DifferentTrades", sharedEntries: 0, onlyInFirst: 1, onlyInSecond: 1, exitDifferences: 0,
    netPnlDifference: 2340, totalReturnDifference: 0.0234, netPnlSignDiffers: true, ruleContributionSignDiffers: null,
    prices: [],
    entryDifferences: [
      { rule: "dip", entryDate: "2021-03-15", takenBy: "ALPHA", cause: "PriceDisputedThatDay", relativePnl: -260,
        closes: [{ alias: "X", symbol: "DIP", firstClose: 94, secondClose: 96, differenceBasisPoints: 210.53, disputed: true }] },
      { rule: "dip", entryDate: "2021-03-16", takenBy: "BETA", cause: "EarlierDifference", relativePnl: 2080 }
    ]
  }]
};

describe("source overlay model", () => {
  it("draws every run that carries a curve on one day axis and marks each divergence on the run that traded", () => {
    const model = buildSourceOverlay(study)!;

    expect(model.labels).toEqual(days);
    expect(model.lines.map((line) => line.label)).toEqual(["ALPHA", "BETA"]);
    expect(model.lines[1].points).toEqual([{ index: 0, value: 100_000 }, { index: 3, value: 102_080 }]);
    expect(model.pairs).toEqual([{ key: pairKey({ first: "ALPHA", second: "BETA" }), label: "ALPHA against BETA" }]);
    // BETA's thinned curve has no value on 2021-03-16, so its marker sits on BETA's nearest earlier drawn day.
    expect(model.markers.map((marker) => [marker.index, marker.value])).toEqual([[1, 100_000], [0, 100_000]]);
    expect(model.markers[0].color).toBe(model.lines[0].color);
    expect(model.divergences[0]).toMatchObject({ date: "2021-03-15", takenBy: "ALPHA", other: "BETA", exact: true });
    expect(model.divergences[1]).toMatchObject({ date: "2021-03-16", takenBy: "BETA", index: 0, exact: false });
    expect(model.markers[1].title).toContain("drawn on 2021-03-12");
    expect(model.sampledSources).toEqual(["BETA"]);
    expect(model.shiftedMarkers).toBe(1);
    expect(model.selectedPair).toBe(pairKey({ first: "ALPHA", second: "BETA" }));
  });

  it("marks an unknown chosen pair's fallback as the selected pair", () => {
    const model = buildSourceOverlay(study, pairKey({ first: "BETA", second: "GAMMA" }))!;

    expect(model.selectedPair).toBe(pairKey({ first: "ALPHA", second: "BETA" }));
  });

  it("places a divergence on a day the thinned curves skip at the nearest earlier drawn day", () => {
    const thinned = { ...study, runs: study.runs!.map((run) => run.equity ? { ...run, equity: run.equity.filter((point) => point.date !== "2021-03-15") } : run) };

    const model = buildSourceOverlay(thinned)!;

    expect(model.labels).not.toContain("2021-03-15");
    expect(model.markers[0].index).toBe(0);
    expect(model.markers[0].value).toBe(100_000);
    expect(model.divergences[0]).toMatchObject({ date: "2021-03-15", exact: false });
  });

  it("is absent for a study whose runs carry no curves, as an older service returns", () => {
    const older = { ...study, runs: study.runs!.map(({ equity: _equity, equityDays: _days, ...run }) => run) };

    expect(buildSourceOverlay(older)).toBeNull();
  });

  it("lists both sources' closes behind a divergence, and says when a source had no bar", () => {
    const model = buildSourceOverlay(study)!;

    expect(buildDayCloseRows(model.divergences[0])).toEqual([
      { id: "X", instrument: "DIP (X)", firstClose: "94.0000", secondClose: "96.0000", difference: "210.53 bp", disputed: true }
    ]);
    expect(buildDayCloseRows({ ...model.divergences[0], closes: [{ alias: "X", symbol: "DIP", firstClose: 94, secondClose: null, differenceBasisPoints: null, disputed: false }] }))
      .toEqual([{ id: "X", instrument: "DIP (X)", firstClose: "94.0000", secondClose: "No bar", difference: "Not comparable", disputed: false }]);
  });
});

describe("SourceEquityOverlay", () => {
  it("shows the disputed closes when a marked day is chosen, and says when none were retained", () => {
    render(<SourceEquityOverlay result={study} />);

    const overlay = screen.getByRole("region", { name: "Equity by source" });
    expect(overlay).toHaveTextContent("The curves of BETA are drawn from evenly spaced days");
    expect(overlay).toHaveTextContent("1 marker(s) sit on the nearest earlier drawn day of the source that entered");
    expect(overlay).not.toHaveTextContent("Every marker sits on its entry day");
    const days = within(overlay).getByRole("list", { name: "Days the sources' signals diverge" });

    fireEvent.click(within(days).getByRole("button", { name: "2021-03-15 · dip · ALPHA only" }));
    const detail = screen.getByRole("region", { name: "Closes on 2021-03-15" });
    expect(detail).toHaveTextContent("entered on ALPHA and not on BETA");
    expect(detail).toHaveTextContent("Their closes differ by more than the tolerance");
    const closes = within(detail).getByRole("table", { name: "Closes on 2021-03-15, ALPHA against BETA" });
    expect(within(closes).getByRole("row", { name: /DIP \(X\) 94\.0000 96\.0000 210\.53 bp Disputed/ })).toBeVisible();

    fireEvent.click(within(days).getByRole("button", { name: "2021-03-16 · dip · BETA only" }));
    expect(screen.getByRole("region", { name: "Closes on 2021-03-16" })).toHaveTextContent("This study did not retain the closes for this day.");
  });

  it("chooses a day when its marker on the chart is clicked, and clears it on a second click", () => {
    const { container } = render(<SourceEquityOverlay result={study} />);

    const markers = container.querySelectorAll("[data-chart-markers] polygon");
    expect(markers).toHaveLength(2);
    fireEvent.click(markers[0]!);
    expect(screen.getByRole("region", { name: "Closes on 2021-03-15" })).toBeVisible();
    expect(screen.getByRole("button", { name: "2021-03-15 · dip · ALPHA only" })).toHaveAttribute("aria-pressed", "true");

    fireEvent.click(container.querySelectorAll("[data-chart-markers] polygon")[0]!);
    expect(screen.queryByRole("region", { name: /Closes on/ })).toBeNull();
  });

  it("forgets the chosen pair and day when a new result arrives", () => {
    const third = {
      ...study,
      runs: [...study.runs!.slice(0, 2), { source: "GAMMA", status: "Ran" as const, coverage: [], missingSymbols: [], summary: summary(0), equity: curve([100_000, 100_000, 100_000, 100_000]), equityDays: 4 }],
      comparisons: [
        ...study.comparisons!,
        { ...study.comparisons![0], first: "BETA", second: "GAMMA", entryDifferences: [{ rule: "dip", entryDate: "2021-03-17", takenBy: "GAMMA", cause: "EarlierDifference" as const, relativePnl: 0 }] }
      ]
    };
    const { rerender } = render(<SourceEquityOverlay result={third} />);
    fireEvent.click(screen.getByRole("button", { name: "2021-03-15 · dip · ALPHA only" }));
    expect(screen.getByRole("region", { name: "Closes on 2021-03-15" })).toBeVisible();
    fireEvent.change(screen.getByRole("combobox"), { target: { value: pairKey({ first: "BETA", second: "GAMMA" }) } });
    expect(screen.getByRole("button", { name: "2021-03-17 · dip · GAMMA only" })).toBeVisible();

    // The same sources, run again: the first pair is marked again and no day is chosen.
    rerender(<SourceEquityOverlay result={{ ...third }} />);
    expect(screen.getByRole("combobox")).toHaveValue(pairKey({ first: "ALPHA", second: "BETA" }));
    const day = screen.getByRole("button", { name: "2021-03-15 · dip · ALPHA only" });
    expect(day).toHaveAttribute("aria-pressed", "false");
    fireEvent.click(day);
    expect(screen.getByRole("region", { name: "Closes on 2021-03-15" })).toBeVisible();

    // Fewer sources: the chosen day is forgotten even though the new result lists it too.
    rerender(<SourceEquityOverlay result={{ ...study }} />);
    expect(screen.queryByRole("combobox")).toBeNull();
    expect(screen.queryByRole("region", { name: /Closes on/ })).toBeNull();
    expect(screen.getByRole("button", { name: "2021-03-15 · dip · ALPHA only" })).toHaveAttribute("aria-pressed", "false");
  });
});
