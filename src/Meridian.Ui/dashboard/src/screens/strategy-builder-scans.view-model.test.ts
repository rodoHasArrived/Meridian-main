import { describe, expect, it } from "vitest";
import type { StrategyBuilderSavedScanRun, StrategyBuilderSignalScanResponse, StrategyBuilderUniverseScanResponse, StrategyDefinition } from "@/types";
import {
  buildPairStatisticsRows,
  buildSavedScanRows,
  buildSignalScanRequest,
  buildSignalScanRows,
  buildUniverseScanRows,
  countGeneratedCandidates,
  countSignalStates,
  createPairStatisticsForm,
  createPairsDraft,
  createUniverseDraft,
  daysBefore,
  describeSavedScanRun,
  describeUniverse,
  formatCandidateSymbols,
  MAX_SCAN_CANDIDATES,
  pairAsInstrumentSymbols,
  pairUseBlocker,
  parseSymbolList,
  planPairStatistics,
  planSignalScan,
  planUniverse,
  signalSeriesNames,
  type UniverseDraft
} from "./strategy-builder-scans.view-model";

const validation = { isRunnable: true, diagnostics: [] };
const symbols = (count: number) => Array.from({ length: count }, (_, index) => `S${index + 1}`).join(", ");

describe("symbol lists and candidate counts", () => {
  it("reads symbols separated by commas, spaces or new lines, upper-cased and distinct", () => {
    expect(parseSymbolList(" pcg-pa, PCG-PB\nspy;  pcg-pa \t qqq")).toEqual(["PCG-PA", "PCG-PB", "SPY", "QQQ"]);
    expect(parseSymbolList("  ,\n")).toEqual([]);
  });

  it("counts n candidates for one instrument, n(n-1)/2 for two and none beyond", () => {
    expect(countGeneratedCandidates(5, 1)).toBe(5);
    expect(countGeneratedCandidates(5, 2)).toBe(10);
    expect(countGeneratedCandidates(1, 2)).toBe(0);
    expect(countGeneratedCandidates(5, 3)).toBeNull();
    expect(countGeneratedCandidates(5, 0)).toBeNull();
    expect(formatCandidateSymbols({ A: "PCG-PA", B: "PCG-PB" })).toBe("A PCG-PA · B PCG-PB");
  });
});

