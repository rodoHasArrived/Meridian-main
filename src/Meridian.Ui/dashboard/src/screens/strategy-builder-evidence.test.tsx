import { requestConfirmation } from "@/lib/request-confirmation";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import {
  getStrategyBuilderCatalog,
  getStrategyBuilderDefinition,
  getStrategyBuilderDefinitions,
  getStrategyBuilderDividends,
  getStrategyBuilderExamples,
  getStrategyBuilderResearch,
  recordStrategyBuilderEvidence,
  reproduceStrategyBuilderEvidence,
  runStrategyBuilderProviderSensitivity,
  saveStrategyBuilderThesis,
  validateStrategyBuilderDefinition
} from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import type { StrategyBuilderEvidenceEntry, StrategyBuilderResearchFile, StrategyDefinition } from "@/types";
import { DIRTY_RECORD_REASON, SAVE_FIRST_EMPTY_STATE, TOLERANCE_RECORD_REASON } from "./strategy-builder-evidence.view-model";
import { StrategyBuilderScreen } from "./strategy-builder-screen";

vi.mock("@/lib/request-confirmation", () => ({ requestConfirmation: vi.fn() }));
vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/strategy-builder.api")>("@/lib/api/strategy-builder.api");
  return {
    deleteStrategyBuilderDefinition: vi.fn(),
    deleteStrategyBuilderDividends: vi.fn(),
    getStrategyBuilderCatalog: vi.fn(),
    getStrategyBuilderDefinition: vi.fn(),
    getStrategyBuilderDefinitions: vi.fn(),
    getStrategyBuilderDividendHistory: vi.fn(),
    getStrategyBuilderDividends: vi.fn(),
    getStrategyBuilderExamples: vi.fn(),
    getStrategyBuilderResearch: vi.fn(),
    importStrategyBuilderDividends: vi.fn(),
    readStrategyBuilderSaveConflict: actual.readStrategyBuilderSaveConflict,
    recordStrategyBuilderEvidence: vi.fn(),
    reproduceStrategyBuilderEvidence: vi.fn(),
    runStrategyBuilderBacktest: vi.fn(),
    runStrategyBuilderProviderSensitivity: vi.fn(),
    runStrategyBuilderCostSensitivity: vi.fn(),
    runStrategyBuilderSweep: vi.fn(),
    runStrategyBuilderWalkForward: vi.fn(),
    saveStrategyBuilderDefinition: vi.fn(),
    saveStrategyBuilderThesis: vi.fn(),
    searchSecurities: vi.fn(),
    validateStrategyBuilderDefinition: vi.fn()
  };
});

const definition: StrategyDefinition = {
  name: "Pair rotation",
  description: "",
  version: "1",
  instruments: [{ alias: "A", symbol: "AAA", constants: {} }],
  parameters: { window: 20 },
  series: [],
  baseAllocations: [{ instrument: "A", weight: 0.5 }],
  rules: [],
  rebalances: [],
  halts: [],
  data: { maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: false },
  maxOpenTrades: 1,
  allowShort: false
};

const AUTHORITY = "This review reads retained research. It is not an approval, does not promote the strategy, and grants no authority to trade on paper or live.";

const backtestEntry: StrategyBuilderEvidenceEntry = {
  applicability: "Current",
  record: {
    evidenceId: "20260302140000000-0000aaaa", definitionId: "pair-rotation", definitionRevision: "rev-1-abcdef", economicFingerprint: "f",
    kind: "Backtest", recordedAt: "2026-03-02T14:00:00Z", recordedBy: "operator", note: "First look.",
    assumptions: { from: "2024-01-01", to: "2024-12-31" }, warnings: [],
    backtest: {
      summary: { netPnl: 1250.5, fillCount: 4 } as never, attribution: { ruleContribution: 300 } as never,
      dataQualityWarnings: [], outcomeFingerprint: "x"
    }
  }
};

function researchFile(patch: Partial<StrategyBuilderResearchFile> = {}): StrategyBuilderResearchFile {
  return {
    definitionId: "pair-rotation",
    currentRevision: "rev-1-abcdef",
    thesis: null,
    thesisHistory: [],
    evidence: [],
    unreadableRecords: 0,
    review: {
      outcome: "EvidenceIncomplete", assessedAt: "2026-03-02T14:00:00Z", maxEvidenceAgeDays: 90, supersededEvidence: 0, authority: AUTHORITY,
      requirements: [
        { id: "definition", title: "A definition that can be run", mandatory: true, status: "Satisfied", detail: "The saved definition has no errors.", evidenceIds: [] },
        { id: "backtest", title: "A retained backtest of the saved revision", mandatory: true, status: "Missing", detail: "No backtest is retained for the saved revision.", evidenceIds: [] },
        { id: "selection", title: "An account of the variants tried", mandatory: false, status: "ReviewRequired", detail: "None of the runs could be ranked.", evidenceIds: [] }
      ]
    },
    ...patch
  };
}

