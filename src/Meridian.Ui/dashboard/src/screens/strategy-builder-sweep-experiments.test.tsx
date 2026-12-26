import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getStrategyBuilderSweepExperiment, getStrategyBuilderSweepExperiments } from "@/lib/api/strategy-builder.api";
import { ApiError } from "@/lib/api-errors";
import type {
  StrategyBuilderBacktestSummary,
  StrategyBuilderResearchRun,
  StrategyBuilderSweepExperiment,
  StrategyBuilderSweepExperimentSummary
} from "@/types";
import { RetainedSweepExperiments } from "./strategy-builder-sweep-experiments";
import {
  annotateExperiment,
  buildExperimentComparison,
  buildExperimentGrid,
  compareBlocker,
  describeExperimentDataset,
  experimentAsSweep,
  UNPINNED_DATASET
} from "./strategy-builder-sweep-experiments.view-model";

vi.mock("@/lib/api/strategy-builder.api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/strategy-builder.api")>("@/lib/api/strategy-builder.api");
  return {
    ...actual,
    getStrategyBuilderSweepExperiments: vi.fn(),
    getStrategyBuilderSweepExperiment: vi.fn()
  };
});

const summary = (netPnl: number): StrategyBuilderBacktestSummary => ({
  initialCapital: 100_000, finalEquity: 100_000 + netPnl, netPnl, totalReturn: netPnl / 100_000, annualizedReturn: 0,
  sharpeRatio: 1, maxDrawdownPercent: 0, totalTrades: 2, winRate: 0.5, totalCommissions: 0, cashEventIncome: 0, fillCount: 4, tradingDays: 15
});

function run(threshold: number, size: number, objective: number | null): StrategyBuilderResearchRun {
  return objective === null
    ? { parameters: { threshold, size }, error: "No bars." }
    : { parameters: { threshold, size }, objective, summary: summary(objective), ruleContribution: objective };
}

function experiment(patch: Partial<StrategyBuilderSweepExperiment> = {}): StrategyBuilderSweepExperiment {
  return {
    experimentId: "20261201090000000-aaaaaaaa",
    definitionId: "weekly-dip",
    createdAt: "2026-12-01T09:00:00+00:00",
    definitionRevision: "0123456789abcdef0123",
    economicFingerprint: "fedcba",
    datasetIdentity: UNPINNED_DATASET,
    workingSetId: null,
    dataSources: [{ symbol: "DIP", source: "ALPHA", bars: 15 }],
    assumptions: { from: "2021-03-01", to: "2021-03-21", initialCash: 100_000 },
    objective: "RuleContribution",
    parameters: [{ name: "threshold", values: [70, 95] }, { name: "size", values: [0.25, 0.5] }],
    runs: [run(70, 0.25, 120), run(70, 0.5, 240), run(95, 0.25, -30), run(95, 0.5, null)],
    bestRun: 1,
    selection: {
      status: "Computed", trials: 3, priorTrials: 2, countedPriorTrials: 2, deflatedSharpe: 0.62,
      expectedMaximumAnnualizedSharpe: 1.4, method: []
    },
    stability: {
      neighbours: [{ parameter: "threshold", value: 95, run: 3, objective: null }, { parameter: "size", value: 0.25, run: 0, objective: 120 }],
      worstNeighbourObjective: 120, worstRetention: 0.5, unscoredNeighbours: 1
    },
    overfitting: { status: "Computed", trials: 3, runsLeftOut: 0, probabilityOfOverfitting: 0.25, partitions: 4, splits: 6, method: [] },
    trials: { definitionId: "weekly-dip", combinationsCounted: 3, countedPriorTrials: 2, declaredPriorTrials: 0, recorded: true, distinctTrialsOnRecord: 5 },
    warnings: ["The best combination was chosen on the same data it is scored on."],
    contentHash: "hash",
    ...patch
  } as StrategyBuilderSweepExperiment;
}

const later = experiment({
  experimentId: "20261202090000000-bbbbbbbb",
  createdAt: "2026-12-02T09:00:00+00:00",
  datasetIdentity: "sealed-identity-1",
  workingSetId: "weeks",
  runs: [run(70, 0.25, 80), run(70, 0.5, 90), run(95, 0.25, 10), run(95, 0.5, 20)],
  selection: { status: "Computed", trials: 4, priorTrials: 3, countedPriorTrials: 3, deflatedSharpe: 0.97, method: [] }
});

