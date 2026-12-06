import { render, screen, within } from "@testing-library/react";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { StrategyRunBehaviourMeasure, StrategyRunResearchComparison } from "@/types";
import { StrategyRunResearchComparisonPanel } from "./strategy-screen.research-comparison";
import { behaviourReading, formatBehaviourRange, formatBehaviourRatio, formatBehaviourValue, formatBehaviourWindow } from "./strategy-screen.research-comparison.format";

function measure(overrides: Partial<StrategyRunBehaviourMeasure>): StrategyRunBehaviourMeasure {
  return {
    code: "fills-per-day", label: "Fills per day", unit: "per-day", research: 4, observed: 7.2, ratio: 1.8,
    lowerBound: 2, upperBound: 8, reading: "within-range", detail: "Observed fills per weekday sit inside the range.",
    ...overrides
  };
}

const compared: StrategyRunResearchComparison = {
  runId: "run-paper-7",
  runMode: "Paper",
  researchRunId: "run-backtest-3",
  status: "compared",
  summary: "One of four measures is outside its range.",
  observed: { from: "2026-11-02", to: "2026-11-20", weekdays: 15, initialCapital: 100000, fillCount: 42, tradedNotional: 250000 },
  research: { from: "2026-01-05", to: "2026-06-26", weekdays: 125, initialCapital: 100000, fillCount: null, tradedNotional: null },
  observedStrategyArtifactId: "artifact-a",
  researchStrategyArtifactId: "artifact-a",
  sameStrategyVersion: true,
  measures: [
    measure({}),
    measure({ code: "turnover", label: "Turnover", unit: "fraction-of-capital-per-day", research: 0.04, observed: 0.01, ratio: 0.25, lowerBound: 0.02, upperBound: 0.08, reading: "below-range", detail: "Turnover is lower than the range." }),
    measure({ code: "slippage", label: "Slippage", unit: "bps", research: null, observed: null, ratio: null, lowerBound: null, upperBound: 12.5, reading: "unavailable", detail: "Neither result retains slippage." }),
    measure({ code: "net-pnl", label: "Net profit", unit: "currency", research: 1500, observed: 0, ratio: 0, lowerBound: null, upperBound: null, reading: "not-judged", detail: "Reported for context." })
  ],
  notes: ["Both results use the same strategy version."],
  method: "Each measure divides the observed figure by the backtest figure per weekday."
};

function respondWith(body: unknown, status = 200) {
  const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}

function row(table: HTMLElement, label: string) {
  return within(table).getByRole("rowheader", { name: label }).closest("tr")!;
}

afterEach(() => vi.unstubAllGlobals());

describe("research comparison formatting", () => {
  it("formats each unit and keeps a missing figure distinct from zero", () => {
    expect(formatBehaviourValue(0.0123, "fraction")).toBe("1.23%");
    expect(formatBehaviourValue(0.04, "fraction-of-capital-per-day")).toBe("4.00% per day");
    expect(formatBehaviourValue(3.14, "bps")).toBe("3.1 bps");
    expect(formatBehaviourValue(1500, "currency")).toBe("$1,500.00");
    expect(formatBehaviourValue(7.2, "per-day")).toBe("7.20");
    expect(formatBehaviourValue(0, "per-day")).toBe("0.00");
    expect(formatBehaviourValue(null, "per-day")).toBe(VALUE_STATE_LABELS.unavailable);
    expect(formatBehaviourRatio(1.8)).toBe("1.8x");
    expect(formatBehaviourRatio(null)).toBe(VALUE_STATE_LABELS.unavailable);
  });

  it("states the range from whichever bounds exist", () => {
    expect(formatBehaviourRange({ lowerBound: 2, upperBound: 8, unit: "per-day" })).toBe("2.00 to 8.00");
    expect(formatBehaviourRange({ lowerBound: null, upperBound: 12.5, unit: "bps" })).toBe("up to 12.5 bps");
    expect(formatBehaviourRange({ lowerBound: 0.02, upperBound: null, unit: "fraction" })).toBe("at least 2.00%");
    expect(formatBehaviourRange({ lowerBound: null, upperBound: null, unit: "currency" })).toBe(VALUE_STATE_LABELS.notApplicable);
  });

  it("names every reading in words and never reads an unknown one as within range", () => {
    expect(behaviourReading("small-sample").label).toBe("Too little observed");
    expect(behaviourReading("above-range").label).toBe("Above range");
    expect(behaviourReading("something-new")).toEqual({ label: "Not judged", severity: "info" });
  });

  it("describes a window and says when its fill count is not retained", () => {
    expect(formatBehaviourWindow("Run", compared.observed!)).toBe("Run: 2026-11-02 to 2026-11-20, 15 weekdays, 42 fills");
    expect(formatBehaviourWindow("Backtest", compared.research!)).toBe("Backtest: 2026-01-05 to 2026-06-26, 125 weekdays, fill count not available");
  });
});