function panel() {
  return within(screen.getByTestId("strategy-builder-evidence"));
}

/** Opens the saved definition, waits for its research and, unless told otherwise, chooses the backtest window. */
async function openSaved(user: ReturnType<typeof userEvent.setup>, options: { dates?: boolean } = {}) {
  render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
  await user.click(await screen.findByRole("button", { name: "Open Pair rotation" }));
  await within(screen.getByTestId("strategy-builder-validation")).findByText("Runnable");
  await panel().findByTestId("strategy-builder-readiness");
  if (options.dates !== false) {
    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-01" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-12-31" } });
  }
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getStrategyBuilderCatalog).mockResolvedValue({ functions: [], fields: [], variables: [], operators: [] });
  vi.mocked(getStrategyBuilderExamples).mockResolvedValue([{ exampleId: "pair", title: "Pair rotation", summary: "", definition }]);
  vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([{
    definitionId: "pair-rotation", name: "Pair rotation", description: "", version: "1", revision: "rev-1-abcdef",
    updatedAt: "2026-03-01T10:00:00Z", updatedBy: "operator", symbols: ["AAA"], ruleCount: 0
  }]);
  vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({
    definitionId: "pair-rotation", revision: "rev-1-abcdef", updatedAt: "2026-03-01T10:00:00Z", updatedBy: "operator", definition
  });
  vi.mocked(getStrategyBuilderDividends).mockResolvedValue([]);
  vi.mocked(validateStrategyBuilderDefinition).mockResolvedValue({ isRunnable: true, diagnostics: [] });
  vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile());
  vi.mocked(requestConfirmation).mockResolvedValue(true);
});