describe("planning a universe", () => {
  it("sends a symbol list and says how many candidates it makes", () => {
    const one = planUniverse(["A"], { ...createUniverseDraft(), symbolsText: "aaa, bbb, ccc" });
    expect(one).toMatchObject({ universe: { symbols: ["AAA", "BBB", "CCC"] }, count: 3, blocker: null });
    expect(one.text).toBe("3 symbols make 3 candidates: one per symbol.");
    const two = planUniverse(["A", "B"], { ...createUniverseDraft(), symbolsText: "aaa bbb ccc ddd" });
    expect(two).toMatchObject({ universe: { symbols: ["AAA", "BBB", "CCC", "DDD"] }, count: 6, blocker: null });
    expect(two.text).toBe("4 symbols make 6 candidates: every unordered pair, n(n − 1) / 2.");
  });

  it("refuses an empty list, a single symbol for a pair, and more than two instruments", () => {
    expect(planUniverse(["A"], createUniverseDraft())).toMatchObject({ universe: null, blocker: "List the symbols to scan." });
    expect(planUniverse(["A", "B"], { ...createUniverseDraft(), symbolsText: "AAA" }))
      .toMatchObject({ universe: null, blocker: "A two-instrument definition needs at least two symbols to pair up." });
    const three = planUniverse(["A", "B", "C"], { ...createUniverseDraft(), symbolsText: "AAA BBB CCC" });
    expect(three.universe).toBeNull();
    expect(three.blocker).toContain("this one has 3. List explicit candidates instead.");
    expect(planUniverse([], createUniverseDraft()).blocker).toBe("The definition declares no instruments to scan over.");
  });

  it("holds a list to the limit of 300 before anything is sent", () => {
    expect(planUniverse(["A"], { ...createUniverseDraft(), symbolsText: symbols(MAX_SCAN_CANDIDATES) })).toMatchObject({ count: 300, blocker: null });
    expect(planUniverse(["A"], { ...createUniverseDraft(), symbolsText: symbols(301) }))
      .toMatchObject({ universe: null, count: 301, blocker: "301 candidates exceed the limit of 300. Use fewer symbols or list explicit candidates." });
    // 25 symbols pair up into exactly 300; 26 into 325.
    expect(planUniverse(["A", "B"], { ...createUniverseDraft(), symbolsText: symbols(25) })).toMatchObject({ count: 300, blocker: null });
    expect(planUniverse(["A", "B"], { ...createUniverseDraft(), symbolsText: symbols(26) }).blocker).toContain("325 candidates exceed the limit of 300.");
  });

  it("builds explicit candidates keyed by alias, skips blank rows and marks incomplete ones", () => {
    const draft: UniverseDraft = {
      mode: "candidates", symbolsText: "ignored",
      candidates: [
        { label: " Utilities ", symbols: { A: "pcg-pa", B: " pcg-pb " } },
        { label: "", symbols: {} },
        { label: "", symbols: { A: "spy", B: "qqq", STALE: "x" } }
      ]
    };
    expect(planUniverse(["A", "B"], draft)).toMatchObject({
      universe: { candidates: [{ symbols: { A: "PCG-PA", B: "PCG-PB" }, label: "Utilities" }, { symbols: { A: "SPY", B: "QQQ" } }] },
      count: 2, blocker: null, text: "2 explicit candidates."
    });
    const incomplete = planUniverse(["A", "B"], { ...draft, candidates: [{ label: "", symbols: { A: "spy" } }] });
    expect(incomplete).toMatchObject({ universe: null, blocker: "Finish or remove the incomplete candidates.", rowErrors: { 0: "Enter a symbol for B." } });
    expect(planUniverse(["A"], { ...draft, candidates: [] }).blocker).toBe("Add at least one candidate.");
    const many = Array.from({ length: 301 }, (_, index) => ({ label: "", symbols: { A: `S${index}` } }));
    expect(planUniverse(["A"], { ...draft, candidates: many }).blocker).toBe("301 candidates exceed the limit of 300. Remove some.");
  });
});

describe("planning a signal scan", () => {
  it("accepts a real day and a whole lookback between 1 and 3660, and gives the days it reads", () => {
    expect(planSignalScan({ asOf: "2018-12-31", lookbackDays: "250" }))
      .toEqual({ settings: { asOf: "2018-12-31", lookbackDays: 250 }, errors: {}, window: { from: "2018-04-25", to: "2018-12-31" } });
    expect(daysBefore("2024-03-01", 1)).toBe("2024-02-29");
    expect(planSignalScan({ asOf: "2018-02-30", lookbackDays: "250" }).errors.asOf).toBe("Choose the day to evaluate.");
    for (const lookbackDays of ["0", "3661", "2.5", "", "many"]) {
      expect(planSignalScan({ asOf: "2018-12-31", lookbackDays })).toMatchObject({ settings: null, window: null });
    }
    expect(planSignalScan({ asOf: "2018-12-31", lookbackDays: "3660" }).settings).toEqual({ asOf: "2018-12-31", lookbackDays: 3660 });
  });

  it("builds the request from the definition, the universe and the settings", () => {
    const definition = { name: "Pair" } as StrategyDefinition;
    expect(buildSignalScanRequest(definition, { symbols: ["AAA", "BBB"] }, { asOf: "2018-12-31", lookbackDays: 250 }))
      .toEqual({ definition, universe: { symbols: ["AAA", "BBB"] }, asOf: "2018-12-31", lookbackDays: 250 });
  });
});