describe("StrategyRunResearchComparisonPanel", () => {
  it("renders the measures of a compared run with readings in words", async () => {
    const fetchMock = respondWith(compared);
    render(<StrategyRunResearchComparisonPanel runId="run-paper-7" />);

    const panel = screen.getByRole("region", { name: "Compared with research" });
    expect(await within(panel).findByText("One of four measures is outside its range.")).toBeInTheDocument();
    expect(fetchMock.mock.calls[0][0]).toBe("/api/workstation/runs/run-paper-7/research-comparison");

    const table = within(panel).getByRole("table", { name: "Run behaviour compared with the backtest" });
    const fills = row(table, "Fills per day");
    expect(fills).toHaveTextContent("4.00");
    expect(fills).toHaveTextContent("7.20");
    expect(fills).toHaveTextContent("1.8x");
    expect(fills).toHaveTextContent("2.00 to 8.00");
    expect(fills).toHaveTextContent("Within range");

    const turnover = row(table, "Turnover");
    expect(turnover).toHaveTextContent("1.00% per day");
    expect(turnover).toHaveTextContent("0.25x");
    expect(turnover).toHaveTextContent("Below range");
    expect(turnover).toHaveTextContent("Turnover is lower than the range.");

    expect(within(panel).getByText("Run: 2026-11-02 to 2026-11-20, 15 weekdays, 42 fills")).toBeInTheDocument();
    expect(within(panel).getByText("Backtest: 2026-01-05 to 2026-06-26, 125 weekdays, fill count not available")).toBeInTheDocument();
    expect(within(within(panel).getByRole("list", { name: "Comparison notes" })).getByText("Both results use the same strategy version.")).toBeInTheDocument();
    const method = within(panel).getByText("How this is measured").closest("details")!;
    expect(method).not.toHaveAttribute("open");
    expect(method).toHaveTextContent("Each measure divides the observed figure by the backtest figure per weekday.");
  });

  it("renders missing figures as not available, never as zero, and a measured zero as zero", async () => {
    respondWith(compared);
    render(<StrategyRunResearchComparisonPanel runId="run-paper-7" />);
    const table = await screen.findByRole("table", { name: "Run behaviour compared with the backtest" });

    const slippage = row(table, "Slippage");
    expect(within(slippage).getAllByText(VALUE_STATE_LABELS.unavailable)).toHaveLength(3);
    expect(slippage).toHaveTextContent("up to 12.5 bps");
    expect(slippage).toHaveTextContent("Unavailable");
    expect(slippage.textContent).not.toMatch(/(^|[^.\d])0(\.0+)?( bps|x|%)/);

    const pnl = row(table, "Net profit");
    expect(pnl).toHaveTextContent("$0.00");
    expect(pnl).toHaveTextContent("Not judged");
    expect(within(pnl).getByText(VALUE_STATE_LABELS.notApplicable)).toBeInTheDocument();
  });

  it("shows only the summary when the run was not compared", async () => {
    respondWith({ ...compared, status: "no-research-run", summary: "No backtest was found in this run's history, so there is nothing to compare.", researchRunId: null, research: null });
    render(<StrategyRunResearchComparisonPanel runId="run-paper-7" />);
    const panel = screen.getByRole("region", { name: "Compared with research" });
    expect(await within(panel).findByText("No backtest was found in this run's history, so there is nothing to compare.")).toBeInTheDocument();
    expect(within(panel).queryByRole("table")).not.toBeInTheDocument();
    expect(within(panel).queryByText("How this is measured")).not.toBeInTheDocument();
    expect(within(panel).queryByText(/^Run:/)).not.toBeInTheDocument();
    expect(within(panel).queryByRole("list")).not.toBeInTheDocument();
  });

  it("shows an error line when the request fails", async () => {
    respondWith({ error: "Run is not visible to this session." }, 404);
    render(<StrategyRunResearchComparisonPanel runId="run-paper-7" />);
    expect(await screen.findByText("The comparison with research could not be loaded: Run is not visible to this session.")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });
});