describe("Strategy Builder retained research", () => {
  it("asks for the definition to be saved before anything is kept", async () => {
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
    await screen.findByRole("button", { name: "Load example: Pair rotation" });

    expect(panel().getByText(SAVE_FIRST_EMPTY_STATE)).toBeInTheDocument();
    expect(panel().queryByRole("button", { name: "Record backtest" })).not.toBeInTheDocument();
    expect(getStrategyBuilderResearch).not.toHaveBeenCalled();
  });

  it("loads the saved definition's research and shows the review line by line with its authority statement", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ evidence: [backtestEntry], unreadableRecords: 2 }));
    await openSaved(user, { dates: false });

    expect(vi.mocked(getStrategyBuilderResearch).mock.calls[0]?.[0]).toBe("pair-rotation");
    const review = within(panel().getByTestId("strategy-builder-readiness"));
    expect(review.getByText("Evidence incomplete")).toBeInTheDocument();
    expect(review.getByText(AUTHORITY)).toBeInTheDocument();
    const backtest = within(review.getByTestId("readiness-backtest"));
    expect(backtest.getByText("Missing")).toBeInTheDocument();
    expect(backtest.getByText("Required")).toBeInTheDocument();
    expect(backtest.getByText("No backtest is retained for the saved revision.")).toBeInTheDocument();
    const selection = within(review.getByTestId("readiness-selection"));
    expect(selection.getByText("Review")).toBeInTheDocument();
    expect(selection.getByText("Advisory")).toBeInTheDocument();
    expect(panel().getByText("2 stored records could not be read and are not counted.")).toBeInTheDocument();

    const table = within(panel().getByRole("table", { name: "Retained evidence" }));
    expect(table.getByText("Net P&L +1,250.50; rules added +300.00")).toBeInTheDocument();
    expect(table.getByText("Current")).toBeInTheDocument();
    expect(table.getByText("rev-1-ab")).toBeInTheDocument();
    expect(table.getByText("Not run again")).toBeInTheDocument();
  });

  it("inspects the recorded revision and shows when omitting one period removes a gain", async () => {
    const user = userEvent.setup();
    const base = { ...backtestEntry.record, backtest: null };
    const measured = {
      trainFrom: "2024-01-01", trainTo: "2024-01-31", testFrom: "2024-02-01", testTo: "2024-02-29",
      trainRunsFailed: 0, trainObjective: 12, selectedParameters: { window: 10 }, tradingDays: 20, status: "Measured" as const
    };
    const saved: StrategyBuilderEvidenceEntry = {
      applicability: "Superseded",
      record: {
        ...base, warnings: ["BBB has missing days."], kind: "WalkForward", definitionRevision: "rev-0-abcdef", assumptions: { from: "2024-01-01", to: "2024-03-29" },
        walkForward: {
          trainingDays: 31, testDays: 29, stepDays: 0, anchoredTraining: true, objective: "NetPnl",
          parameters: [{ name: "window", values: [10, 20] }], windows: 2, windowsScored: 2, outOfSampleClosedTrades: 4,
          meanTrainObjective: 12, meanTestObjective: 6, outOfSampleNetPnl: 12, outOfSampleRuleContribution: 2,
          diagnostics: {
            basis: "RuleContribution", datasetIdentity: "source-v1", measuredWindows: 2, positiveWindows: 1, pairedObjectives: 2,
            complete: true, total: 2, strongestIndex: 0, withoutStrongest: -8, dependsOnStrongest: true,
            windows: [
              { ...measured, index: 0, netPnl: 15, testObjective: 15, ruleContribution: 10, result: 10, withoutWindow: -8 },
              { ...measured, index: 1, trainTo: "2024-02-29", testFrom: "2024-03-01", testTo: "2024-03-29",
                selectedParameters: { window: 20 }, netPnl: -3, testObjective: -3, ruleContribution: -8, result: -8, withoutWindow: 10 }
            ]
          }
        }
      }
    };
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ evidence: [saved] }));
    await openSaved(user, { dates: false });
    expect(panel().getByText(/Rule contribution · 2 of 2 windows measured · Gain depends on one window/)).toBeInTheDocument();
    const inspect = panel().getByRole("button", { name: /Inspect windows recorded/ });
    inspect.focus();
    await user.keyboard("{Enter}");
    const detail = within(panel().getByRole("region", { name: "Recorded walk-forward study" }));
    expect(detail.getByRole("region", { name: "Parameter stability" })).toHaveTextContent("Selection changed in 1 of 1");
    expect(detail.queryByRole("button", { name: /Copy .* to editor/ })).not.toBeInTheDocument();
    expect(detail.getByText(/Revision rev-0-ab · Earlier revision/)).toBeInTheDocument();
    expect(detail.getByText("Sealed dataset source-v1")).toBeInTheDocument();
    expect(detail.getByRole("list", { name: "Recorded study warnings" })).toHaveTextContent("BBB has missing days.");
    const coverage = detail.getByRole("region", { name: "Test window coverage" });
    expect(coverage).toHaveTextContent("Total +2.00. Without the strongest test period (2024-02-01 to 2024-02-29) the total is -8.00.");
    expect(coverage).toHaveTextContent("The gain depends on that period.");
    const table = within(detail.getByRole("table", { name: "Walk-forward windows" }));
    expect(table.getByText("window = 20")).toBeInTheDocument();
    expect(table.getByText("Total without this window")).toBeInTheDocument();
    expect(detail.getByRole("img", { name: "Net P&L by walk-forward window, training against test" })).toBeInTheDocument();
    await user.click(panel().getByRole("button", { name: /Hide windows recorded/ }));
    expect(panel().queryByRole("region", { name: "Recorded walk-forward study" })).not.toBeInTheDocument();
    expect(recordStrategyBuilderEvidence).not.toHaveBeenCalled();
  });

  it("reads a study recorded with an embargo as consistent and says how many days were left unused", async () => {
    const user = userEvent.setup();
    const base = { ...backtestEntry.record, backtest: null };
    const measured = {
      trainFrom: "2024-01-01", trainTo: "2024-01-31", testFrom: "2024-02-04", testTo: "2024-03-03",
      trainRunsFailed: 0, trainObjective: 12, selectedParameters: { window: 10 }, tradingDays: 20, status: "Measured" as const
    };
    const saved: StrategyBuilderEvidenceEntry = {
      applicability: "Current",
      record: {
        ...base, kind: "WalkForward", assumptions: { from: "2024-01-01", to: "2024-04-30" },
        walkForward: {
          trainingDays: 31, testDays: 29, stepDays: 0, anchoredTraining: true, embargoDays: 3, objective: "NetPnl",
          parameters: [{ name: "window", values: [10, 20] }], windows: 2, windowsScored: 2, outOfSampleClosedTrades: 4,
          meanTrainObjective: 12, meanTestObjective: 6, outOfSampleNetPnl: 12, outOfSampleRuleContribution: 2,
          diagnostics: {
            basis: "RuleContribution", datasetIdentity: "source-v1", measuredWindows: 2, positiveWindows: 1, pairedObjectives: 2,
            complete: true, total: 2, strongestIndex: 0, withoutStrongest: -8, dependsOnStrongest: true,
            windows: [
              { ...measured, index: 0, netPnl: 15, testObjective: 15, ruleContribution: 10, result: 10, withoutWindow: -8 },
              { ...measured, index: 1, trainTo: "2024-02-29", testFrom: "2024-03-04", testTo: "2024-04-01",
                selectedParameters: { window: 20 }, netPnl: -3, testObjective: -3, ruleContribution: -8, result: -8, withoutWindow: 10 }
            ]
          }
        }
      }
    };
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ evidence: [saved] }));
    await openSaved(user, { dates: false });
    await user.click(panel().getByRole("button", { name: /Inspect windows recorded/ }));

    const detail = within(panel().getByRole("region", { name: "Recorded walk-forward study" }));
    expect(detail.getByText(/3 days left unused between training and test/)).toBeInTheDocument();
    expect(detail.queryByText(/Inconsistent selection history/)).not.toBeInTheDocument();
    expect(detail.getByRole("region", { name: "Parameter stability" })).toHaveTextContent("Selection changed in 1 of 1");
  });

  it("will not record while the editor holds unsaved edits", async () => {
    const user = userEvent.setup();
    await openSaved(user);
    const record = panel().getByRole("button", { name: "Record backtest" });
    await waitFor(() => expect(record).toBeEnabled());

    await user.type(screen.getByLabelText("Description"), " Edited.");

    await waitFor(() => expect(record).toBeDisabled());
    expect(record).toHaveAccessibleDescription(DIRTY_RECORD_REASON);
    await user.click(record);
    expect(recordStrategyBuilderEvidence).not.toHaveBeenCalled();
  });

  it("records a backtest for the saved revision without sending a definition, then reads the file again", async () => {
    const user = userEvent.setup();
    vi.mocked(recordStrategyBuilderEvidence).mockResolvedValue({ status: "Recorded", evidence: backtestEntry.record });
    await openSaved(user);
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ evidence: [backtestEntry] }));

    await user.type(panel().getByLabelText("Note kept with the record (optional)"), "First look.");
    const record = panel().getByRole("button", { name: "Record backtest" });
    await waitFor(() => expect(record).toBeEnabled());
    await user.click(record);

    await waitFor(() => expect(recordStrategyBuilderEvidence).toHaveBeenCalledTimes(1));
    const [definitionId, request] = vi.mocked(recordStrategyBuilderEvidence).mock.calls[0]!;
    expect(definitionId).toBe("pair-rotation");
    expect(request).toMatchObject({
      kind: "Backtest", expectedRevision: "rev-1-abcdef", note: "First look.",
      backtest: { from: "2024-01-01", to: "2024-12-31", initialCash: 100000 }
    });
    expect(request.backtest).not.toHaveProperty("definition");
    expect(await panel().findByText("Backtest recorded for the saved revision.")).toBeInTheDocument();
    expect(await panel().findByText("Net P&L +1,250.50; rules added +300.00")).toBeInTheDocument();
    expect(getStrategyBuilderResearch).toHaveBeenCalledTimes(2);
    expect(panel().getByLabelText("Note kept with the record (optional)")).toHaveValue("");
  });

  it("recovers from seven sources and uses the same scope for a study and explicit evidence rerun", async () => {
    const user = userEvent.setup();
    const storedSources = ["ALPHA", "BETA", "C", "D", "E", "F", "G"];
    const response = { validation: { isRunnable: true, diagnostics: [] }, storedSources, priceToleranceBasisPoints: 10 };
    vi.mocked(runStrategyBuilderProviderSensitivity)
      .mockResolvedValueOnce({ ...response, error: "Choose at most six sources." })
      .mockResolvedValueOnce({ ...response, runs: ["ALPHA", "G"].map(source => ({
        source, status: "Ran", coverage: [{ symbol: "AAA", source, bars: 30 }], missingSymbols: []
      })), comparisons: [] });
    vi.mocked(recordStrategyBuilderEvidence).mockResolvedValue({ status: "RevisionConflict", error: "Revision changed." });
    await openSaved(user);
    await user.click(screen.getByRole("tab", { name: "Data sources" }));
    const study = within(screen.getByRole("form", { name: "Source comparison settings" }));
    const compare = study.getByRole("button", { name: "Compare sources" });
    const record = panel().getByRole("button", { name: "Record source comparison" });
    await waitFor(() => expect(compare).toBeEnabled());
    await user.click(compare);
    expect(runStrategyBuilderProviderSensitivity).toHaveBeenCalledTimes(1);
    await user.click(await study.findByRole("button", { name: "ALPHA" }));
    expect(compare).toBeDisabled();
    expect(record).toBeDisabled();
    await user.click(study.getByRole("button", { name: "G" }));
    expect(screen.getByLabelText("Source names")).toHaveValue("ALPHA\nG");
    await user.click(compare);
    expect(await screen.findByText(/Stored sources left out/)).toHaveTextContent("BETA, C, D, E, F");
    const calls = vi.mocked(runStrategyBuilderProviderSensitivity).mock.calls;
    expect(calls[0]![0]).not.toHaveProperty("sources");
    const scope = { sources: ["ALPHA", "G"], priceToleranceBasisPoints: 10 };
    expect(calls[1]![0]).toEqual({ ...scope, backtest: calls[0]![0].backtest });
    expect(recordStrategyBuilderEvidence).not.toHaveBeenCalled();
    await user.click(record);
    expect(vi.mocked(recordStrategyBuilderEvidence).mock.calls[0]![1]).toMatchObject({
      ...scope, kind: "SourceAgreement", expectedRevision: "rev-1-abcdef", backtest: { from: "2024-01-01", to: "2024-12-31" }
    });
    await user.click(screen.getByRole("checkbox", { name: "Choose a subset" }));
    expect(screen.getByTestId("strategy-builder-source-results")).toHaveTextContent(/changed/i);
    expect(runStrategyBuilderProviderSensitivity).toHaveBeenCalledTimes(2);
  });

  it("shows a partial retained study without a pair, preserving sub-hundredth tolerances and unknown inventory", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ evidence: [{
      applicability: "Current",
      record: {
        ...backtestEntry.record, kind: "SourceAgreement", backtest: null, warnings: ["B has no bars for AAA."],
        sourceAgreement: {
          priceToleranceBasisPoints: 0.001,
          sources: [{ source: "A", status: "Ran" }, { source: "B", status: "IncompleteCoverage" }, { source: "C", status: "Failed" }],
          comparisons: []
        }
      }
    }] }));
    await openSaved(user);
    await user.click(panel().getByRole("button", { name: /Inspect sources recorded/ }));
    const detail = panel().getByRole("region", { name: "Recorded source paths" });
    expect(detail).toHaveTextContent("Price tolerance 0.001 bp");
    expect(detail).toHaveTextContent("Inventory unavailable");
    expect(detail).toHaveTextContent("No pair comparison was recorded");
    expect(within(detail).getByRole("list", { name: "Recorded study warnings" })).toHaveTextContent("B has no bars for AAA.");
    expect(detail).toHaveTextContent("B · Incomplete coverage");
    expect(detail).toHaveTextContent("C · Failed");
    await user.click(panel().getByRole("button", { name: /Hide sources recorded/ }));
    expect(recordStrategyBuilderEvidence).not.toHaveBeenCalled();
  });

  it("inspects the recorded exit signal and missing fill comparison without rerunning the study", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ evidence: [{
      applicability: "Current",
      record: {
        ...backtestEntry.record, kind: "SourceAgreement", backtest: null,
        sourceAgreement: {
          priceToleranceBasisPoints: 10, datasetIdentity: "sealed-synthetic-2",
          sources: [{ source: "A", status: "Ran" }, { source: "B", status: "Ran" }],
          comparisons: [{
            first: "A", second: "B", agreement: "DifferentTrades", sharedEntries: 1, onlyInFirst: 0, onlyInSecond: 0,
            exitDifferences: 1, netPnlDifference: 0, totalReturnDifference: 0, netPnlSignDiffers: false,
            sharedDays: 4, disputedDays: 1, daysOnlyInFirst: 0, daysOnlyInSecond: 0, largestDifferenceBasisPoints: 101.01,
            impact: {
              firstRepeatedSessions: false, secondRepeatedSessions: false, sharedDates: 4, firstOnlyDates: 0, secondOnlyDates: 0, ambiguousDates: 0, differentDates: 0,
              firstDisputedClose: { date: "2024-01-05", symbol: "AAA", alias: "A", firstClose: "99.000000000000001", secondClose: "98" },
              firstDifferentExit: {
                date: "2024-01-05", rule: "dip", entryDate: "2024-01-03", firstExitDate: null, firstExitReason: null,
                secondExitDate: "2024-01-05", secondExitReason: "stop"
              },
              firstDifference: null, widestDifference: null, lastShared: { date: "2024-01-05", firstEquity: 100000, secondEquity: 100000, difference: 0 },
              firstMaxDrawdown: 0, secondMaxDrawdown: 0, firstFillCount: 1, secondFillCount: 1, differentFillDates: null,
              firstFillDifference: null, commissionDifference: 0, beforeCommissionDifference: 0, incomplete: true, needsReview: true
            }
          }]
        }
      }
    }] }));
    await openSaved(user);
    await user.click(panel().getByRole("button", { name: /Inspect sources recorded/ }));
    const detail = within(panel().getByRole("region", { name: "Recorded source paths" }));
    const summary = detail.getByText(/First differences by session/);
    summary.focus();
    expect(summary).toHaveFocus();
    await user.click(summary);
    expect(detail.getByText(/Different exit decisions on shared entries/)).toHaveTextContent("Different exit decisions on shared entries · 1");
    const trace = detail.getByRole("list", { name: "First differences for A and B" });
    expect(trace).toHaveTextContent("99.000000000000001");
    expect(trace).toHaveTextContent(/Exit decision.*dip.*Shared entry 2024-01-03.*A no exit recorded.*B 2024-01-05 \(stop\)/);
    expect(trace).not.toHaveTextContent("Simulated fills differ");
    expect(detail.getByText(/Fill comparison unavailable/)).toBeVisible();
    await user.click(summary);
    expect(trace).not.toBeVisible();
    expect(runStrategyBuilderProviderSensitivity).not.toHaveBeenCalled();
    expect(recordStrategyBuilderEvidence).not.toHaveBeenCalled();
  });

  it("records a source comparison at the tolerance entered on the Data sources tab, and shows what it found", async () => {
    const user = userEvent.setup();
    const sourceEntry: StrategyBuilderEvidenceEntry = {
      applicability: "Current",
      record: {
        ...backtestEntry.record, evidenceId: "20260302150000000-0000bbbb", kind: "SourceAgreement", note: null, backtest: null,
        sourceAgreement: {
          priceToleranceBasisPoints: 25,
          sources: [
            { source: "ALPHA", status: "Ran", netPnl: -625, totalReturn: -0.00625, entries: 1, closedTrades: 1, ruleContribution: -625 },
            { source: "BETA", status: "Ran", netPnl: -620, totalReturn: -0.0062, entries: 1, closedTrades: 1, ruleContribution: -620 }
          ],
          comparisons: [{
            first: "ALPHA", second: "BETA", agreement: "SameTradesDifferentResult", sharedEntries: 1, onlyInFirst: 0, onlyInSecond: 0,
            exitDifferences: 0, netPnlDifference: 5, totalReturnDifference: 0.00005, netPnlSignDiffers: false, ruleContributionSignDiffers: false,
            sharedDays: 30, disputedDays: 1, daysOnlyInFirst: 0, daysOnlyInSecond: 0, largestDifferenceBasisPoints: 31.2
          }]
        }
      }
    };
    vi.mocked(recordStrategyBuilderEvidence).mockResolvedValue({ status: "Recorded", evidence: sourceEntry.record });
    await openSaved(user);
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ evidence: [sourceEntry] }));
    const record = panel().getByRole("button", { name: "Record source comparison" });
    await waitFor(() => expect(record).toBeEnabled());

    // A tolerance that is not a number blocks this kind only, and says where to fix it.
    await user.click(screen.getByRole("tab", { name: "Data sources" }));
    const tolerance = screen.getByLabelText("Price tolerance (bps)");
    await user.clear(tolerance);
    await user.type(tolerance, "wide");
    await waitFor(() => expect(record).toBeDisabled());
    expect(record).toHaveAccessibleDescription(TOLERANCE_RECORD_REASON);
    expect(panel().getByRole("button", { name: "Record backtest" })).toBeEnabled();
    await user.click(record);
    expect(recordStrategyBuilderEvidence).not.toHaveBeenCalled();

    await user.clear(tolerance);
    await user.type(tolerance, "25");
    await waitFor(() => expect(record).toBeEnabled());
    await user.click(record);

    await waitFor(() => expect(recordStrategyBuilderEvidence).toHaveBeenCalledTimes(1));
    const [definitionId, request] = vi.mocked(recordStrategyBuilderEvidence).mock.calls[0]!;
    expect(definitionId).toBe("pair-rotation");
    expect(request).toMatchObject({
      kind: "SourceAgreement", expectedRevision: "rev-1-abcdef", priceToleranceBasisPoints: 25,
      backtest: { from: "2024-01-01", to: "2024-12-31" }
    });
    expect(request.backtest).not.toHaveProperty("definition");
    expect(request).not.toHaveProperty("sources");
    expect(await panel().findByText("Source comparison recorded for the saved revision.")).toBeInTheDocument();
    const table = within(panel().getByRole("table", { name: "Retained evidence" }));
    expect(await table.findByText("2 sources · matching decisions · 1 of 30 instrument-days disputed")).toBeInTheDocument();
    const inspect = table.getByRole("button", { name: /Inspect sources recorded/ });
    await user.click(inspect);
    expect(panel().getByRole("region", { name: "Recorded source paths" })).toHaveTextContent("no recorded equity path or fill comparison");
    expect(inspect).toHaveAttribute("aria-expanded", "true");
    await user.click(inspect);
    expect(panel().queryByRole("region", { name: "Recorded source paths" })).not.toBeInTheDocument();
    expect(recordStrategyBuilderEvidence).toHaveBeenCalledTimes(1);
    expect(table.getByText("Source comparison")).toBeInTheDocument();
    expect(table.queryByRole("button", { name: /Run again/ })).not.toBeInTheDocument();
  });

  it("shows the server's message when the saved definition has moved on, and reads the file again", async () => {
    const user = userEvent.setup();
    vi.mocked(recordStrategyBuilderEvidence).mockResolvedValue({
      status: "RevisionConflict", error: "The saved definition changed. Reopen the latest revision before recording evidence for it.", currentRevision: "rev-2"
    });
    await openSaved(user);

    const record = panel().getByRole("button", { name: "Record backtest" });
    await waitFor(() => expect(record).toBeEnabled());
    await user.click(record);

    expect(await panel().findByRole("alert")).toHaveTextContent("The saved definition changed. Reopen the latest revision before recording evidence for it.");
    await waitFor(() => expect(getStrategyBuilderResearch).toHaveBeenCalledTimes(2));
  });

  it("explains a role that may read research but not record it", async () => {
    const user = userEvent.setup();
    vi.mocked(reproduceStrategyBuilderEvidence).mockRejectedValue(new ApiError({ path: "/x", status: 403 }));
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ evidence: [backtestEntry] }));
    await openSaved(user, { dates: false });

    await user.click(panel().getByRole("button", { name: /Run again the backtest recorded/ }));

    expect(await panel().findByRole("alert")).toHaveTextContent("Your role can view strategies but cannot save, delete or backtest them.");
  });

  it("lists what changed since the revision the earlier evidence was run on", async () => {
    const user = userEvent.setup();
    const file = researchFile({ evidence: [{ ...backtestEntry, applicability: "Superseded" }] });
    file.review = {
      ...file.review, supersededEvidence: 3, supersededRevision: "rev-0-123456",
      changesSinceSupersededRevision: [
        { area: "labels", detail: "The description changed.", economic: false },
        { area: "parameters", detail: "window changed from 10 to 20.", economic: true }
      ]
    };
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(file);
    await openSaved(user, { dates: false });

    const superseded = within(panel().getByTestId("strategy-builder-superseded"));
    expect(superseded.getByText(/3 records were run on an earlier revision and do not count\./)).toBeInTheDocument();
    expect(superseded.getByText("rev-0-12")).toBeInTheDocument();
    const items = superseded.getAllByRole("listitem");
    expect(items[0]).toHaveTextContent("labels: The description changed. (label only)");
    expect(items[1]).toHaveTextContent("parameters: window changed from 10 to 20.");
    expect(items[1]).not.toHaveTextContent("label only");
    expect(within(panel().getByRole("table", { name: "Retained evidence" })).getByText("Earlier revision")).toBeInTheDocument();
  });

  it("runs a retained backtest again and shows that the result differs", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ evidence: [backtestEntry] }));
    const check = {
      checkId: "c-1", evidenceId: backtestEntry.record.evidenceId, checkedAt: "2026-03-05T14:00:00Z", checkedBy: "operator",
      outcome: "Diverged" as const, detail: "The same definition and assumptions produced a different result.",
      recordedNetPnl: 1250.5, observedNetPnl: 900, recordedFillCount: 4, observedFillCount: 4
    };
    vi.mocked(reproduceStrategyBuilderEvidence).mockResolvedValue({ status: "Recorded", check });
    await openSaved(user, { dates: false });
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ evidence: [{ ...backtestEntry, latestCheck: check }] }));

    await user.click(panel().getByRole("button", { name: /Run again the backtest recorded/ }));

    await waitFor(() => expect(reproduceStrategyBuilderEvidence).toHaveBeenCalledTimes(1));
    expect(vi.mocked(reproduceStrategyBuilderEvidence).mock.calls[0]?.slice(0, 2)).toEqual(["pair-rotation", backtestEntry.record.evidenceId]);
    expect(await panel().findByText("Run again: the result is different. The review now reports the backtest as stale.")).toBeInTheDocument();
    const table = within(panel().getByRole("table", { name: "Retained evidence" }));
    expect(await table.findByText("Diverged")).toBeInTheDocument();
    expect(table.getByText(/Net P&L \+1,250\.50 then, \+900\.00 now\./)).toBeInTheDocument();
  });

  it("prefills the thesis, refuses one with no disproving result, and records a new version", async () => {
    const user = userEvent.setup();
    const recorded = {
      sequence: 2, recordedAt: "2026-03-02T14:00:00Z", recordedBy: "operator", definitionRevision: "rev-1-abcdef",
      thesis: { rationale: "Yields converge.", expectedEdge: "The gap.", falsificationCriterion: "Rules add nothing after costs." }
    };
    vi.mocked(getStrategyBuilderResearch).mockResolvedValue(researchFile({ thesis: recorded, thesisHistory: [{ ...recorded, sequence: 1 }, recorded] }));
    vi.mocked(saveStrategyBuilderThesis).mockResolvedValue({ status: "Recorded", thesis: { ...recorded, sequence: 3 } });
    await openSaved(user, { dates: false });

    const form = within(panel().getByRole("form", { name: "Thesis" }));
    const criterion = form.getByLabelText("What result would mean the idea is wrong?");
    await waitFor(() => expect(criterion).toHaveValue("Rules add nothing after costs."));
    expect(form.getByText(/1 earlier version is kept\./)).toBeInTheDocument();

    await user.clear(criterion);
    await user.click(form.getByRole("button", { name: "Save thesis" }));
    expect(form.getByText("Say what result would mean the idea is wrong.")).toBeInTheDocument();
    expect(saveStrategyBuilderThesis).not.toHaveBeenCalled();

    await user.type(criterion, "Out-of-sample contribution is negative.");
    await user.click(form.getByRole("button", { name: "Save thesis" }));
    await waitFor(() => expect(saveStrategyBuilderThesis).toHaveBeenCalledTimes(1));
    expect(vi.mocked(saveStrategyBuilderThesis).mock.calls[0]?.slice(0, 2)).toEqual(["pair-rotation", {
      rationale: "Yields converge.", expectedEdge: "The gap.", falsificationCriterion: "Out-of-sample contribution is negative."
    }]);
    expect(await panel().findByText("Thesis recorded as version 3.")).toBeInTheDocument();
  });

  it("does not carry one definition's thesis into another while that one's research is still loading", async () => {
    const user = userEvent.setup();
    const recorded = {
      sequence: 1, recordedAt: "2026-03-02T14:00:00Z", recordedBy: "operator", definitionRevision: "rev-1-abcdef",
      thesis: { rationale: "Yields converge.", expectedEdge: "The gap.", falsificationCriterion: "Rules add nothing after costs." }
    };
    vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([
      { definitionId: "pair-rotation", name: "Pair rotation", description: "", version: "1", revision: "rev-1-abcdef",
        updatedAt: "2026-03-01T10:00:00Z", updatedBy: "operator", symbols: ["AAA"], ruleCount: 0 },
      { definitionId: "other-idea", name: "Other idea", description: "", version: "1", revision: "rev-9-fedcba",
        updatedAt: "2026-03-01T09:00:00Z", updatedBy: "operator", symbols: ["AAA"], ruleCount: 0 }
    ]);
    vi.mocked(getStrategyBuilderDefinition).mockImplementation(async (id: string) => id === "other-idea"
      ? { definitionId: "other-idea", revision: "rev-9-fedcba", updatedAt: "2026-03-01T09:00:00Z", updatedBy: "operator", definition: { ...definition, name: "Other idea" } }
      : { definitionId: "pair-rotation", revision: "rev-1-abcdef", updatedAt: "2026-03-01T10:00:00Z", updatedBy: "operator", definition });
    // The first definition's research arrives; the second one's never does.
    vi.mocked(getStrategyBuilderResearch).mockImplementation((id: string) => id === "other-idea"
      ? new Promise<StrategyBuilderResearchFile>(() => undefined)
      : Promise.resolve(researchFile({ thesis: recorded, thesisHistory: [recorded] })));
    await openSaved(user, { dates: false });
    const criterion = () => within(panel().getByRole("form", { name: "Thesis" })).getByLabelText("What result would mean the idea is wrong?");
    await waitFor(() => expect(criterion()).toHaveValue("Rules add nothing after costs."));

    await user.click(screen.getByRole("button", { name: "Open Other idea" }));
    await panel().findByText("Loading retained research.");

    await waitFor(() => expect(criterion()).toHaveValue(""));
    const save = within(panel().getByRole("form", { name: "Thesis" })).getByRole("button", { name: "Save thesis" });
    expect(save).toBeDisabled();
    fireEvent.submit(panel().getByRole("form", { name: "Thesis" }));
    expect(saveStrategyBuilderThesis).not.toHaveBeenCalled();
  });
});
