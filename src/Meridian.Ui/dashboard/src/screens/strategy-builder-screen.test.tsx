import { requestConfirmation } from "@/lib/request-confirmation";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import {
  deleteStrategyBuilderDefinition,
  getStrategyBuilderCatalog,
  getStrategyBuilderDefinition,
  getStrategyBuilderDefinitions,
  getStrategyBuilderDividends,
  getStrategyBuilderSavedScans,
  getStrategyBuilderExamples,
  runStrategyBuilderBacktest,
  saveStrategyBuilderDefinition,
  searchSecurities,
  validateStrategyBuilderDefinition
} from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import { getResearchWorkingSets } from "@/lib/api/research-working-sets.api";
import type {
  SecurityMasterEntry,
  StrategyBuilderBacktestResponse,
  StrategyBuilderCatalog,
  StrategyBuilderDefinitionSummary,
  StrategyBuilderValidation,
  StrategyDefinition,
  StrategyInstrumentCard
} from "@/types";
import { CONFLICT_TITLE, RESEARCH_BACKTEST_NOTICE } from "./strategy-builder-screen.copy";
import { StrategyBuilderScreen } from "./strategy-builder-screen";

vi.mock("@/lib/request-confirmation", () => ({ requestConfirmation: vi.fn() }));
vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/strategy-builder.api")>("@/lib/api/strategy-builder.api");
  return {
    deleteStrategyBuilderDefinition: vi.fn(),
    getStrategyBuilderCatalog: vi.fn(),
    getStrategyBuilderDefinition: vi.fn(),
    getStrategyBuilderDefinitions: vi.fn(),
    getStrategyBuilderDividends: vi.fn(),
    deleteStrategyBuilderSavedScan: vi.fn(),
    getStrategyBuilderSavedScans: vi.fn(),
    getStrategyBuilderScanSymbols: vi.fn(),
    runStrategyBuilderPairStatistics: vi.fn(),
    runStrategyBuilderSavedScan: vi.fn(),
    runStrategyBuilderSignalScan: vi.fn(),
    runStrategyBuilderUniverseScan: vi.fn(),
    saveStrategyBuilderScan: vi.fn(),
    getStrategyBuilderExamples: vi.fn(),
    readStrategyBuilderSaveConflict: actual.readStrategyBuilderSaveConflict,
    runStrategyBuilderBacktest: vi.fn(),
    saveStrategyBuilderDefinition: vi.fn(),
    searchSecurities: vi.fn(),
    validateStrategyBuilderDefinition: vi.fn()
  };
});

vi.mock("@/lib/api/research-working-sets.api", () => ({ getResearchWorkingSets: vi.fn() }));

const WORKING_SET_ID = "ws-0123456789abcdef0123456789abcdef";

const exampleDefinition: StrategyDefinition = {
  name: "Pair rotation",
  description: "Rotate between two instruments on a spread signal.",
  version: "1",
  instruments: [
    { alias: "A", symbol: "AAA", constants: { coupon: 1.5 } },
    { alias: "B", symbol: "BBB", constants: {} }
  ],
  parameters: { window: 20 },
  series: [{ name: "spread", expression: "A.close - B.close" }],
  baseAllocations: [{ instrument: "A", weight: 0.5 }],
  rules: [{
    name: "rotate", entry: "spread > 1", filters: [], notional: "capacity",
    legs: [{ instrument: "A", side: "Sell", weight: 1 }, { instrument: "B", side: "Buy", weight: 1 }],
    exits: [{ reason: "reverted", when: "spread < 0" }],
    entryOrderWorkingDays: 3, cooldownDays: 0, balanceLegs: false,
    entryOrder: { type: "Market", limitOffsetBps: 0 }, exitOrder: { type: "Market", limitOffsetBps: 0 }
  }],
  rebalances: [],
  halts: [],
  data: { maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: false },
  maxOpenTrades: 1,
  allowShort: false
};

/** The example as the editor holds it: written before versions existed, so builder-v1. */
const loadedExample: StrategyDefinition = { ...exampleDefinition, expressionSemantics: "builder-v1" };

const catalog: StrategyBuilderCatalog = {
  functions: [
    { name: "abs", category: "Math", signature: "abs(x)", description: "Absolute value.", parameters: [], seriesOnly: false },
    { name: "zscore", category: "Rolling", signature: "zscore(x, n)", description: "Rolling z-score.", parameters: [], seriesOnly: true }
  ],
  fields: [{ name: "close", description: "Closing price." }],
  variables: [{ name: "holding_days", description: "Days the trade has been open." }],
  operators: [{ name: "&&", description: "Both are true." }]
};

const savedSummary: StrategyBuilderDefinitionSummary = {
  definitionId: "pair-rotation", name: "Pair rotation", description: "", version: "1", revision: "rev-1",
  updatedAt: "2026-11-30T15:04:00Z", updatedBy: "operator", symbols: ["AAA", "BBB"], ruleCount: 1
};

const runnable: StrategyBuilderValidation = { isRunnable: true, diagnostics: [] };

/** Stands in for the validator: any expression mentioning `bogus` is an error on that series. */
function validate(definition: StrategyDefinition): StrategyBuilderValidation {
  const diagnostics = definition.series.flatMap((series, index) => series.expression.includes("bogus")
    ? [{ severity: "Error" as const, path: `series[${index}].expression`, message: "Unknown function 'bogus'." }]
    : []);
  if (!definition.name) diagnostics.push({ severity: "Error", path: "", message: "A definition needs at least one instrument." });
  return { isRunnable: diagnostics.length === 0, diagnostics };
}

const backtestResponse: StrategyBuilderBacktestResponse = {
  validation: runnable,
  summary: {
    initialCapital: 100000, finalEquity: 112345.68, netPnl: 12345.68, totalReturn: 0.1234568, annualizedReturn: 0.2581,
    sharpeRatio: 1.42, maxDrawdownPercent: 0.0875, totalTrades: 3, winRate: null, totalCommissions: 12.5,
    cashEventIncome: 0, fillCount: 2, tradingDays: 3
  },
  equity: [
    { date: "2024-01-02", equity: 100000 }, { date: "2024-01-03", equity: 99000 }, { date: "2024-01-04", equity: 112345.68 }
  ],
  fills: [
    { date: "2024-01-03", symbol: "AAA", quantity: -100, price: 25.125, commission: 1 },
    { date: "2024-01-03", symbol: "BBB", quantity: 80, price: 31.5, commission: 1 }
  ],
  journal: [
    { date: "2024-01-02", series: { spread: 0.4 }, events: [{ rule: "rotate", action: "Blocked", reason: "window_warming_up", notional: null }] },
    { date: "2024-01-03", series: { spread: 1.75 }, events: [{ rule: "rotate", action: "Enter", reason: null, notional: 25000 }] }
  ],
  seriesNames: ["spread"],
  warnings: ["AAA has 2 days without volume in the period."]
};

