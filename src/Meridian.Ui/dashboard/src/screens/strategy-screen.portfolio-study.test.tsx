import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { SelectionCompareProvider, useSelectionCompare } from "@/components/charts/SelectionCompare";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { StrategyRunPortfolioStudy } from "@/types";
import { buildPortfolioStudyChart, formatCorrelation, parseOptionalAmount, StrategyRunPortfolioStudyPanel } from "./strategy-screen.portfolio-study";

const member = {
  strategyArtifactId: null, usable: true, detail: "Read with the capital it ran with.", retainedFrom: "2024-03-04", retainedTo: "2024-03-08",
  scale: 1, ownDates: 5, carriedDates: 0, dailyVolatility: 0.01, peakCashDrawnDate: "2024-03-08"
};

// The server fixture of StrategyRunPortfolioStudyTests: 150,000 to 154,000, largest fall 500.
const studied: StrategyRunPortfolioStudy = {
  status: "studied",
  summary: "Over 5 shared date(s) the runs together fell at most 500.00 from a high.",
  currency: "USD",
  from: "2024-03-04",
  to: "2024-03-08",
  commonDates: 5,
  runs: [
    { ...member, runId: "run-a", strategyId: "momentum", strategyName: "Momentum", runMode: "Backtest", retainedCapital: 100000, studyCapital: 100000, startValue: 100000, endValue: 103000, return: 0.03, maxDrawdownAmount: 3000, maxDrawdownFraction: 0.0294, startWeight: 0.6667, riskShare: 0.9, peakCashDrawn: 80000 },
    { ...member, runId: "run-b", strategyId: "reversal", strategyName: "Reversal", runMode: "Paper", retainedCapital: 50000, studyCapital: 50000, startValue: 50000, endValue: 51000, return: 0.02, maxDrawdownAmount: 1000, maxDrawdownFraction: 0.02, startWeight: 0.3333, riskShare: 0.1, peakCashDrawn: 40000, carriedDates: 1 }
  ],
  combined: { startValue: 150000, endValue: 154000, netChange: 4000, return: 0.026667, maxDrawdownAmount: 500, maxDrawdownFraction: 0.0033, sumOfRunMaxDrawdowns: 4000, dailyVolatility: 0.008, worstDate: "2024-03-07", worstDateChange: -500 },
  pairs: [{ firstRunId: "run-a", secondRunId: "run-b", sharedReturns: 4, correlation: -0.82, datesBothFell: 0, reading: "small-sample" }],
  cash: { reading: "measured", detail: "Together the runs drew at most 100,000.00 on 2024-03-06.", totalStudyCapital: 150000, peakCombinedCashDrawn: 100000, peakDate: "2024-03-06", sumOfRunPeaks: 120000, sharedCash: null, datesOverSharedCash: null, firstDateOverSharedCash: null, largestShortfall: null },
  symbolOverlapCount: 1,
  symbolOverlaps: [{ symbol: "AAPL", runIds: ["run-a", "run-b"], datesHeldTogether: 2, datesOpposed: 2, firstDate: "2024-03-06", lastDate: "2024-03-07" }],
  equity: [
    { date: "2024-03-04", combined: 150000, runValues: [100000, 50000] },
    { date: "2024-03-05", combined: 151000, runValues: [102000, 49000] },
    { date: "2024-03-06", combined: 151500, runValues: [101000, 50500] },
    { date: "2024-03-07", combined: 151000, runValues: [99000, 52000] },
    { date: "2024-03-08", combined: 154000, runValues: [103000, 51000] }
  ],
  notes: ["The runs are added as they were retained."],
  method: "The shared window runs from the latest first date to the earliest last date."
};

function Pick({ id, title }: { id: string; title: string }) {
  const { toggle } = useSelectionCompare();
  return <button type="button" onClick={() => toggle({ id, title })}>Pick {title}</button>;
}

function renderPanel() {
  return render(
    <SelectionCompareProvider>
      <Pick id="run-a" title="Momentum" />
      <Pick id="run-b" title="Reversal" />
      <StrategyRunPortfolioStudyPanel />
    </SelectionCompareProvider>
  );
}

function respondWith(body: unknown, status = 200) {
  const fetchMock = vi.fn().mockImplementation(() => Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } })));
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}

async function pickBoth(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole("button", { name: "Pick Momentum" }));
  await user.click(screen.getByRole("button", { name: "Pick Reversal" }));
}

afterEach(() => vi.unstubAllGlobals());