describe("planning pair statistics", () => {
  const backtest = { from: "2012-01-03", to: "2018-12-31" };

  it("defaults the window to the backtest's, and pairs up a symbol list", () => {
    const plan = planPairStatistics(createPairStatisticsForm(), { ...createPairsDraft(), symbolsText: "pcg-pa pcg-pb spy" }, backtest);
    expect(plan.request).toEqual({
      from: "2012-01-03", to: "2018-12-31", symbols: ["PCG-PA", "PCG-PB", "SPY"], window: 250,
      spreadExpression: "log(A.close / B.close)", requireFreshPrices: true
    });
    expect(plan).toMatchObject({ count: 3, blocker: null, text: "3 symbols make 3 pairs: every unordered pair, n(n − 1) / 2." });
  });

  it("uses its own days once entered, and sends explicit pairs once each", () => {
    const form = { ...createPairStatisticsForm(), from: "2015-01-01", to: "2016-01-01", window: "60", spreadExpression: " A.close - B.close ", requireFreshPrices: false };
    const draft = { mode: "pairs" as const, symbolsText: "", pairs: [{ a: "aaa", b: "bbb" }, { a: "", b: "" }, { a: "AAA", b: "BBB" }, { a: "ccc", b: "ddd" }] };
    expect(planPairStatistics(form, draft, backtest).request).toEqual({
      from: "2015-01-01", to: "2016-01-01", pairs: [{ a: "AAA", b: "BBB" }, { a: "CCC", b: "DDD" }], window: 60,
      spreadExpression: "A.close - B.close", requireFreshPrices: false
    });
  });

  it("checks the window, the dates, the expression, the rows and the limit before sending", () => {
    const draft = { ...createPairsDraft(), symbolsText: "AAA BBB" };
    expect(planPairStatistics(createPairStatisticsForm(), draft, { from: "", to: "" })).toMatchObject({ request: null, errors: { from: "Choose the first day.", to: "Choose the last day." } });
    for (const window of ["2", "5001", "10.5", ""]) {
      expect(planPairStatistics({ ...createPairStatisticsForm(), window }, draft, backtest).errors.window).toContain("between 3 and 5,000");
    }
    expect(planPairStatistics({ ...createPairStatisticsForm(), spreadExpression: " " }, draft, backtest).request).toBeNull();
    expect(planPairStatistics(createPairStatisticsForm(), { ...draft, symbolsText: "AAA" }, backtest).blocker).toBe("List two or more symbols to pair up.");
    expect(planPairStatistics(createPairStatisticsForm(), { ...draft, symbolsText: symbols(26) }, backtest).blocker).toBe("325 pairs exceed the limit of 300. Use fewer symbols.");
    const rows = planPairStatistics(createPairStatisticsForm(), { mode: "pairs", symbolsText: "", pairs: [{ a: "AAA", b: "" }, { a: "BBB", b: "bbb" }] }, backtest);
    expect(rows).toMatchObject({ request: null, rowErrors: { 0: "Enter both symbols.", 1: "A pair needs two different symbols." } });
  });
});

describe("universe scan rows", () => {
  const response: Pick<StrategyBuilderUniverseScanResponse, "rows"> = {
    rows: [
      { label: "AAA / BBB", symbols: { A: "AAA", B: "BBB" }, run: { parameters: {}, objective: 120, ruleContribution: 120, summary: { netPnl: 300 } as never }, coverage: 0.98, dataWarnings: 0 },
      { label: "AAA / CCC", symbols: { A: "AAA", B: "CCC" }, run: { parameters: {}, objective: 450, ruleContribution: 450, summary: { netPnl: 900 } as never }, coverage: 0.763, dataWarnings: 4 },
      { label: "BBB / CCC", symbols: { A: "BBB", B: "CCC" }, run: { parameters: {}, error: "No stored daily bars for CCC." }, dataWarnings: 0 }
    ]
  };

  it("keeps the service's ranking and marks the candidate with the highest objective, wherever it sits", () => {
    const rows = buildUniverseScanRows(response);
    expect(rows.map((row) => [row.rank, row.label, row.best])).toEqual([[1, "AAA / BBB", false], [2, "AAA / CCC", true], [3, "BBB / CCC", false]]);
    expect(rows[1]).toMatchObject({ symbolsText: "A AAA · B CCC", coverage: 0.763, dataWarnings: 4, netPnl: 900, objective: 450 });
    expect(rows[2]).toMatchObject({ error: "No stored daily bars for CCC.", objective: null, coverage: null });
  });

  it("marks no best row when nothing could be ranked", () => {
    expect(buildUniverseScanRows({ rows: [response.rows![2]!] }).some((row) => row.best)).toBe(false);
    expect(buildUniverseScanRows({ rows: null })).toEqual([]);
  });
});