/** The same run as the service now reports it: with a baseline, attribution, trades and data quality. */
const attributedResponse: StrategyBuilderBacktestResponse = {
  ...backtestResponse,
  equity: [
    { date: "2024-01-02", equity: 100000, baselineEquity: 100000 },
    { date: "2024-01-03", equity: 99000, baselineEquity: 100400 },
    { date: "2024-01-04", equity: 112345.68, baselineEquity: 104200 }
  ],
  warnings: ["Applied 1 dividend from the Security Master.", "BBB closes rarely fall on a whole cent in 2019: prices look back-adjusted."],
  baseline: {
    initialCapital: 100000, finalEquity: 104200, netPnl: 4200, totalReturn: 0.042, annualizedReturn: 0.09,
    sharpeRatio: 0.8, maxDrawdownPercent: 0.03, totalTrades: 0, winRate: null, totalCommissions: 2,
    cashEventIncome: 150, fillCount: 1, tradingDays: 3
  },
  attribution: {
    netPnl: 12345.68, baselineNetPnl: 4200, ruleContribution: 8145.68, closedTradePnl: 7650.25,
    cashEventIncome: 90, baselineCashEventIncome: 150, commissions: 12.5, baselineCommissions: 2
  },
  trades: [
    {
      rule: "rotate", status: "Closed", entryDate: "2024-01-03", exitDate: "2024-01-04", exitReason: "reverted", closedDate: "2024-01-04",
      holdingDays: 1, notional: 25000, relativePnl: 7650.25, commissions: 8, return: 0.30601,
      legs: [
        { instrument: "A", symbol: "AAA", side: "Sell", entryQuantity: 1000, entryNotional: 25000, exitQuantity: 1000, exitNotional: 24000, commission: 4 },
        { instrument: "B", symbol: "BBB", side: "Buy", entryQuantity: 790, entryNotional: 24885, exitQuantity: 790, exitNotional: 31500, commission: 4 }
      ]
    },
    {
      rule: "rotate", status: "Open", entryDate: "2024-01-04", exitDate: null, exitReason: null, closedDate: null,
      holdingDays: null, notional: 26000, relativePnl: -130, commissions: 4.5, return: -0.005,
      legs: [{ instrument: "A", symbol: "AAA", side: "Sell", entryQuantity: 1040, entryNotional: 26000, exitQuantity: 0, exitNotional: 0, commission: 4.5 }]
    }
  ],
  tradeStatistics: {
    closedTrades: 1, unfinishedTrades: 1, wins: 1, winRate: 1, totalRelativePnl: 7650.25, averageReturn: 0.30601, medianReturn: 0.30601,
    bestReturn: 0.30601, worstReturn: 0.30601, averageHoldingDays: 1, totalCommissions: 8,
    byExitReason: [{ reason: "reverted", trades: 1, wins: 1, relativePnl: 7650.25, averageReturn: 0.30601 }]
  },
  dataQuality: {
    tradingDays: 3, daysWithCarriedPrice: 1,
    instruments: [
      { instrument: "A", symbol: "AAA", tradingDays: 3, printedDays: 3, carriedForwardDays: 0, staleDays: 0, daysBeforeFirstBar: 0,
        zeroVolumeDays: 2, firstBar: "2024-01-02", lastBar: "2024-01-04", wholeCentCloseShare: 0.99, suspectAdjustedYears: [] },
      { instrument: "B", symbol: "BBB", tradingDays: 3, printedDays: 2, carriedForwardDays: 1, staleDays: 0, daysBeforeFirstBar: 0,
        zeroVolumeDays: 0, firstBar: "2024-01-02", lastBar: "2024-01-04", wholeCentCloseShare: 0.12, suspectAdjustedYears: [2019] }
    ],
    warnings: ["BBB closes rarely fall on a whole cent in 2019: prices look back-adjusted."]
  }
};

const recordedCard: StrategyInstrumentCard = {
  alias: "A", symbol: "AAA", status: "Resolved",
  referenceConstants: { coupon: 1.375, dividend_rate: 0.055 },
  referenceDates: { call: "2027-03-15" },
  distributions: [{ exDate: "2026-08-14", amountPerShare: 0.25 }, { exDate: "2026-11-13", amountPerShare: 0.25 }],
  unsupportedActions: ["Merger on 2026-07-01 cannot be applied."],
  securityId: "sec-a", displayName: "AAA Preferred Series A", assetClass: "Equity", classification: "Preferred share",
  currency: "USD", issuer: "AAA Corp", exchange: "NYSE", country: "US", dividendType: "Fixed", dividendFrequency: "Quarterly",
  creditRating: "BBB-", identifiers: [{ kind: "Isin", value: "US0000000001" }]
};
const missingCard: StrategyInstrumentCard = {
  ...recordedCard, alias: "B", symbol: "BBB", status: "NotFound", referenceConstants: {}, referenceDates: {}, distributions: [],
  unsupportedActions: [], securityId: null, displayName: null, assetClass: null, classification: null, currency: null, issuer: null,
  exchange: null, country: null, dividendType: null, dividendFrequency: null, creditRating: null, identifiers: []
};

/** A validator with a Security Master: A resolves with recorded terms, B is unknown. */
function validateWithSecurityMaster(definition: StrategyDefinition): StrategyBuilderValidation {
  const base = validate(definition);
  const diagnostics = [...base.diagnostics];
  definition.instruments.forEach((instrument, index) => {
    if (instrument.symbol === "BBB") diagnostics.push({ severity: "Warning", path: `instruments[${index}].symbol`, message: "BBB is not in the Security Master." });
    if (instrument.symbol === "AAA" && "coupon" in instrument.constants) {
      diagnostics.push({ severity: "Warning", path: `instruments[${index}].constants.coupon`, message: "The typed coupon differs from the recorded 1.375." });
    }
  });
  diagnostics.push({ severity: "Warning", path: "instruments", message: "Recorded terms are read as they stand today." });
  return {
    isRunnable: base.isRunnable, diagnostics, securityMasterAvailable: true,
    instruments: definition.instruments.map((instrument) => (instrument.symbol === "AAA"
      ? { ...recordedCard, alias: instrument.alias }
      : { ...missingCard, alias: instrument.alias, symbol: instrument.symbol }))
  };
}

function securityEntry(securityId: string, ticker: string, displayName: string): SecurityMasterEntry {
  return {
    securityId, displayName, status: "Active",
    classification: { assetClass: "Equity", subType: null, primaryIdentifierKind: "Ticker", primaryIdentifierValue: ticker },
    economicDefinition: { currency: "USD", version: 1, effectiveFrom: null, effectiveTo: null } as SecurityMasterEntry["economicDefinition"]
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((yes) => { resolve = yes; });
  return { promise, resolve };
}

function renderScreen() {
  return render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
}

function nameField() {
  return screen.getByLabelText("Name", { selector: "#sb-name" });
}

async function loadExample(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole("button", { name: "Load example: Pair rotation" }));
  expect(nameField()).toHaveValue("Pair rotation");
}

function validationRegion() {
  return within(screen.getByTestId("strategy-builder-validation"));
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getStrategyBuilderCatalog).mockResolvedValue(catalog);
  vi.mocked(getStrategyBuilderExamples).mockResolvedValue([
    { exampleId: "pair", title: "Pair rotation", summary: "A two-instrument spread rotation.", definition: exampleDefinition }
  ]);
  vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([savedSummary]);
  vi.mocked(getStrategyBuilderDividends).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([]);
  vi.mocked(validateStrategyBuilderDefinition).mockImplementation(async (definition) => validate(definition));
  vi.mocked(requestConfirmation).mockResolvedValue(true);
  vi.mocked(getResearchWorkingSets).mockResolvedValue({ complete: true, problems: [], workingSets: [] });
});