describe("portfolio study helpers", () => {
  it("reads a blank amount as not given and refuses zero, negatives and text", () => {
    expect(parseOptionalAmount("  ")).toEqual({ value: null, error: null });
    expect(parseOptionalAmount("90,000")).toEqual({ value: 90000, error: null });
    expect(parseOptionalAmount("0").error).toMatch(/greater than zero/);
    expect(parseOptionalAmount("-5").error).toMatch(/greater than zero/);
    expect(parseOptionalAmount("lots").error).toMatch(/greater than zero/);
  });

  it("keeps a missing correlation distinct from zero", () => {
    expect(formatCorrelation(0)).toBe("0.00");
    expect(formatCorrelation(-0.824)).toBe("-0.82");
    expect(formatCorrelation(null)).toBe(VALUE_STATE_LABELS.unavailable);
  });

  it("draws the combined line first and needs two dates", () => {
    const chart = buildPortfolioStudyChart(studied, (id) => id === "run-a" ? "Momentum" : "Reversal")!;
    expect(chart.series.map((line) => line.label)).toEqual(["Combined", "Momentum", "Reversal"]);
    expect(chart.series[0]!.points).toEqual([150000, 151000, 151500, 151000, 154000]);
    expect(chart.accessibleData.rows[0]).toEqual(["2024-03-04", "150,000.00", "100,000.00", "50,000.00"]);
    expect(buildPortfolioStudyChart({ ...studied, equity: studied.equity.slice(0, 1) }, (id) => id)).toBeNull();
  });
});