describe("signal scan rows", () => {
  const response: StrategyBuilderSignalScanResponse = {
    validation,
    asOf: "2018-12-31",
    rows: [
      { label: "Quiet one", symbols: { A: "Q1" }, lastBarDate: "2018-12-31", series: { z: 0.1, spread: 2 }, rules: [{ rule: "enter", state: "Quiet" }] },
      { label: "Broken", symbols: { A: "BAD" }, error: "No stored daily bars for BAD." },
      {
        label: "Blocked one", symbols: { A: "B1" }, lastBarDate: "2018-12-28", series: { z: 2.4, spread: 9 },
        rules: [{ rule: "enter", state: "Blocked", reason: "max_open_trades", lastSignalDate: "2018-12-28" }, { rule: "other", state: "Quiet" }]
      },
      { label: "Holding", symbols: { A: "H1" }, lastBarDate: "2018-12-31", series: { z: 1 }, rules: [{ rule: "enter", state: "Quiet" }, { rule: "other", state: "InTrade", lastSignalDate: "2018-12-20" }] },
      { label: "Entered one", symbols: { A: "E1" }, lastBarDate: "2018-12-31", series: { z: 3 }, rules: [{ rule: "enter", state: "Entered", lastSignalDate: "2018-12-31" }] },
      { label: "Another entered", symbols: { A: "E0" }, lastBarDate: "2018-12-31", series: { z: 3 }, rules: [{ rule: "enter", state: "Entered" }] }
    ]
  };

  it("groups candidates by their most advanced rule: entered, blocked, in a trade, quiet, then failed", () => {
    const rows = buildSignalScanRows(response);
    expect(rows.map((row) => [row.label, row.stateLabel])).toEqual([
      ["Another entered", "Entered"], ["Entered one", "Entered"], ["Blocked one", "Blocked"], ["Holding", "In trade"], ["Quiet one", "Quiet"], ["Broken", "Failed"]
    ]);
    expect(countSignalStates(rows).map((entry) => `${entry.label} ${entry.count}`)).toEqual(["Entered 2", "Blocked 1", "In trade 1", "Quiet 1", "Failed 1"]);
  });

  it("flags a last bar earlier than the scan date, and keeps the blocked reason and last signal date", () => {
    const rows = buildSignalScanRows(response);
    const blocked = rows.find((row) => row.label === "Blocked one")!;
    expect(blocked.behind).toBe(true);
    expect(blocked.rules[0]).toMatchObject({ rule: "enter", label: "Blocked", variant: "warning", reason: "max_open_trades", lastSignalDate: "2018-12-28" });
    expect(rows.find((row) => row.label === "Holding")!.behind).toBe(false);
    expect(rows.find((row) => row.label === "Broken")).toMatchObject({ state: "Failed", error: "No stored daily bars for BAD.", rules: [], behind: false });
  });

  it("lists series in the definition's order first, whatever case the service keyed them in", () => {
    const rows = buildSignalScanRows(response);
    expect(signalSeriesNames(rows)).toEqual(["z", "spread"]);
    expect(signalSeriesNames(rows, ["Spread", "z", "unused"])).toEqual(["spread", "z"]);
    expect(signalSeriesNames([])).toEqual([]);
  });
});