function headline(source: StrategyBuilderSweepExperiment): StrategyBuilderSweepExperimentSummary {
  const best = typeof source.bestRun === "number" ? source.runs[source.bestRun] : null;
  return {
    experimentId: source.experimentId, createdAt: source.createdAt, definitionRevision: source.definitionRevision,
    datasetIdentity: source.datasetIdentity, from: source.assumptions.from, to: source.assumptions.to, objective: source.objective,
    parameters: source.parameters, combinations: source.runs.length, combinationsFailed: source.runs.filter((item) => !item.summary).length,
    bestParameters: best?.parameters ?? null, bestObjective: best?.objective ?? null, deflatedSharpe: source.selection?.deflatedSharpe ?? null,
    probabilityOfOverfitting: source.overfitting?.probabilityOfOverfitting ?? null, worstRetention: source.stability?.worstRetention ?? null
  };
}

describe("reading a kept sweep back", () => {
  it("lays out the kept cells the way the live sweep's heatmap does", () => {
    const grid = buildExperimentGrid(experiment());

    expect(grid?.rowParameter).toBe("threshold");
    expect(grid?.columnParameter).toBe("size");
    expect(grid?.rows.map((row) => row.cells.map((cell) => cell?.objective ?? null))).toEqual([[120, 240], [-30, null]]);
    expect(grid?.rows[0]?.cells[1]?.best).toBe(true);
    expect(grid?.rows[1]?.cells[1]?.failed).toBe(true);
    expect(experimentAsSweep(experiment()).bestRun).toBe(1);
    expect(buildExperimentGrid(experiment({ parameters: [{ name: "threshold", values: [70] }], runs: [{ parameters: { threshold: 70 }, objective: 1 }] }))).toBeNull();
  });

  it("annotates neighbour stability and the deflated Sharpe ratio", () => {
    const notes = annotateExperiment(experiment());

    expect(notes.stability).toMatch(/weakest neighbour keeps 50% of the best objective/);
    expect(notes.stability).toMatch(/1 neighbouring run produced no figure/);
    expect(notes.deflatedSharpe).toBe("62.0%");
    expect(notes.deflatedTone).toBe("warning");
    expect(annotateExperiment(later).deflatedTone).toBe("success");
    const unknown = annotateExperiment(experiment({ selection: { status: "NotComputable", trials: 1, priorTrials: 0, reason: "Too few." } }));
    expect(unknown.deflatedSharpe).toBe("Not computed");
    expect(unknown.deflatedTone).toBe("neutral");
    expect(annotateExperiment(experiment({ selection: { ...later.selection!, earlierCountUnreadable: true } })).deflatedTone)
      .toBe("warning");
  });

  it("never presents an unpinned sweep as sealed", () => {
    expect(describeExperimentDataset(experiment())).toMatch(/^Unpinned: the sweep read stored history as it stood/);
    expect(describeExperimentDataset({ datasetIdentity: UNPINNED_DATASET, workingSetId: "weeks" })).toMatch(/did not all verify one sealed dataset of working set weeks/);
    expect(describeExperimentDataset(later)).toBe("Sealed dataset sealed-identity-1 (working set weeks).");
  });

  it("compares two sweeps of one definition line by line, and refuses others", () => {
    const rows = buildExperimentComparison(experiment(), later);
    const row = (id: string) => rows.find((item) => item.id === id)!;

    expect(row("dataset")).toMatchObject({ left: "Unpinned", right: "sealed-identity-1", differs: true });
    expect(row("combinations")).toMatchObject({ left: "4 (1 failed)", right: "4", differs: true });
    expect(row("deflated")).toMatchObject({ left: "62.0%", right: "97.0%" });
    expect(row("objective").differs).toBe(false);
    expect(row("trials").left).toBe("5");
    expect(compareBlocker([experiment(), later])).toBeNull();
    expect(compareBlocker([experiment()])).toMatch(/Choose 2/);
    expect(compareBlocker([experiment(), { ...later, definitionId: "another" }])).toMatch(/same saved definition/);
  });
});