describe("StrategyRunPortfolioStudyPanel", () => {
  it("shows what the other runs did without each run, against all of them together", async () => {
    respondWith({
      ...studied,
      runs: [
        { ...studied.runs[0]!, without: { netChange: 1000, maxDrawdownAmount: 1000, peakCashDrawn: 40000, datesOverSharedCash: 0 } },
        { ...studied.runs[1]!, without: { netChange: 4000, maxDrawdownAmount: 300, peakCashDrawn: null, datesOverSharedCash: null } }
      ]
    } satisfies StrategyRunPortfolioStudy);
    const user = userEvent.setup();
    renderPanel();
    await pickBoth(user);
    await user.click(screen.getByRole("button", { name: "Add 2 runs together" }));
    const table = await screen.findByRole("table", { name: "Result of the other runs when one is left out" });
    const first = within(table).getByRole("row", { name: /Momentum/ });
    expect(first).toHaveTextContent(/1,000\.00.*3,000\.00 less/);
    expect(first).toHaveTextContent(/1,000\.00.*500\.00 more/);
    const second = within(table).getByRole("row", { name: /Reversal/ });
    expect(second).toHaveTextContent("no change");
    expect(second).toHaveTextContent(/200\.00 less/);
    expect(second).toHaveTextContent(VALUE_STATE_LABELS.unavailable);
  });

  it("leaves the section out of an older response", async () => {
    respondWith(studied);
    const user = userEvent.setup();
    renderPanel();
    await pickBoth(user);
    await user.click(screen.getByRole("button", { name: "Add 2 runs together" }));
    await screen.findByLabelText("Combined result");
    expect(screen.queryByRole("region", { name: "Without each run" })).toBeNull();
  });

  it.each([
    ["small-sample", -0.10, "-10%", "Small sample"],
    ["measured", 0.02, "+2%", "Measured"],
    ["unavailable", null, "Unavailable", "fewer than 20 valid intervals"]
  ] as const)("shows the empirical interval tail as %s", async (reading, fifthPercentile, value, label) => {
    respondWith({
      ...studied,
      empiricalTail: { reading, fifthPercentile, observationCount: reading === "unavailable" ? 19 : reading === "small-sample" ? 20 : 100, excludedCount: 2, minIntervalDays: 1, maxIntervalDays: 3 }
    } satisfies StrategyRunPortfolioStudy);
    const user = userEvent.setup();
    renderPanel();
    await pickBoth(user);
    await user.click(screen.getByRole("button", { name: "Add 2 runs together" }));
    const tail = await screen.findByRole("region", { name: "Empirical interval tail" });
    expect(tail).toHaveTextContent(value);
    expect(tail).toHaveTextContent(label);
    expect(tail).toHaveTextContent("2 excluded");
    expect(tail).toHaveTextContent("1–3 calendar days");
    expect(tail).toHaveTextContent("Not cash-flow adjusted");
  });

  it("explains exclusions caused by missing reporting currency", async () => {
    respondWith({
      ...studied,
      empiricalTail: { reading: "unavailable", fifthPercentile: null, observationCount: 0, excludedCount: 4, currencyExcludedCount: 3, minIntervalDays: null, maxIntervalDays: null }
    } satisfies StrategyRunPortfolioStudy);
    const user = userEvent.setup();
    renderPanel();
    await pickBoth(user);
    await user.click(screen.getByRole("button", { name: "Add 2 runs together" }));
    expect(await screen.findByRole("region", { name: "Empirical interval tail" }))
      .toHaveTextContent("3 lacked consistent reporting-currency evidence");
  });

  it("stays out of the way until two runs are in the set, and requests nothing on its own", async () => {
    const fetchMock = respondWith(studied);
    const user = userEvent.setup();
    renderPanel();

    expect(screen.queryByRole("region", { name: "Runs read as one portfolio" })).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Pick Momentum" }));
    expect(screen.queryByRole("region", { name: "Runs read as one portfolio" })).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Pick Reversal" }));

    expect(screen.getByRole("region", { name: "Runs read as one portfolio" })).toHaveTextContent("no cash is reserved and no order is created");
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("posts the set with the shared cash and allocations entered, and shows the study", async () => {
    const fetchMock = respondWith(studied);
    const user = userEvent.setup();
    renderPanel();
    await pickBoth(user);

    await user.type(screen.getByLabelText(/Shared cash/), "90,000");
    await user.type(screen.getByLabelText("Capital for Reversal (optional)"), "100000");
    await user.click(screen.getByRole("button", { name: "Add 2 runs together" }));

    const panel = await screen.findByRole("region", { name: "Runs read as one portfolio" });
    await within(panel).findByText(/fell at most 500.00 from a high/);
    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [path, init] = fetchMock.mock.calls[0]!;
    expect(path).toBe("/api/workstation/runs/portfolio-study");
    expect(JSON.parse((init as RequestInit).body as string)).toEqual({
      runIds: ["run-a", "run-b"],
      allocations: [{ runId: "run-b", capital: 100000 }],
      sharedCash: 90000
    });

    const combined = within(panel).getByLabelText("Combined result");
    expect(combined).toHaveTextContent("$150,000.00");
    expect(combined).toHaveTextContent("$154,000.00");
    expect(combined).toHaveTextContent("+2.67%");
    expect(combined).toHaveTextContent("$500.00");
    expect(combined).toHaveTextContent("$4,000.00");

    const runs = within(panel).getByRole("list", { name: "Each run in the study" });
    const reversal = within(runs).getByRole("listitem", { name: "Reversal" });
    expect(reversal).toHaveTextContent("Paper");
    expect(reversal).toHaveTextContent("33.3%");
    expect(reversal).toHaveTextContent("$40,000.00");

    const pairs = within(panel).getByRole("list", { name: "How the runs moved together" });
    expect(within(pairs).getByRole("listitem")).toHaveAccessibleName("Momentum and Reversal: correlation -0.82, Small sample");
    expect(panel).toHaveTextContent("AAPL: Momentum, Reversal on 2 date(s) from 2024-03-06 to 2024-03-07; long in one and short in another on 2.");
    expect(panel).toHaveTextContent("Together the runs drew at most 100,000.00 on 2024-03-06.");
    expect(within(panel).getByRole("list", { name: "Study notes" })).toHaveTextContent("added as they were retained");
    expect((await axe(panel)).violations).toEqual([]);
  });

  it("drops a shown study when an input changes, so a result never outlives the inputs it came from", async () => {
    respondWith(studied);
    const user = userEvent.setup();
    renderPanel();
    await pickBoth(user);
    await user.click(screen.getByRole("button", { name: "Add 2 runs together" }));
    await screen.findByLabelText("Combined result");

    await user.type(screen.getByLabelText(/Shared cash/), "5");

    expect(screen.queryByLabelText("Combined result")).not.toBeInTheDocument();
  });

  it("refuses an amount that is not positive before sending anything", async () => {
    const fetchMock = respondWith(studied);
    const user = userEvent.setup();
    renderPanel();
    await pickBoth(user);

    await user.type(screen.getByLabelText(/Shared cash/), "-1");

    expect(screen.getByRole("alert")).toHaveTextContent("Enter an amount greater than zero, or leave it blank.");
    expect(screen.getByRole("button", { name: "Add 2 runs together" })).toBeDisabled();
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("names the runs that retained no daily values instead of showing figures", async () => {
    respondWith({
      ...studied, status: "result-unavailable", summary: "1 of 2 run(s) retained no daily values, so nothing was combined: run-b.",
      combined: null, cash: null, pairs: [], equity: [], symbolOverlaps: [], symbolOverlapCount: 0,
      runs: [studied.runs[0]!, { ...studied.runs[1]!, usable: false, detail: "This run retained totals only, with no daily values to add." }]
    } satisfies StrategyRunPortfolioStudy);
    const user = userEvent.setup();
    renderPanel();
    await pickBoth(user);
    await user.click(screen.getByRole("button", { name: "Add 2 runs together" }));

    const unusable = await screen.findByRole("list", { name: "Runs that could not be added" });
    expect(unusable).toHaveTextContent("Reversal: This run retained totals only, with no daily values to add.");
    expect(screen.queryByLabelText("Combined result")).not.toBeInTheDocument();
  });

  it("says why the study could not be read when the request fails", async () => {
    respondWith({ error: "One or more run IDs not found." }, 404);
    const user = userEvent.setup();
    renderPanel();
    await pickBoth(user);
    await user.click(screen.getByRole("button", { name: "Add 2 runs together" }));

    await waitFor(() => expect(screen.getByRole("alert")).toHaveTextContent(/^The runs could not be added together: .+\.$/));
    expect(screen.queryByLabelText("Combined result")).not.toBeInTheDocument();
  });
});