describe("saved scans", () => {
  const scan = { definition: { name: "Pair rotation" } as StrategyDefinition, universe: { symbols: ["AAA", "BBB"] }, lookbackDays: 250 };
  const saved = { scanId: "ab12", name: "Pairs", savedAt: "2026-12-01T21:01:00Z", savedBy: "operator", scan };
  const entered = { label: "AAA / BBB", rule: "into_b", state: "Entered" as const };
  const blocked = { label: "AAA / CCC", rule: "into_a", state: "Blocked" as const, reason: "cooldown" };

  it("lists each scan with what it scans and its last run", () => {
    const rows = buildSavedScanRows([saved, { ...saved, scanId: "cd34", lastRun: { ranAt: "2026-12-01T21:05:00Z", asOf: "2018-12-28", signals: [entered, blocked] } }]);
    expect(rows[0]).toMatchObject({ id: "ab12", name: "Pairs", definitionName: "Pair rotation", universeText: "2 symbols", lookbackDays: 250, lastRunAsOf: null, lastRunSignals: null });
    expect(rows[1]).toMatchObject({ lastRunAsOf: "2018-12-28", lastRunSignals: 2 });
    expect(describeUniverse({ candidates: [{ symbols: { A: "X" } }] })).toBe("1 explicit candidate");
    expect(describeUniverse({ allStoredSymbols: true })).toBe("Every symbol with stored bars");
    expect(buildSavedScanRows(null)).toEqual([]);
  });

  const run = (patch: Partial<StrategyBuilderSavedScanRun>): StrategyBuilderSavedScanRun => ({
    saved, result: { validation, asOf: "2018-12-31", rows: [] }, newSignals: [], endedSignals: [], hadPreviousRun: true, ...patch
  });

  it("says a first run has nothing to compare with", () => {
    const model = describeSavedScanRun(run({ hadPreviousRun: false, newSignals: [entered] }));
    expect(model).toMatchObject({ name: "Pairs", asOf: "2018-12-31", hadPreviousRun: false, headline: "1 signal on this first run." });
    expect(model.newSignals[0]).toMatchObject({ label: "AAA / BBB", rule: "into_b", stateLabel: "Entered", variant: "success" });
  });

  it("counts new and ended signals against the previous run, naming its day when known", () => {
    const model = describeSavedScanRun(run({ newSignals: [blocked], endedSignals: [entered] }), "2018-12-28");
    expect(model.headline).toBe("1 new signal and 1 ended signal since the previous run (as of 2018-12-28).");
    expect(model.newSignals[0]).toMatchObject({ stateLabel: "Blocked", reason: "cooldown" });
    expect(model.endedSignals[0]).toMatchObject({ label: "AAA / BBB", rule: "into_b" });
    expect(describeSavedScanRun(run({})).headline).toBe("Nothing changed since the previous run.");
  });
});

describe("pair statistics rows and using a result", () => {
  it("keeps the service's order and leaves a failed pair's figures empty", () => {
    const rows = buildPairStatisticsRows({
      rows: [
        { a: "PCG-PA", b: "PCG-PB", lastDate: "2018-12-31", observations: 250, bothTradedShare: 0.92, spread: 0.1121, spreadZ: 1.17, halfLifeDays: 1.1, returnCorrelation: 0.65 },
        { a: "AAA", b: "BBB", observations: 0, error: "No stored daily bars for BBB." }
      ]
    });
    expect(rows[0]).toMatchObject({ a: "PCG-PA", b: "PCG-PB", observations: 250, halfLifeDays: 1.1, error: null });
    expect(rows[1]).toMatchObject({ observations: null, halfLifeDays: null, error: "No stored daily bars for BBB." });
  });

  it("writes a pair into a two-instrument definition by its aliases, and nowhere else", () => {
    const two = { instruments: [{ alias: "X", symbol: "OLD1", constants: {} }, { alias: "Y", symbol: "OLD2", constants: {} }] };
    expect(pairUseBlocker(two)).toBeNull();
    expect(pairAsInstrumentSymbols(two, { a: "PCG-PA", b: "PCG-PB" })).toEqual({ X: "PCG-PA", Y: "PCG-PB" });
    const one = { instruments: [two.instruments[0]!] };
    expect(pairUseBlocker(one)).toBe("The definition has 1 instrument; a pair fills exactly two.");
    expect(pairAsInstrumentSymbols(one, { a: "PCG-PA", b: "PCG-PB" })).toBeNull();
  });
});