describe("the kept sweeps list", () => {
  beforeEach(() => {
    vi.mocked(getStrategyBuilderSweepExperiments).mockReset();
    vi.mocked(getStrategyBuilderSweepExperiment).mockReset();
  });

  it("reopens a kept sweep with its heatmap and luck notes", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderSweepExperiments).mockResolvedValue({
      definitionId: "weekly-dip", experiments: [headline(later), headline(experiment())], unreadable: 1
    });
    vi.mocked(getStrategyBuilderSweepExperiment).mockImplementation(async (_definition, id) => (id === later.experimentId ? later : experiment()));

    const { container } = render(<RetainedSweepExperiments definitionId="weekly-dip" refreshKey={null} />);
    const table = await screen.findByRole("table", { name: "Kept sweeps" });
    expect(within(table).getAllByRole("row")).toHaveLength(3);
    expect(screen.getByText("Some kept sweeps could not be read")).toBeInTheDocument();

    await user.click(within(table).getAllByRole("button", { name: /^Open the sweep kept/ })[1]!);

    const view = await screen.findByTestId("strategy-builder-sweep-experiment");
    expect(getStrategyBuilderSweepExperiment).toHaveBeenCalledWith("weekly-dip", experiment().experimentId, expect.anything());
    expect(within(view).getByTestId("strategy-builder-sweep-heatmap")).toBeInTheDocument();
    expect(within(view).getByTestId("strategy-builder-sweep-experiment-stability")).toHaveTextContent(/keeps 50% of the best objective/);
    expect(within(view).getByLabelText("Chance the best Sharpe beats luck (deflated): 62.0%")).toBeInTheDocument();
    expect(view).toHaveTextContent(/Unpinned: the sweep read stored history as it stood/);
    expect((await axe(container)).violations).toEqual([]);
  });

  it("sets two kept sweeps side by side", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderSweepExperiments).mockResolvedValue({
      definitionId: "weekly-dip", experiments: [headline(later), headline(experiment())], unreadable: 0
    });
    vi.mocked(getStrategyBuilderSweepExperiment).mockImplementation(async (_definition, id) => (id === later.experimentId ? later : experiment()));

    render(<RetainedSweepExperiments definitionId="weekly-dip" />);
    const table = await screen.findByRole("table", { name: "Kept sweeps" });
    const compare = within(table).getAllByRole("button", { name: /^Compare the sweep kept/ });
    await user.click(compare[0]!);
    expect(screen.getByText("Choose one more kept sweep to compare.")).toBeInTheDocument();
    await user.click(compare[1]!);

    const comparison = await screen.findByTestId("strategy-builder-sweep-experiment-compare");
    expect(within(comparison).getAllByTestId("strategy-builder-sweep-experiment")).toHaveLength(2);
    const rows = within(within(comparison).getByRole("table", { name: "Kept sweeps compared" })).getAllByRole("row");
    expect(rows.some((row) => /Dataset/.test(row.textContent ?? "") && /sealed-identity-1/.test(row.textContent ?? ""))).toBe(true);
  });

  it("says when the definition is no longer saved, and when a kept sweep cannot be loaded", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderSweepExperiments).mockRejectedValueOnce(
      new ApiError({ path: "/x", status: 404, responseBody: JSON.stringify({ error: "The strategy definition was not found." }) }));
    const { unmount } = render(<RetainedSweepExperiments definitionId="weekly-dip" />);
    expect(await screen.findByText("This definition is no longer saved, so no sweeps are kept for it.")).toBeInTheDocument();
    unmount();

    vi.mocked(getStrategyBuilderSweepExperiments).mockResolvedValue({ definitionId: "weekly-dip", experiments: [headline(experiment())], unreadable: 0 });
    vi.mocked(getStrategyBuilderSweepExperiment).mockRejectedValue(new ApiError({ path: "/x", status: 404 }));
    render(<RetainedSweepExperiments definitionId="weekly-dip" />);
    await user.click(await screen.findByRole("button", { name: /^Open the sweep kept/ }));
    expect(await screen.findByText("The kept sweep could not be loaded")).toBeInTheDocument();
  });

  it("lists nothing yet for a saved definition without kept sweeps", async () => {
    vi.mocked(getStrategyBuilderSweepExperiments).mockResolvedValue({ definitionId: "weekly-dip", experiments: [], unreadable: 0 });
    render(<RetainedSweepExperiments definitionId="weekly-dip" />);
    expect(await screen.findByText(/No sweep has been kept for this definition yet/)).toBeInTheDocument();
    await waitFor(() => expect(getStrategyBuilderSweepExperiment).not.toHaveBeenCalled());
  });
});