describe("StrategyBuilderScreen", () => {
  it("loads an example, shows a finding beside its field, and runs a research backtest once runnable", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderBacktest).mockResolvedValue(backtestResponse);
    renderScreen();

    expect(screen.getAllByText(RESEARCH_BACKTEST_NOTICE).length).toBeGreaterThan(0);
    await loadExample(user);
    expect(await validationRegion().findByText("Runnable")).toBeInTheDocument();
    expect(validationRegion().getByRole("status")).toHaveAttribute("aria-live", "polite");

    // Edit: break the series expression. The finding lands on that field, not just in the summary.
    const expression = screen.getByLabelText("Series 1 expression");
    await user.type(expression, " + bogus(1)");
    expect(expression).toHaveValue("A.close - B.close + bogus(1)");
    const findings = await screen.findByTestId("findings-series[0].expression");
    expect(findings).toHaveTextContent("Error: Unknown function 'bogus'.");
    expect(expression).toHaveAttribute("aria-invalid", "true");
    expect(expression.getAttribute("aria-describedby")).toContain(findings.id);
    expect(validationRegion().getByText("Not runnable")).toBeInTheDocument();
    expect(validationRegion().getByText("1 error, 0 warnings. Fix the errors to run a backtest.")).toBeInTheDocument();
    expect(validationRegion().getByRole("link", { name: "Series: 1 error" })).toHaveAttribute("href", "#strategy-builder-section-series");
    const run = screen.getByRole("button", { name: /Run research backtest/ });
    expect(run).toBeDisabled();

    // Fix it and run.
    await user.clear(expression);
    await user.type(expression, "A.close - B.close");
    await waitFor(() => expect(screen.queryByTestId("findings-series[0].expression")).not.toBeInTheDocument());
    await validationRegion().findByText("Runnable");
    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-02" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-01-04" } });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    await waitFor(() => expect(runStrategyBuilderBacktest).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderBacktest).mock.calls[0][0]).toEqual({
      definition: loadedExample, from: "2024-01-02", to: "2024-01-04", initialCash: 100000, maxParticipationRate: 0.1,
      slippageBasisPoints: 5, commissionPerShare: 0.005, commissionMinimum: 1, corporateActions: "SecurityMaster",
      useStoredDividends: true, includeDailySeries: true
    });

    const results = within(await screen.findByTestId("strategy-builder-backtest-results"));
    // A response without the per-day columns or the signal breakdown still renders, and says what is missing.
    expect(within(results.getByTestId("strategy-builder-signal-chart")).getByText(/carries no day-by-day series/)).toBeInTheDocument();
    expect(results.queryByTestId("strategy-builder-blocked-signals")).not.toBeInTheDocument();
    expect(results.queryByTestId("strategy-builder-coverage-strip")).not.toBeInTheDocument();
    expect(results.getByRole("group", { name: "Total return: +12.35%" })).toBeInTheDocument();
    expect(results.getByRole("group", { name: "Max drawdown: 8.75%" })).toBeInTheDocument();
    expect(results.getByRole("group", { name: "Win rate: Not available" })).toBeInTheDocument();
    expect(results.getByRole("group", { name: "Final equity: 112,345.68" })).toBeInTheDocument();
    expect(results.getByRole("img", { name: "Backtest equity curve" })).toBeInTheDocument();
    const decisions = within(results.getByRole("table", { name: "Backtest decisions" }));
    expect(decisions.getByText("Entry blocked")).toBeInTheDocument();
    expect(decisions.getByText("window_warming_up")).toBeInTheDocument();
    expect(decisions.getByText("25,000.00")).toBeInTheDocument();
    expect(decisions.getByRole("columnheader", { name: /spread/ })).toBeInTheDocument();
    expect(decisions.getByText("1.75")).toBeInTheDocument();
    const fills = within(results.getByRole("table", { name: "Backtest fills" }));
    expect(fills.getByText("25.125")).toBeInTheDocument();
    expect(results.getByText("AAA has 2 days without volume in the period.")).toBeInTheDocument();

    // A response without the newer fields (an older service or fixture) shows none of their sections.
    for (const name of ["Strategy and baseline", "Attribution", "Trade statistics", "Trades", "Data quality", "Data quality warnings"]) {
      expect(results.queryByRole("region", { name })).not.toBeInTheDocument();
    }
    expect(results.queryByText(/Baseline/)).not.toBeInTheDocument();
  });

  it("runs a research backtest against a sealed working set and shows the frozen data basis", async () => {
    const user = userEvent.setup();
    vi.mocked(getResearchWorkingSets).mockResolvedValue({
      complete: true, problems: [], workingSets: [{
        workingSetId: WORKING_SET_ID, name: "pair-2024", purpose: null, symbols: ["AAA", "BBB"], from: "2024-01-02", to: "2024-01-31",
        eventTypes: [], datasetIdentity: "c".repeat(64), partitionCount: 44, totalBytes: 4096, coveredWeekdays: 44, expectedWeekdays: 44,
        sources: ["stooq"], usageRights: "NotEstablished", sealedBy: "researcher", sealedAtUtc: "2026-12-01T00:00:00Z",
        isActive: true, retiredAtUtc: null, retireReason: null
      }]
    });
    vi.mocked(runStrategyBuilderBacktest).mockResolvedValue({
      ...backtestResponse,
      workingSet: {
        workingSetId: WORKING_SET_ID, name: "pair-2024", datasetIdentity: "c".repeat(64), sealedAtUtc: "2026-12-01T00:00:00Z",
        verifiedAtUtc: "2026-12-13T00:00:00Z", partitionsVerified: 44, coverageGaps: [], usageRights: "NotEstablished"
      }
    });
    renderScreen();
    await loadExample(user);
    await validationRegion().findByText("Runnable");

    const basis = screen.getByLabelText("Market data the run reads");
    await screen.findByRole("option", { name: /Working set: pair-2024/ });
    await user.selectOptions(basis, WORKING_SET_ID);
    await user.click(screen.getByRole("button", { name: "Use the working set's dates" }));
    expect(screen.getByLabelText("From date")).toHaveValue("2024-01-02");
    expect(screen.getByLabelText("To date")).toHaveValue("2024-01-31");
    const run = screen.getByRole("button", { name: /Run research backtest/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    await waitFor(() => expect(runStrategyBuilderBacktest).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderBacktest).mock.calls[0][0]).toMatchObject({ from: "2024-01-02", to: "2024-01-31", workingSetId: WORKING_SET_ID });
    const results = within(await screen.findByTestId("strategy-builder-backtest-results"));
    expect(results.getByRole("heading", { name: "Data basis: working set pair-2024" })).toBeInTheDocument();
    expect(results.getByText(/44 partitions verified/)).toBeInTheDocument();
  });

  async function runBacktest(user: ReturnType<typeof userEvent.setup>, response: StrategyBuilderBacktestResponse) {
    vi.mocked(runStrategyBuilderBacktest).mockResolvedValue(response);
    renderScreen();
    await loadExample(user);
    await validationRegion().findByText("Runnable");
    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-02" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-01-04" } });
    const run = screen.getByRole("button", { name: /Run research backtest/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    return within(await screen.findByTestId("strategy-builder-backtest-results"));
  }

  it("shows the baseline, attribution, trades and data quality a backtest returns", async () => {
    const user = userEvent.setup();
    const results = await runBacktest(user, attributedResponse);

    // Data-quality findings get their own block and are not repeated among the other warnings.
    const quality = within(results.getByRole("region", { name: "Data quality warnings" }));
    expect(quality.getByRole("heading", { name: "1 data quality finding to weigh before trusting this result" })).toBeInTheDocument();
    expect(quality.getByText("BBB closes rarely fall on a whole cent in 2019: prices look back-adjusted.")).toBeInTheDocument();
    const other = within(results.getByRole("region", { name: "Backtest warnings" }));
    expect(other.getByText("Applied 1 dividend from the Security Master.")).toBeInTheDocument();
    expect(other.queryByText(/back-adjusted/)).not.toBeInTheDocument();

    // Baseline beside the strategy, and as a second line on the chart with a legend.
    const comparison = within(results.getByRole("table", { name: "Strategy and baseline figures" }));
    const netPnl = within(comparison.getByRole("rowheader", { name: "Net P&L" }).closest("tr") as HTMLElement);
    expect(netPnl.getByText("+12,345.68")).toBeInTheDocument();
    expect(netPnl.getByText("+4,200.00")).toBeInTheDocument();
    expect(netPnl.getByText("+8,145.68")).toBeInTheDocument();
    expect(results.getByRole("img", { name: "Backtest equity curve" })).toBeInTheDocument();
    expect(results.getByText("Strategy", { selector: "span" })).toBeInTheDocument();
    expect(results.getByText("Baseline (without trade rules)")).toBeInTheDocument();

    const attribution = within(results.getByRole("region", { name: "Attribution" }));
    expect(attribution.getByRole("group", { name: "Net P&L: +12,345.68" })).toBeInTheDocument();
    expect(attribution.getByRole("group", { name: "Baseline net P&L: +4,200.00" })).toBeInTheDocument();
    expect(attribution.getByRole("group", { name: "Rule contribution: +8,145.68" })).toBeInTheDocument();
    expect(attribution.getByRole("group", { name: "Closed-trade P&L: +7,650.25" })).toBeInTheDocument();
    expect(attribution.getByRole("group", { name: "Cash event income: 90.00, Baseline 150.00" })).toBeInTheDocument();
    expect(attribution.getByRole("group", { name: "Commissions: 12.50, Baseline 2.00" })).toBeInTheDocument();

    const statistics = within(results.getByRole("region", { name: "Trade statistics" }));
    expect(statistics.getByRole("group", { name: "Closed trades: 1" })).toBeInTheDocument();
    expect(statistics.getByRole("group", { name: "Unfinished trades: 1" })).toBeInTheDocument();
    expect(statistics.getByRole("group", { name: "Win rate: 100.00%" })).toBeInTheDocument();
    expect(statistics.getByRole("group", { name: "Average return: +30.60%" })).toBeInTheDocument();
    expect(statistics.getByRole("group", { name: "Median return: +30.60%" })).toBeInTheDocument();
    expect(statistics.getByRole("group", { name: "Best trade: +30.60%" })).toBeInTheDocument();
    expect(statistics.getByRole("group", { name: "Worst trade: +30.60%" })).toBeInTheDocument();
    expect(statistics.getByRole("group", { name: "Average holding days: 1.0" })).toBeInTheDocument();
    const reasons = within(statistics.getByRole("table", { name: "Closed trades by exit reason" }));
    expect(reasons.getByRole("rowheader", { name: "reverted" })).toBeInTheDocument();

    const trades = within(results.getByRole("table", { name: "Backtest trades" }));
    // Sortable headers carry a trailing sort indicator.
    const headers = trades.getAllByRole("columnheader").map((cell) => (cell.textContent ?? "").replace(/[↑↓↕]$/, "").trim());
    expect(headers).toEqual(["Rule", "Status", "Entry", "Exit", "Exit reason", "Holding days", "Notional", "Relative P&L", "Return", "Commissions", "Legs"]);
    const [closed, open] = trades.getAllByRole("row").slice(1).map((row) => within(row));
    expect(closed.getByText("Closed")).toBeInTheDocument();
    expect(closed.getByText("reverted")).toBeInTheDocument();
    expect(closed.getByText("+7,650.25")).toBeInTheDocument();
    expect(closed.getByText("+30.60%")).toBeInTheDocument();
    expect(closed.getByText("25,000.00")).toBeInTheDocument();
    const legs = closed.getAllByRole("listitem").map((item) => item.textContent);
    expect(legs).toEqual(["A · AAA Sell · entry 1,000 / exit 1,000", "B · BBB Buy · entry 790 / exit 790"]);
    expect(open.getByText("Open")).toBeInTheDocument();
    expect(open.getByText("-130.00")).toBeInTheDocument();
    expect(open.getByText("(marked)")).toBeInTheDocument();
    expect(open.getByRole("listitem")).toHaveTextContent("A · AAA Sell · entry 1,040 / exit 0");

    const dataQuality = within(results.getByRole("region", { name: "Data quality" }));
    expect(dataQuality.getByText(/3 trading days in the run; on 1 of\s+them/)).toBeInTheDocument();
    const bbb = within(dataQuality.getByRole("rowheader", { name: "B · BBB" }).closest("tr") as HTMLElement);
    expect(bbb.getByText("66.7%")).toBeInTheDocument();
    expect(bbb.getByText("2 of 3")).toBeInTheDocument();
    expect(bbb.getByText("12.0%")).toBeInTheDocument();
    expect(bbb.getByText("2019")).toBeInTheDocument();

    const audit = await axe(screen.getByTestId("strategy-builder-backtest-results"));
    expect(audit.violations.map((violation) => `${violation.id}: ${violation.nodes.map((node) => node.target.join(" ")).join(", ")}`)).toEqual([]);
  });

  it("shows no baseline or attribution for a definition without trade rules", async () => {
    const user = userEvent.setup();
    const results = await runBacktest(user, {
      ...backtestResponse, baseline: null, attribution: null, trades: [],
      tradeStatistics: {
        closedTrades: 0, unfinishedTrades: 0, wins: 0, winRate: null, totalRelativePnl: 0, averageReturn: null, medianReturn: null,
        bestReturn: null, worstReturn: null, averageHoldingDays: null, totalCommissions: 0, byExitReason: []
      },
      dataQuality: { tradingDays: 3, daysWithCarriedPrice: 0, instruments: [], warnings: [] }
    });

    expect(results.getByRole("img", { name: "Backtest equity curve" })).toBeInTheDocument();
    expect(results.queryByText(/Baseline/)).not.toBeInTheDocument();
    for (const name of ["Strategy and baseline", "Attribution", "Trade statistics", "Data quality", "Data quality warnings"]) {
      expect(results.queryByRole("region", { name })).not.toBeInTheDocument();
    }
    expect(within(results.getByRole("table", { name: "Backtest trades" })).getByText("The rules opened no trades in this period.")).toBeInTheDocument();
    expect(results.getByText("AAA has 2 days without volume in the period.")).toBeInTheDocument();
  });

  it("shows whole-definition findings in the summary and blocks the run", async () => {
    renderScreen();
    expect(await validationRegion().findByText("A definition needs at least one instrument.")).toBeInTheDocument();
    expect(validationRegion().getByText("Not runnable")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Run research backtest/ })).toBeDisabled();
  });

  it("ignores a validation response that arrives after a newer one", async () => {
    const user = userEvent.setup();
    renderScreen();
    await loadExample(user);
    await validationRegion().findByText("Runnable");

    const slow = deferred<StrategyBuilderValidation>();
    const fast = deferred<StrategyBuilderValidation>();
    vi.mocked(validateStrategyBuilderDefinition).mockReset();
    vi.mocked(validateStrategyBuilderDefinition).mockReturnValueOnce(slow.promise).mockReturnValueOnce(fast.promise);

    await user.type(nameField(), " A");
    await waitFor(() => expect(validateStrategyBuilderDefinition).toHaveBeenCalledTimes(1));
    await user.type(nameField(), "B");
    await waitFor(() => expect(validateStrategyBuilderDefinition).toHaveBeenCalledTimes(2));

    await act(async () => {
      fast.resolve({ isRunnable: true, diagnostics: [{ severity: "Warning", path: "name", message: "Newest result." }] });
    });
    expect(await screen.findByTestId("findings-name")).toHaveTextContent("Newest result.");
    await act(async () => {
      slow.resolve({ isRunnable: false, diagnostics: [{ severity: "Error", path: "name", message: "Stale result." }] });
    });
    expect(screen.getByTestId("findings-name")).toHaveTextContent("Newest result.");
    expect(screen.queryByText(/Stale result/)).not.toBeInTheDocument();
    expect(validationRegion().getByText("Runnable")).toBeInTheDocument();
  });

  it("debounces validation while typing", async () => {
    const user = userEvent.setup();
    renderScreen();
    await loadExample(user);
    await validationRegion().findByText("Runnable");
    vi.mocked(validateStrategyBuilderDefinition).mockClear();

    await user.type(screen.getByLabelText("Description"), "abcdef");
    await waitFor(() => expect(validateStrategyBuilderDefinition).toHaveBeenCalled());
    expect(validateStrategyBuilderDefinition).toHaveBeenCalledTimes(1);
    expect(vi.mocked(validateStrategyBuilderDefinition).mock.calls[0][0].description).toMatch(/abcdef$/);
  });

  it("inserts a vocabulary entry at the cursor of the last-focused expression", async () => {
    const user = userEvent.setup();
    renderScreen();
    await loadExample(user);

    await user.click(await screen.findByRole("button", { name: "Insert zscore" }));
    expect(await screen.findByText(/Click into an expression field first, then choose/)).toBeInTheDocument();

    const expression = screen.getByLabelText("Series 1 expression") as HTMLTextAreaElement;
    await user.click(expression);
    expression.setSelectionRange(0, 0);
    fireEvent.select(expression);
    await user.click(screen.getByRole("button", { name: "Insert zscore" }));
    expect(expression).toHaveValue("zscore(A.close - B.close");
    await waitFor(() => expect(expression).toHaveFocus());
    expect(expression.selectionStart).toBe(7);

    const vocabulary = within(screen.getByTestId("strategy-builder-vocabulary"));
    expect(vocabulary.getByText("Series only")).toBeInTheDocument();
    await user.type(vocabulary.getByLabelText("Search vocabulary"), "closing");
    expect(vocabulary.getByRole("button", { name: "Insert close" })).toBeInTheDocument();
    expect(vocabulary.queryByRole("button", { name: "Insert zscore" })).not.toBeInTheDocument();
  });

  it("adds, reorders and removes rows, and offers declared aliases in instrument pickers", async () => {
    const user = userEvent.setup();
    renderScreen();
    await loadExample(user);

    await user.click(screen.getByRole("button", { name: "Add series" }));
    await user.type(screen.getByLabelText("Series 2 name"), "z");
    await user.click(screen.getByRole("button", { name: "Move series 2 up" }));
    expect(screen.getByLabelText("Series 1 name")).toHaveValue("z");
    expect(screen.getByLabelText("Series 2 name")).toHaveValue("spread");
    expect(screen.getByRole("button", { name: "Move series 1 up" })).toBeDisabled();
    await user.click(screen.getByRole("button", { name: "Remove series 1" }));
    expect(screen.getByLabelText("Series 1 name")).toHaveValue("spread");
    expect(screen.queryByLabelText("Series 2 name")).not.toBeInTheDocument();

    const picker = screen.getByLabelText("Rule 1 leg 1 instrument");
    expect(within(picker).getAllByRole("option").map((option) => option.textContent)).toEqual(["Choose an instrument", "A", "B"]);

    await user.click(screen.getByRole("button", { name: "Add parameter" }));
    const value = screen.getByLabelText("Parameter param1 value");
    await user.clear(value);
    expect(screen.getByText("Enter a number.")).toBeInTheDocument();
    await user.type(value, "2.5");
    expect(screen.queryByText("Enter a number.")).not.toBeInTheDocument();

    // Renaming follows the typing; a name already in use is refused and the last free name is kept.
    const name = screen.getByLabelText("Parameter param1 name");
    await user.clear(name);
    expect(screen.getByText("Enter a name.")).toBeInTheDocument();
    await user.type(name, "window");
    expect(screen.getByText("That name is already used.")).toBeInTheDocument();
    await waitFor(() => {
      const latest = vi.mocked(validateStrategyBuilderDefinition).mock.calls.at(-1)?.[0];
      expect(latest?.parameters).toEqual({ window: 20, windo: 2.5 });
    });
  });

  it("opens the saved definition a link names", async () => {
    vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({ ...savedSummary, definition: { ...exampleDefinition, name: "Linked study" } });
    render(<MemoryRouter initialEntries={["/strategy/builder?definitionId=pair"]}><StrategyBuilderScreen /></MemoryRouter>);
    await waitFor(() => expect(nameField()).toHaveValue("Linked study"));
    expect(getStrategyBuilderDefinition).toHaveBeenCalledExactlyOnceWith("pair", expect.anything());
  });

  it("opens a saved definition, refuses to overwrite a newer revision, and offers to reload it", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({
      definitionId: "pair-rotation", revision: "rev-1", updatedAt: savedSummary.updatedAt, updatedBy: "operator", definition: exampleDefinition
    });
    vi.mocked(saveStrategyBuilderDefinition).mockRejectedValue(new ApiError({
      path: "/api/workstation/strategy/builder/definitions", status: 409,
      responseBody: JSON.stringify({ error: "The saved definition changed. Reopen the latest revision before saving.", currentRevision: "rev-2" })
    }));
    renderScreen();

    await user.click(await screen.findByRole("button", { name: "Open Pair rotation" }));
    expect(await screen.findByText('Opened "Pair rotation".')).toBeInTheDocument();
    expect(screen.getByText("No unsaved changes")).toBeInTheDocument();

    await user.type(screen.getByLabelText("Description"), " Edited.");
    expect(screen.getByText("Unsaved changes")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Save" }));

    const conflict = within(await screen.findByTestId("strategy-builder-conflict"));
    expect(conflict.getByText(CONFLICT_TITLE)).toBeInTheDocument();
    expect(saveStrategyBuilderDefinition).toHaveBeenCalledTimes(1);
    expect(vi.mocked(saveStrategyBuilderDefinition).mock.calls[0][0]).toMatchObject({
      definitionId: "pair-rotation", expectedRevision: "rev-1", definition: { description: `${exampleDefinition.description} Edited.` }
    });
    // Nothing was overwritten and the edit is still in the editor.
    expect(screen.getByLabelText("Description")).toHaveValue(`${exampleDefinition.description} Edited.`);
    expect(screen.getByText("Unsaved changes")).toBeInTheDocument();

    vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({
      definitionId: "pair-rotation", revision: "rev-2", updatedAt: savedSummary.updatedAt, updatedBy: "someone-else",
      definition: { ...exampleDefinition, description: "Changed elsewhere." }
    });
    await user.click(conflict.getByRole("button", { name: "Reload latest and discard my edits" }));
    await waitFor(() => expect(screen.getByLabelText("Description")).toHaveValue("Changed elsewhere."));
    expect(screen.queryByTestId("strategy-builder-conflict")).not.toBeInTheDocument();
    expect(screen.getByText("No unsaved changes")).toBeInTheDocument();
  });

  it("shows the expression semantics version and upgrades a builder-v1 definition into a new revision", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({
      definitionId: "pair-rotation", revision: "rev-1", updatedAt: savedSummary.updatedAt, updatedBy: "operator", definition: exampleDefinition
    });
    vi.mocked(saveStrategyBuilderDefinition).mockImplementation(async (request) => ({
      saved: { definitionId: "pair-rotation", revision: "rev-2", updatedAt: savedSummary.updatedAt, updatedBy: "operator", definition: request.definition },
      validation: runnable
    }));
    renderScreen();
    expect(await screen.findByTestId("strategy-builder-expression-semantics")).toHaveTextContent("Designer rules (v2)");
    expect(screen.queryByRole("button", { name: "Upgrade to Designer rules (v2)" })).not.toBeInTheDocument();

    await user.click(await screen.findByRole("button", { name: "Open Pair rotation" }));
    expect(await screen.findByText('Opened "Pair rotation".')).toBeInTheDocument();
    expect(screen.getByTestId("strategy-builder-expression-semantics")).toHaveTextContent("Original rules (v1)");
    expect(screen.getByText("No unsaved changes")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Upgrade to Designer rules (v2)" }));
    expect(screen.getByTestId("strategy-builder-expression-semantics")).toHaveTextContent("Designer rules (v2)");
    expect(screen.queryByRole("button", { name: "Upgrade to Designer rules (v2)" })).not.toBeInTheDocument();
    expect(screen.getByText("Unsaved changes")).toBeInTheDocument();
    await waitFor(() => expect(validateStrategyBuilderDefinition).toHaveBeenLastCalledWith(
      expect.objectContaining({ expressionSemantics: "aligned-v2" }), expect.anything()));

    await user.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(saveStrategyBuilderDefinition).toHaveBeenCalledTimes(1));
    expect(vi.mocked(saveStrategyBuilderDefinition).mock.calls[0][0]).toMatchObject({
      definitionId: "pair-rotation", expectedRevision: "rev-1", definition: { ...exampleDefinition, expressionSemantics: "aligned-v2" }
    });
    expect(await screen.findByText("No unsaved changes")).toBeInTheDocument();
  });

  it("saves a new definition under a chosen identifier, then saves changes against the returned revision", async () => {
    const user = userEvent.setup();
    vi.mocked(saveStrategyBuilderDefinition).mockImplementation(async (request) => ({
      saved: {
        definitionId: request.definitionId ?? "derived", revision: request.expectedRevision ? "rev-b" : "rev-a",
        updatedAt: savedSummary.updatedAt, updatedBy: "operator", definition: request.definition
      },
      validation: runnable
    }));
    renderScreen();
    await loadExample(user);

    await user.click(screen.getByRole("button", { name: "Save" }));
    const identifier = screen.getByLabelText("New identifier");
    expect(identifier).toHaveValue("pair-rotation");
    await user.clear(identifier);
    await user.type(identifier, "Not Valid");
    expect(screen.getByRole("button", { name: "Save new definition" })).toBeDisabled();
    await user.clear(identifier);
    await user.type(identifier, "my-pair");
    await user.click(screen.getByRole("button", { name: "Save new definition" }));

    expect(await screen.findByText('Saved as "my-pair".')).toBeInTheDocument();
    // An example written before versions existed is saved as builder-v1, not reinterpreted.
    expect(vi.mocked(saveStrategyBuilderDefinition).mock.calls[0][0])
      .toEqual({ definition: loadedExample, definitionId: "my-pair" });
    expect(screen.getByText("No unsaved changes")).toBeInTheDocument();

    await user.type(screen.getByLabelText("Version", { selector: "#sb-version" }), "1");
    await user.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(saveStrategyBuilderDefinition).toHaveBeenCalledTimes(2));
    expect(vi.mocked(saveStrategyBuilderDefinition).mock.calls[1][0]).toMatchObject({
      definitionId: "my-pair", expectedRevision: "rev-a", definition: { version: "11" }
    });
  });

  it("deletes a saved definition after confirmation, sending its revision", async () => {
    const user = userEvent.setup();
    vi.mocked(deleteStrategyBuilderDefinition).mockResolvedValue(undefined);
    renderScreen();

    vi.mocked(requestConfirmation).mockResolvedValueOnce(false);
    await user.click(await screen.findByRole("button", { name: "Delete Pair rotation" }));
    expect(deleteStrategyBuilderDefinition).not.toHaveBeenCalled();

    vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([]);
    await user.click(screen.getByRole("button", { name: "Delete Pair rotation" }));
    await waitFor(() => expect(deleteStrategyBuilderDefinition).toHaveBeenCalledWith("pair-rotation", "rev-1"));
    expect(await screen.findByText("No definitions have been saved yet.")).toBeInTheDocument();
  });

  it("asks before replacing unsaved changes with an example", async () => {
    const user = userEvent.setup();
    renderScreen();
    await loadExample(user);
    expect(requestConfirmation).not.toHaveBeenCalled();

    await user.type(screen.getByLabelText("Description"), " Mine.");
    vi.mocked(requestConfirmation).mockResolvedValueOnce(false);
    await user.click(screen.getByRole("button", { name: "Load example: Pair rotation" }));
    expect(requestConfirmation).toHaveBeenCalledTimes(1);
    expect(screen.getByLabelText("Description")).toHaveValue(`${exampleDefinition.description} Mine.`);

    await user.click(screen.getByRole("button", { name: "New blank definition" }));
    expect(requestConfirmation).toHaveBeenCalledTimes(2);
    expect(screen.getByLabelText("Description")).toHaveValue("");
  });

  it("edits the definition as JSON, reporting parse errors and applying valid text", async () => {
    const user = userEvent.setup();
    renderScreen();
    await loadExample(user);

    await user.click(screen.getByRole("button", { name: "Edit as JSON" }));
    const text = screen.getByLabelText("Definition JSON") as HTMLTextAreaElement;
    expect(JSON.parse(text.value)).toEqual(loadedExample);
    const apply = screen.getByRole("button", { name: "Apply JSON" });
    expect(apply).toBeDisabled();

    // There are no fields to sit beside in this view, so every finding is listed in the summary.
    fireEvent.change(text, { target: { value: JSON.stringify({ ...exampleDefinition, series: [{ name: "spread", expression: "bogus(1)" }] }) } });
    await user.click(apply);
    expect(await validationRegion().findByText(/Unknown function 'bogus'\./)).toBeInTheDocument();
    expect(validationRegion().getByText("series[0].expression:")).toBeInTheDocument();

    fireEvent.change(text, { target: { value: "{ not json" } });
    expect(screen.getByText(/^This is not valid JSON: /)).toBeInTheDocument();
    expect(apply).toBeDisabled();

    fireEvent.change(text, { target: { value: JSON.stringify({ ...exampleDefinition, name: "From JSON", extra: true }) } });
    expect(screen.getByText(/will be dropped: extra\./)).toBeInTheDocument();
    await user.click(apply);
    await user.click(screen.getByRole("button", { name: "Back to the form" }));
    expect(nameField()).toHaveValue("From JSON");
    expect(screen.getByText("Unsaved changes")).toBeInTheDocument();
  });

  it("sets require fresh prices in the data policy and carries it through validation and the JSON view", async () => {
    const user = userEvent.setup();
    renderScreen();
    await loadExample(user);

    const fresh = screen.getByRole("checkbox", { name: /Require fresh prices/ });
    expect(fresh).not.toBeChecked();
    expect(screen.getByText(/only counts days every leg traded/)).toBeInTheDocument();
    await user.click(fresh);
    await waitFor(() => expect(vi.mocked(validateStrategyBuilderDefinition).mock.calls.at(-1)?.[0].data).toEqual({
      maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: true
    }));

    await user.click(screen.getByRole("button", { name: "Edit as JSON" }));
    const text = screen.getByLabelText("Definition JSON") as HTMLTextAreaElement;
    expect(JSON.parse(text.value).data.requireFreshPrices).toBe(true);
    fireEvent.change(text, { target: { value: JSON.stringify({ ...exampleDefinition, data: { maxStaleDays: 5 } }) } });
    await user.click(screen.getByRole("button", { name: "Apply JSON" }));
    await waitFor(() => expect(vi.mocked(validateStrategyBuilderDefinition).mock.calls.at(-1)?.[0].data).toEqual({
      maxStaleDays: 5, resetWindowsOnGap: true, requireFreshPrices: false
    }));
  });

  it("draws the signal chart, blocked signals and coverage a backtest with daily series returns", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderBacktest).mockResolvedValue({
      ...attributedResponse,
      signalBreakdown: [{ rule: "rotate", entered: 1, blocked: [{ reason: "window_warming_up", count: 3 }] }],
      daily: {
        dates: ["2024-01-02", "2024-01-03", "2024-01-04"],
        series: { spread: [0.4, 1.75, null] },
        closes: { A: [25, 25.1, 25.3], B: [31, null, 31.5] }
      }
    });
    renderScreen();
    await loadExample(user);
    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-02" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-01-04" } });
    const run = screen.getByRole("button", { name: "Run research backtest" });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    const results = within(await screen.findByTestId("strategy-builder-backtest-results"));
    expect(vi.mocked(runStrategyBuilderBacktest).mock.calls[0][0].includeDailySeries).toBe(true);
    const signal = within(results.getByTestId("strategy-builder-signal-chart"));
    // The series the rule's entry names is drawn by default, with the instrument closes beneath it.
    expect(signal.getByRole("checkbox", { name: "Draw spread" })).toBeChecked();
    expect(signal.getByRole("img", { name: "Signal chart with trade entries and exits" })).toBeInTheDocument();
    expect(signal.getByRole("img", { name: "A · AAA close" })).toBeInTheDocument();
    expect(signal.getByRole("img", { name: "B · BBB close" })).toBeInTheDocument();
    expect(results.getByRole("img", { name: "Drawdown from peak equity" })).toBeInTheDocument();
    expect(results.getByTestId("strategy-builder-top-blocker")).toHaveTextContent("The most frequent blocker was window_warming_up: 3 signals, 75.0% of all.");
    expect(results.getByRole("img", { name: "Days with a bar by instrument over the run" })).toBeInTheDocument();
    expect(results.getByTestId("strategy-builder-trade-distribution")).toBeInTheDocument();

    // A threshold line is added from a definition parameter.
    await user.selectOptions(signal.getByLabelText("Parameter"), "window");
    await user.click(signal.getByRole("button", { name: "Add threshold line" }));
    expect(signal.getByRole("checkbox", { name: "Also draw window at its negative value" })).not.toBeChecked();
    expect(results.getByTestId("strategy-builder-signal-panes").querySelector("[data-threshold='window = 20']")).not.toBeNull();
  });

  it("imports a definition from a JSON file and rejects a file that is not one", async () => {
    const user = userEvent.setup();
    renderScreen();
    await screen.findByRole("button", { name: "Load example: Pair rotation" });
    const input = screen.getByLabelText("Definition JSON file to import");

    await user.upload(input, new File(["[1, 2, 3]"], "list.json", { type: "application/json" }));
    expect(await screen.findByText(/"list.json" was not imported\. The definition must be a JSON object\./)).toBeInTheDocument();

    await user.upload(input, new File([JSON.stringify({ definition: { ...exampleDefinition, name: "Imported" } })], "saved.json", { type: "application/json" }));
    await waitFor(() => expect(nameField()).toHaveValue("Imported"));
    // Imported content is detached from anything saved, so Save cannot overwrite another definition.
    expect(screen.getByText("Unsaved changes")).toBeInTheDocument();
    expect(screen.getByText("Not saved yet")).toBeInTheDocument();
  });

  it("shows why the service declined a backtest, and reports a refused permission", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderBacktest).mockResolvedValueOnce({ validation: runnable, error: "No stored daily bars for AAA between the chosen dates." });
    renderScreen();
    await loadExample(user);
    await validationRegion().findByText("Runnable");

    const run = screen.getByRole("button", { name: /Run research backtest/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    expect(runStrategyBuilderBacktest).not.toHaveBeenCalled();
    expect(screen.getByText("Choose the first day.")).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-02" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-01-04" } });
    await user.click(run);
    const refusal = await screen.findByText("No stored daily bars for AAA between the chosen dates.");
    expect(refusal.closest("[role=alert]")).toHaveTextContent("The backtest did not complete");
    expect(screen.queryByTestId("strategy-builder-run-data-basis")).not.toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Backtest decisions" })).not.toBeInTheDocument();

    vi.mocked(runStrategyBuilderBacktest).mockRejectedValueOnce(new ApiError({ path: "/x", status: 403 }));
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    expect(await screen.findByText(/cannot save, delete or backtest them/)).toBeInTheDocument();
  });

  it("shows the Security Master card for an instrument and places its findings on the symbol, the constant and the list", async () => {
    const user = userEvent.setup();
    vi.mocked(validateStrategyBuilderDefinition).mockImplementation(async (definition) => validateWithSecurityMaster(definition));
    renderScreen();
    await loadExample(user);

    const card = within(await screen.findByTestId("instrument-card-0"));
    expect(card.getByText("Resolved")).toBeInTheDocument();
    expect(card.getByText("AAA Preferred Series A")).toBeInTheDocument();
    expect(card.getByText("Equity · Preferred share")).toBeInTheDocument();
    expect(card.getByText("AAA Corp")).toBeInTheDocument();
    expect(card.getByText("NYSE")).toBeInTheDocument();
    expect(card.getByText("BBB-")).toBeInTheDocument();
    expect(card.getByText("Fixed · Quarterly")).toBeInTheDocument();
    expect(card.getByText("US0000000001")).toBeInTheDocument();
    expect(card.getByText("0.055")).toBeInTheDocument();
    expect(card.getByText(/2 distributions on record\. Most recent ex-date/)).toHaveTextContent("2026-11-13, 0.25 per share");
    expect(card.getByText("Merger on 2026-07-01 cannot be applied.")).toBeInTheDocument();
    expect(within(screen.getByTestId("instrument-card-1")).getByText("Not found")).toBeInTheDocument();

    expect(screen.getByTestId("findings-instruments[1].symbol")).toHaveTextContent("Warning: BBB is not in the Security Master.");
    expect(screen.getByLabelText("Instrument 2 symbol").getAttribute("aria-describedby")).toContain(screen.getByTestId("findings-instruments[1].symbol").id);
    expect(screen.getByTestId("findings-instruments[0].constants.coupon")).toHaveTextContent("differs from the recorded 1.375");
    expect(screen.getByTestId("findings-instruments")).toHaveTextContent("Recorded terms are read as they stand today.");
    expect(screen.queryByText("The Security Master is not available")).not.toBeInTheDocument();

    // A typed constant with a recorded twin: both are shown, and the typed one can be dropped.
    expect(card.getByText("The constant typed above (1.5) overrides the recorded 1.375.")).toBeInTheDocument();
    await user.click(card.getByRole("button", { name: "Use recorded value for coupon" }));
    expect(screen.queryByLabelText("Instrument 1 constant coupon value")).not.toBeInTheDocument();
    await waitFor(() => expect(vi.mocked(validateStrategyBuilderDefinition).mock.calls.at(-1)?.[0].instruments[0].constants).toEqual({}));
    await waitFor(() => expect(screen.queryByRole("button", { name: "Use recorded value for coupon" })).not.toBeInTheDocument());

    // The card follows the symbol: once it is retyped the old card is withdrawn until the next check.
    await user.type(screen.getByLabelText("Instrument 1 symbol"), "X");
    expect(screen.queryByTestId("instrument-card-0")).not.toBeInTheDocument();
  });

  it("inserts a recorded value and a recorded date into the last-focused expression", async () => {
    const user = userEvent.setup();
    vi.mocked(validateStrategyBuilderDefinition).mockImplementation(async (definition) => validateWithSecurityMaster(definition));
    renderScreen();
    await loadExample(user);
    const card = within(await screen.findByTestId("instrument-card-0"));

    const expression = screen.getByLabelText("Series 1 expression") as HTMLTextAreaElement;
    await user.clear(expression);
    await user.click(card.getByRole("button", { name: "Insert A.dividend_rate" }));
    expect(expression).toHaveValue("A.dividend_rate");
    await waitFor(() => expect(expression).toHaveFocus());

    await user.type(expression, " / ");
    await user.click(within(screen.getByTestId("instrument-card-0")).getByRole("button", { name: "Insert A.days_to_call" }));
    expect(expression).toHaveValue("A.dividend_rate / A.days_to_call");
  });

  it("says once that the Security Master is unavailable and shows no per-instrument cards", async () => {
    const user = userEvent.setup();
    vi.mocked(validateStrategyBuilderDefinition).mockImplementation(async (definition) => ({
      ...validate(definition), securityMasterAvailable: false,
      instruments: definition.instruments.map((instrument) => ({ ...missingCard, alias: instrument.alias, symbol: instrument.symbol, status: "Unavailable" as const }))
    }));
    renderScreen();
    await loadExample(user);

    expect(await screen.findAllByText("The Security Master is not available")).toHaveLength(1);
    expect(screen.queryByTestId("instrument-card-0")).not.toBeInTheDocument();
    expect(screen.queryByText("Security Master unavailable")).not.toBeInTheDocument();
    // It is a notice, not a blocker.
    expect(await validationRegion().findByText("Runnable")).toBeInTheDocument();
  });

  it("fills the symbol and a missing alias from a Security Master search, and still allows any typed symbol", async () => {
    const user = userEvent.setup();
    vi.mocked(searchSecurities).mockResolvedValue([securityEntry("sec-1", "PFF", "iShares Preferred ETF"), securityEntry("sec-2", "PFFD", "Global X Preferred ETF")]);
    renderScreen();
    await loadExample(user);

    await user.click(screen.getByRole("button", { name: "Add instrument" }));
    const symbol = screen.getByLabelText("Instrument 3 symbol");
    await user.type(symbol, "pf");
    const matches = within(await screen.findByRole("group", { name: "Instrument 3 Security Master matches" }));
    await user.click(await matches.findByRole("button", { name: "Use PFF: iShares Preferred ETF" }));
    expect(searchSecurities).toHaveBeenCalledWith("pf", 8, true, expect.objectContaining({ signal: expect.any(AbortSignal) }));
    expect(symbol).toHaveValue("PFF");
    expect(screen.getByLabelText("Instrument 3 alias")).toHaveValue("C");
    expect(screen.queryByRole("group", { name: "Instrument 3 Security Master matches" })).not.toBeInTheDocument();

    // An existing alias is kept, and a symbol the Security Master does not know stays as typed.
    vi.mocked(searchSecurities).mockResolvedValue([]);
    const first = screen.getByLabelText("Instrument 1 symbol");
    await user.clear(first);
    await user.type(first, "UNLISTED");
    expect(await screen.findByText("No match in the Security Master. You can still use this symbol.")).toBeInTheDocument();
    expect(first).toHaveValue("UNLISTED");
    expect(screen.getByLabelText("Instrument 1 alias")).toHaveValue("A");
  });

  it("keeps the symbol input working and says search is unavailable when the search is refused", async () => {
    const user = userEvent.setup();
    vi.mocked(searchSecurities).mockRejectedValue(new ApiError({ path: "/api/workstation/security-master/search", status: 403 }));
    renderScreen();
    await loadExample(user);

    const symbol = screen.getByLabelText("Instrument 1 symbol");
    await user.clear(symbol);
    await user.type(symbol, "PFF");
    expect(await screen.findByText(/Security Master search is not available with your permissions/)).toBeInTheDocument();
    expect(symbol).toHaveValue("PFF");
    const calls = vi.mocked(searchSecurities).mock.calls.length;

    // Refused once is refused for every row: no further requests, and typing still edits the symbol.
    await user.type(screen.getByLabelText("Instrument 2 symbol"), "ZZ");
    expect(screen.getByLabelText("Instrument 2 symbol")).toHaveValue("BBBZZ");
    await waitFor(() => expect(vi.mocked(validateStrategyBuilderDefinition).mock.calls.at(-1)?.[0].instruments[1].symbol).toBe("BBBZZ"));
    expect(searchSecurities).toHaveBeenCalledTimes(calls);
    expect(screen.getAllByText(/Security Master search is not available with your permissions/)).toHaveLength(1);
    expect(screen.queryByRole("group", { name: /Security Master matches/ })).not.toBeInTheDocument();
  });

  it("sends the corporate-action source and requirement, and withholds cash events with adjusted prices", async () => {
    const user = userEvent.setup();
    vi.mocked(validateStrategyBuilderDefinition).mockImplementation(async (definition) => validateWithSecurityMaster(definition));
    vi.mocked(runStrategyBuilderBacktest).mockImplementation(async () => ({
      ...backtestResponse,
      validation: validateWithSecurityMaster(exampleDefinition),
      warnings: ["Applied 2 dividends for AAA from the Security Master."]
    }));
    renderScreen();
    await loadExample(user);
    await validationRegion().findByText("Runnable");
    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-02" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-01-04" } });

    const sources = within(screen.getByRole("radiogroup", { name: "Corporate actions" }));
    expect(sources.getByRole("radio", { name: /^Security Master/ })).toBeChecked();
    expect(screen.getByRole("heading", { name: "Additional cash events (optional)" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Add cash event" }));
    await user.type(screen.getByLabelText("Cash event 1 symbol"), "AAA");
    fireEvent.change(screen.getByLabelText("Cash event 1 date"), { target: { value: "2024-01-03" } });
    await user.type(screen.getByLabelText("Cash event 1 cash per share"), "0.4");
    await user.click(screen.getByRole("checkbox", { name: /Require every instrument to be in the Security Master/ }));

    const run = screen.getByRole("button", { name: /Run research backtest/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    await waitFor(() => expect(runStrategyBuilderBacktest).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderBacktest).mock.calls[0][0]).toMatchObject({
      corporateActions: "SecurityMaster", requireSecurityMaster: true, cashEvents: [{ symbol: "AAA", date: "2024-01-03", cashPerShare: 0.4 }]
    });

    const results = within(await screen.findByTestId("strategy-builder-backtest-results"));
    const statuses = within(results.getByRole("region", { name: "Instruments in this run" }));
    expect(statuses.getByText("A · AAA")).toBeInTheDocument();
    expect(statuses.getByText("Resolved")).toBeInTheDocument();
    expect(statuses.getByText("Not found")).toBeInTheDocument();
    expect(results.getByText("Applied 2 dividends for AAA from the Security Master.")).toBeInTheDocument();

    // Adjusted prices: the rows are kept but disabled, explained, and left out of the request.
    await user.click(sources.getByRole("radio", { name: /^Adjusted prices/ }));
    expect(screen.getByLabelText("Cash event 1 symbol")).toBeDisabled();
    expect(screen.queryByRole("button", { name: "Add cash event" })).not.toBeInTheDocument();
    expect(screen.getByTestId("cash-events-description")).toHaveTextContent("Not used with adjusted prices");
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    await waitFor(() => expect(runStrategyBuilderBacktest).toHaveBeenCalledTimes(2));
    const adjusted = vi.mocked(runStrategyBuilderBacktest).mock.calls[1][0];
    expect(adjusted.corporateActions).toBe("AdjustedPrices");
    expect("cashEvents" in adjusted).toBe(false);
  });

  it("offers recorded reference fields in the vocabulary with their caveat", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderCatalog).mockResolvedValue({ ...catalog, referenceFields: [{ name: "dividend_rate", description: "Stated dividend rate, as recorded." }] });
    renderScreen();
    await loadExample(user);
    const group = within(await screen.findByRole("region", { name: "Reference data" }));
    expect(group.getByText(/Each exists only for an instrument that has it on record/)).toBeInTheDocument();

    const expression = screen.getByLabelText("Series 1 expression") as HTMLTextAreaElement;
    await user.clear(expression);
    await user.type(expression, "B");
    await user.click(group.getByRole("button", { name: "Insert dividend_rate" }));
    expect(expression).toHaveValue("B.dividend_rate");
  });

  it("has no detectable accessibility violations with an example loaded", async () => {
    const user = userEvent.setup();
    vi.mocked(validateStrategyBuilderDefinition).mockImplementation(async (definition) => validateWithSecurityMaster(definition));
    const view = renderScreen();
    await loadExample(user);
    await screen.findByTestId("instrument-card-0");
    await validationRegion().findByText("Runnable");
    const results = await axe(view.container);
    expect(results.violations.map((violation) => `${violation.id}: ${violation.nodes.map((node) => node.target.join(" ")).join(", ")}`)).toEqual([]);
  });
});
