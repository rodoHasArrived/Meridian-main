import { describe, expect, it } from "vitest";
import { ApiError } from "@/lib/api-errors";
import type { StrategyBuilderCatalog, StrategyBuilderValidation, StrategyDefinition } from "@/types";
import {
  addMapEntry,
  appendDefinitionItem,
  buildBacktestRequest,
  buildBacktestTiles,
  buildDecisionRows,
  buildEquityChart,
  buildSaveRequest,
  buildVocabularyGroups,
  countDiagnosticsBySection,
  createBacktestForm,
  createBlankDefinition,
  createRebalance,
  createRule,
  createSeries,
  decisionSeriesNames,
  declaredAliases,
  definitionFingerprint,
  deriveDefinitionId,
  describeBuilderError,
  fieldDomId,
  getDefinitionValue,
  groupDiagnostics,
  insertAtCursor,
  isDefinitionDirty,
  isValidDefinitionId,
  moveDefinitionItem,
  normalizeDefinition,
  parseDefinitionJson,
  parseDefinitionPath,
  removeDefinitionItem,
  removeMapEntry,
  renameMapEntry,
  resolveDiagnosticTarget,
  serializeDefinition,
  setDefinitionValue,
  setMapEntryValue,
  summarizeValidation,
  vocabularyInsertText
} from "./strategy-builder-screen.view-model";

function pairDefinition(): StrategyDefinition {
  return {
    ...createBlankDefinition(),
    name: "Pair rotation",
    instruments: [
      { alias: "A", symbol: "AAA", constants: { coupon: 1.5 } },
      { alias: "B", symbol: "BBB", constants: {} }
    ],
    parameters: { window: 20, entry_z: 2 },
    series: [
      { name: "spread", expression: "A.close - B.close" },
      { name: "z", expression: "zscore(spread, window)" }
    ],
    baseAllocations: [{ instrument: "A", weight: 0.5 }],
    rules: [{
      ...createRule(),
      name: "rotate",
      entry: "z > entry_z",
      notional: "capacity",
      filters: [{ reason: "warming_up", require: "observations >= window" }],
      legs: [{ instrument: "A", side: "Sell", weight: 1 }, { instrument: "B", side: "Buy", weight: 1 }],
      exits: [{ reason: "reverted", when: "abs(z) < 0.5" }, { reason: "max_hold", when: "holding_days >= 20" }]
    }],
    rebalances: [{ ...createRebalance(), name: "monthly", targets: [{ instrument: "A", weight: "0.5" }, { instrument: "B", weight: "0.5" }] }],
    halts: [{ reason: "drawdown", when: "drawdown > 0.2", resumeAfterDays: 5, closeOpenTrades: true }]
  };
}

describe("defaults", () => {
  it("creates a blank definition holding exactly the server's defaults", () => {
    expect(createBlankDefinition()).toEqual({
      name: "", description: "", version: "1", instruments: [], parameters: {}, series: [], baseAllocations: [],
      rules: [], rebalances: [], halts: [], data: { maxStaleDays: 3, resetWindowsOnGap: true }, maxOpenTrades: 1, allowShort: false
    });
  });

  it("gives new rules and rebalances the server defaults", () => {
    expect(createRule()).toMatchObject({
      entryOrderWorkingDays: 3, cooldownDays: 0,
      entryOrder: { type: "Market", limitOffsetBps: 0 }, exitOrder: { type: "Market", limitOffsetBps: 0 }
    });
    expect(createRebalance()).toMatchObject({ when: "true", tolerance: 0.01, order: { type: "Market", limitOffsetBps: 0 } });
  });

  it("does not share state between created values", () => {
    const first = createBlankDefinition();
    first.data.maxStaleDays = 9;
    expect(createBlankDefinition().data.maxStaleDays).toBe(3);
  });

  it("offers each declared alias once and skips blank ones", () => {
    const definition = { ...pairDefinition(), instruments: [
      { alias: "A", symbol: "AAA", constants: {} }, { alias: " ", symbol: "", constants: {} }, { alias: "A", symbol: "DUP", constants: {} }
    ] };
    expect(declaredAliases(definition)).toEqual(["A"]);
  });
});

describe("path edits", () => {
  it("parses validator paths", () => {
    expect(parseDefinitionPath("rules[0].exits[1].when")).toEqual(["rules", 0, "exits", 1, "when"]);
    expect(parseDefinitionPath("parameters.window")).toEqual(["parameters", "window"]);
    expect(parseDefinitionPath("")).toEqual([]);
  });

  it("sets a nested value without mutating the original or touching siblings", () => {
    const before = pairDefinition();
    const after = setDefinitionValue(before, "rules[0].exits[1].when", "holding_days >= 30");
    expect(getDefinitionValue(after, "rules[0].exits[1].when")).toBe("holding_days >= 30");
    expect(before.rules[0].exits[1].when).toBe("holding_days >= 20");
    expect(after.rules[0].exits[0]).toBe(before.rules[0].exits[0]);
    expect(after.series).toBe(before.series);
    expect(after.rules).not.toBe(before.rules);
  });

  it("ignores a path whose row does not exist", () => {
    const before = pairDefinition();
    expect(setDefinitionValue(before, "rules[4].name", "x")).toEqual(before);
  });

  it("appends, removes and reorders list items", () => {
    const base = pairDefinition();
    const appended = appendDefinitionItem(base, "series", createSeries());
    expect(appended.series).toHaveLength(3);
    expect(base.series).toHaveLength(2);

    const moved = moveDefinitionItem(base, "series", 1, -1);
    expect(moved.series.map((series) => series.name)).toEqual(["z", "spread"]);
    expect(moveDefinitionItem(base, "series", 0, -1)).toBe(base);
    expect(moveDefinitionItem(base, "series", 1, 1)).toBe(base);

    const removed = removeDefinitionItem(base, "rules[0].exits", 0);
    expect(removed.rules[0].exits).toEqual([{ reason: "max_hold", when: "holding_days >= 20" }]);
    expect(removeDefinitionItem(base, "rules[0].exits", 7)).toBe(base);
  });

  it("edits name/value maps, keeping entry order on rename", () => {
    const base = pairDefinition();
    const added = addMapEntry(addMapEntry(base, "parameters", "param"), "parameters", "param");
    expect(Object.keys(added.parameters)).toEqual(["window", "entry_z", "param1", "param2"]);

    const renamed = renameMapEntry(base, "parameters", "window", "lookback");
    expect(renamed).toMatchObject({ ok: true });
    expect(renamed.ok === true && Object.entries(renamed.definition.parameters)).toEqual([["lookback", 20], ["entry_z", 2]]);

    expect(renameMapEntry(base, "parameters", "window", "entry_z")).toEqual({ ok: false, reason: "duplicate" });
    expect(renameMapEntry(base, "parameters", "window", "  ")).toEqual({ ok: false, reason: "blank" });
    expect(renameMapEntry(base, "parameters", "absent", "x")).toEqual({ ok: false, reason: "missing" });

    expect(setMapEntryValue(base, "instruments[0].constants", "coupon", 2).instruments[0].constants).toEqual({ coupon: 2 });
    expect(removeMapEntry(base, "parameters", "window").parameters).toEqual({ entry_z: 2 });
    expect(base.parameters).toEqual({ window: 20, entry_z: 2 });
  });
});

describe("diagnostic placement", () => {
  const definition = pairDefinition();

  it.each([
    ["name", "name"],
    ["series[1].expression", "series[1].expression"],
    ["rules[0].exits[1].when", "rules[0].exits[1].when"],
    ["rules[0].legs[0].instrument", "rules[0].legs[0].instrument"],
    ["rules[0].entryOrder.limitOffsetBps", "rules[0].entryOrder.limitOffsetBps"],
    ["parameters.window", "parameters.window"],
    ["instruments[1].symbol", "instruments[1].symbol"],
    ["instruments[0].constants.coupon", "instruments[0].constants.coupon"],
    ["halts[0].when", "halts[0].when"],
    ["rebalances[0].targets[1].weight", "rebalances[0].targets[1].weight"],
    ["data.maxStaleDays", "data.maxStaleDays"]
  ])("shows %s on its own field", (path, target) => {
    expect(resolveDiagnosticTarget(definition, path)).toBe(target);
  });

  it.each([
    ["rules[0]", "rules[0]"],
    ["rules[0].legs", "rules[0].legs"],
    ["rules[3].name", "rules"],
    ["rules[0].exits[9].when", "rules[0].exits"],
    ["parameters.absent", "parameters"],
    ["instruments[0].constants.absent", "instruments[0].constants"],
    ["series[0].unknownProperty", "series[0]"],
    ["rules[0].entryOrder", "rules[0].entryOrder"]
  ])("falls back from %s to the nearest row or list", (path, target) => {
    expect(resolveDiagnosticTarget(definition, path)).toBe(target);
  });

  it.each(["", "   ", "somethingElse", "[0]"])("leaves %j for the summary", (path) => {
    expect(resolveDiagnosticTarget(definition, path)).toBeNull();
  });

  it("groups findings by location and counts them by section", () => {
    const grouped = groupDiagnostics(definition, [
      { severity: "Error", path: "series[1].expression", message: "Unknown function" },
      { severity: "Warning", path: "series[1].expression", message: "Window is long" },
      { severity: "Error", path: "rules[0].exits[1].when", message: "Unknown variable" },
      { severity: "Warning", path: "name", message: "Name is long" },
      { severity: "Error", path: "", message: "At least one rule or base allocation is required" },
      { severity: "Warning", path: "mystery.path", message: "Unplaced" }
    ]);
    expect(Object.keys(grouped.byPath)).toEqual(["series[1].expression", "rules[0].exits[1].when", "name"]);
    expect(grouped.byPath["series[1].expression"]).toHaveLength(2);
    expect(grouped.unmapped.map((finding) => finding.message)).toEqual(["At least one rule or base allocation is required", "Unplaced"]);

    const counts = countDiagnosticsBySection(grouped);
    expect(counts.series).toEqual({ errors: 1, warnings: 1 });
    expect(counts.rules).toEqual({ errors: 1, warnings: 0 });
    expect(counts.basics).toEqual({ errors: 0, warnings: 1 });
    expect(counts.halts).toEqual({ errors: 0, warnings: 0 });
  });

  it("derives stable DOM ids from paths", () => {
    expect(fieldDomId("rules[0].exits[1].when")).toBe("sb-rules-0-exits-1-when");
    expect(fieldDomId("name")).toBe("sb-name");
    expect(fieldDomId("")).toBe("sb-definition");
  });
});

describe("validation summary", () => {
  const runnable: StrategyBuilderValidation = { isRunnable: true, diagnostics: [{ severity: "Warning", path: "name", message: "w" }] };
  const broken: StrategyBuilderValidation = {
    isRunnable: false,
    diagnostics: [{ severity: "Error", path: "name", message: "e" }, { severity: "Error", path: "", message: "e2" }]
  };

  it("reports a runnable definition with its counts", () => {
    expect(summarizeValidation(runnable, true)).toMatchObject({
      runnable: true, checking: false, errors: 0, warnings: 1, status: "review", label: "Runnable", detail: "0 errors, 1 warning."
    });
    expect(summarizeValidation({ isRunnable: true, diagnostics: [] }, true).status).toBe("ready");
  });

  it("reports errors and is not runnable", () => {
    expect(summarizeValidation(broken, true)).toMatchObject({ runnable: false, errors: 2, warnings: 0, status: "blocked", label: "Not runnable" });
  });

  it("never treats a result for an older definition as runnable", () => {
    expect(summarizeValidation(runnable, false)).toMatchObject({ runnable: false, checking: true, label: "Runnable" });
  });

  it("covers the first check and a failed check", () => {
    expect(summarizeValidation(null, false)).toMatchObject({ runnable: false, checking: true, label: "Checking" });
    expect(summarizeValidation(runnable, false, "Service unavailable")).toMatchObject({
      runnable: false, status: "blocked", label: "Not checked", detail: "Service unavailable"
    });
  });
});

describe("normalizing and JSON", () => {
  it("round-trips a definition through its JSON text", () => {
    const definition = pairDefinition();
    const parsed = parseDefinitionJson(serializeDefinition(definition));
    expect(parsed).toEqual({ ok: true, definition, ignored: [] });
  });

  it("fills omitted properties with the server defaults", () => {
    const parsed = normalizeDefinition({ name: "Minimal", rules: [{ name: "r", legs: [{ instrument: "A" }] }], rebalances: [{}] });
    expect(parsed.ok).toBe(true);
    if (parsed.ok !== true) return;
    expect(parsed.definition.version).toBe("1");
    expect(parsed.definition.data).toEqual({ maxStaleDays: 3, resetWindowsOnGap: true });
    expect(parsed.definition.maxOpenTrades).toBe(1);
    expect(parsed.definition.rules[0]).toMatchObject({
      entryOrderWorkingDays: 3, cooldownDays: 0, filters: [], exits: [],
      entryOrder: { type: "Market", limitOffsetBps: 0 }, legs: [{ instrument: "A", side: "Buy", weight: 1 }]
    });
    expect(parsed.definition.rebalances[0]).toMatchObject({ when: "true", tolerance: 0.01, targets: [] });
  });

  it("drops properties the server would reject and says which", () => {
    const parsed = normalizeDefinition({ name: "X", revision: "abc", series: [{ name: "s", expression: "1", note: "n" }], data: { extra: 1 } });
    expect(parsed).toMatchObject({ ok: true, ignored: ["revision", "series[0].note", "data.extra"] });
    expect(parsed.ok === true && Object.keys(parsed.definition.series[0])).toEqual(["name", "expression"]);
    expect(parsed.ok === true && "revision" in parsed.definition).toBe(false);
  });

  it("unwraps a saved definition or example", () => {
    const parsed = normalizeDefinition({ definitionId: "x", revision: "r", definition: { name: "Wrapped" } });
    expect(parsed).toMatchObject({ ok: true, definition: { name: "Wrapped" } });
  });

  it("reports wrong-typed values with their path", () => {
    const parsed = normalizeDefinition({
      name: 5, maxOpenTrades: "2", series: {}, parameters: { window: "20" },
      rules: [{ legs: [{ side: "Hold" }], entryOrder: { type: "Stop" } }]
    });
    expect(parsed).toEqual({
      ok: false,
      errors: [
        "name must be text.",
        "series must be a list.",
        "parameters.window must be a number.",
        "rules[0].legs[0].side must be one of Buy, Sell.",
        "rules[0].entryOrder.type must be one of Market, Limit.",
        "maxOpenTrades must be a number."
      ]
    });
  });

  it("explains text that is not JSON or not an object", () => {
    expect(parseDefinitionJson("")).toEqual({ ok: false, errors: ["Enter a definition as JSON."] });
    const broken = parseDefinitionJson("{ name: ");
    expect(broken.ok).toBe(false);
    expect(broken.ok === false && broken.errors[0]).toMatch(/^This is not valid JSON: /);
    expect(parseDefinitionJson("[1, 2]")).toEqual({ ok: false, errors: ["The definition must be a JSON object."] });
  });
});

describe("dirty tracking", () => {
  it("is clean against its own fingerprint and dirty after any edit", () => {
    const definition = pairDefinition();
    const baseline = definitionFingerprint(definition);
    expect(isDefinitionDirty(definition, baseline)).toBe(false);
    expect(isDefinitionDirty(setDefinitionValue(definition, "name", "Renamed"), baseline)).toBe(true);
    expect(isDefinitionDirty(setDefinitionValue(setDefinitionValue(definition, "name", "x"), "name", "Pair rotation"), baseline)).toBe(false);
  });

  it("treats content that was never stored as dirty", () => {
    expect(isDefinitionDirty(createBlankDefinition(), null)).toBe(true);
  });
});

describe("vocabulary", () => {
  const catalog: StrategyBuilderCatalog = {
    functions: [
      { name: "abs", category: "Math", signature: "abs(x)", description: "Absolute value.", parameters: [], seriesOnly: false },
      { name: "zscore", category: "Rolling", signature: "zscore(x, n)", description: "Rolling z-score.", parameters: [], seriesOnly: true },
      { name: "max", category: "Math", signature: "max(a, b)", description: "Larger of two values.", parameters: [], seriesOnly: false }
    ],
    fields: [{ name: "close", description: "Closing price." }],
    variables: [{ name: "holding_days", description: "Days the trade has been open." }],
    operators: [{ name: "&&", description: "Both are true." }]
  };

  it("groups functions by category, then fields, variables and operators", () => {
    const groups = buildVocabularyGroups(catalog, "");
    expect(groups.map((group) => group.title)).toEqual(["Math functions", "Rolling functions", "Fields", "Variables", "Operators"]);
    expect(groups[0].entries.map((entry) => entry.name)).toEqual(["abs", "max"]);
    expect(groups[1].entries[0]).toMatchObject({ name: "zscore", signature: "zscore(x, n)", seriesOnly: true, kind: "function" });
    expect(groups[2].entries[0]).toMatchObject({ signature: "Alias.close", kind: "field" });
  });

  it("searches names, signatures, descriptions and categories, dropping empty groups", () => {
    expect(buildVocabularyGroups(catalog, "ROLLING").map((group) => group.title)).toEqual(["Rolling functions"]);
    expect(buildVocabularyGroups(catalog, "closing").flatMap((group) => group.entries.map((entry) => entry.name))).toEqual(["close"]);
    expect(buildVocabularyGroups(catalog, "nothing-matches")).toEqual([]);
    expect(buildVocabularyGroups(null, "")).toEqual([]);
  });

  it("inserts at the cursor, replacing a selection", () => {
    expect(insertAtCursor("a + b", 4, 4, "abs(")).toEqual({ text: "a + abs(b", caret: 8 });
    expect(insertAtCursor("a + b", 0, 1, "zz")).toEqual({ text: "zz + b", caret: 2 });
    expect(insertAtCursor("ab", 99, 99, "c")).toEqual({ text: "abc", caret: 3 });
  });

  it("chooses insertion text by entry kind and what precedes the cursor", () => {
    expect(vocabularyInsertText({ kind: "function", name: "zscore" }, "", ["A"])).toBe("zscore(");
    expect(vocabularyInsertText({ kind: "field", name: "close" }, "B", ["A", "B"])).toBe(".close");
    expect(vocabularyInsertText({ kind: "field", name: "close" }, "B.", ["A", "B"])).toBe("close");
    expect(vocabularyInsertText({ kind: "field", name: "close" }, "1 + ", ["A", "B"])).toBe("A.close");
    expect(vocabularyInsertText({ kind: "field", name: "close" }, "", [])).toBe(".close");
    expect(vocabularyInsertText({ kind: "operator", name: "&&" }, "a", [])).toBe(" && ");
    expect(vocabularyInsertText({ kind: "operator", name: "&&" }, "a ", [])).toBe("&& ");
    expect(vocabularyInsertText({ kind: "variable", name: "holding_days" }, "x", [])).toBe("holding_days");
  });
});

describe("save requests", () => {
  const definition = pairDefinition();

  it("overwrites the open definition from the revision it was opened at", () => {
    expect(buildSaveRequest(definition, { identity: { definitionId: "pair", revision: "rev-1" } }))
      .toEqual({ definition, definitionId: "pair", expectedRevision: "rev-1" });
  });

  it("never sends an expected revision when creating", () => {
    expect(buildSaveRequest(definition, { identity: { definitionId: "pair", revision: "rev-1" }, newId: "pair-copy" }))
      .toEqual({ definition, definitionId: "pair-copy" });
    expect(buildSaveRequest(definition, {})).toEqual({ definition });
  });

  it("derives and checks identifiers", () => {
    expect(deriveDefinitionId("  Preferred Pair Rotation PFF/PGX  ")).toBe("preferred-pair-rotation-pff-pgx");
    expect(deriveDefinitionId("!!!")).toBe("");
    expect(deriveDefinitionId("a".repeat(80))).toHaveLength(64);
    expect(isValidDefinitionId("pair-rotation-2")).toBe(true);
    expect(isValidDefinitionId("Pair")).toBe(false);
    expect(isValidDefinitionId("")).toBe(false);
    expect(isValidDefinitionId("a".repeat(65))).toBe(false);
  });
});

describe("backtest requests", () => {
  const definition = pairDefinition();
  const dated = { ...createBacktestForm(), from: "2024-01-02", to: "2024-06-28" };

  it("starts from the service defaults", () => {
    expect(createBacktestForm()).toMatchObject({
      initialCash: "100000", maxParticipationRate: "0.10", slippageBasisPoints: "5", commissionPerShare: "0.005", commissionMinimum: "1", cashEvents: []
    });
  });

  it("builds a request and omits cash events when there are none", () => {
    expect(buildBacktestRequest(definition, dated)).toEqual({
      ok: true,
      request: {
        definition, from: "2024-01-02", to: "2024-06-28", initialCash: 100000, maxParticipationRate: 0.1,
        slippageBasisPoints: 5, commissionPerShare: 0.005, commissionMinimum: 1
      }
    });
  });

  it("includes complete cash events and skips blank rows", () => {
    const result = buildBacktestRequest(definition, {
      ...dated,
      cashEvents: [{ symbol: " AAA ", date: "2024-03-15", cashPerShare: "0.42" }, { symbol: "", date: "", cashPerShare: "" }]
    });
    expect(result.ok === true && result.request.cashEvents).toEqual([{ symbol: "AAA", date: "2024-03-15", cashPerShare: 0.42 }]);
  });

  it("reports each problem against its field instead of building a request", () => {
    const result = buildBacktestRequest(definition, {
      ...createBacktestForm(), from: "2024-06-28", to: "2024-01-02", initialCash: "0", maxParticipationRate: "10",
      slippageBasisPoints: "-1", commissionPerShare: "", commissionMinimum: "abc",
      cashEvents: [{ symbol: "AAA", date: "2024-02-30", cashPerShare: "x" }]
    });
    expect(result).toEqual({
      ok: false,
      errors: {
        to: "The last day must be on or after the first day.",
        initialCash: "Initial cash must be greater than zero.",
        maxParticipationRate: "Enter a fraction between 0 and 1 (0.10 is 10% of the day's volume).",
        slippageBasisPoints: "Slippage cannot be negative.",
        commissionPerShare: "Enter the commission per share as a number.",
        commissionMinimum: "Enter the minimum commission as a number.",
        "cashEvents[0].date": "Choose the payment date.",
        "cashEvents[0].cashPerShare": "Enter the cash per share as a number."
      }
    });
  });

  it("requires both dates", () => {
    const result = buildBacktestRequest(definition, createBacktestForm());
    expect(result.ok === false && result.errors).toMatchObject({ from: "Choose the first day.", to: "Choose the last day." });
  });
});

describe("backtest results", () => {
  it("formats engine fractions as percentages and leaves missing ratios unavailable", () => {
    const tiles = buildBacktestTiles({
      initialCapital: 100000, finalEquity: 112345.678, netPnl: 12345.678, totalReturn: 0.12345678, annualizedReturn: -0.0312,
      sharpeRatio: null, maxDrawdownPercent: 0.0875, totalTrades: 14, winRate: 0.5714, totalCommissions: 86.5,
      cashEventIncome: 0, fillCount: 1234, tradingDays: 124
    });
    const value = (id: string) => tiles.find((tile) => tile.id === id)?.value;
    expect(value("final-equity")).toBe("112,345.68");
    expect(value("net-pnl")).toBe("+12,345.68");
    expect(value("total-return")).toBe("+12.35%");
    expect(value("annualized-return")).toBe("-3.12%");
    expect(value("max-drawdown")).toBe("8.75%");
    expect(value("win-rate")).toBe("57.14%");
    expect(value("sharpe")).toBe("Not available");
    expect(value("fills")).toBe("1,234");
    expect(value("cash-event-income")).toBe("0.00");
    expect(tiles.find((tile) => tile.id === "net-pnl")?.tone).toBe("success");
    expect(tiles.find((tile) => tile.id === "annualized-return")?.tone).toBe("danger");
  });

  it("flattens the journal into one row per decision with that day's series", () => {
    const rows = buildDecisionRows([
      { date: "2024-01-05", series: { z: 2.1, spread: null }, events: [
        { rule: "rotate", action: "Blocked", reason: "warming_up", notional: null },
        { rule: null, action: "EstablishBase", reason: null, notional: 50000 }
      ] },
      { date: "2024-01-08", series: { z: 2.4, extra: 1 }, events: [{ rule: "rotate", action: "Enter", reason: null, notional: 25000 }] }
    ]);
    expect(rows.map((row) => [row.date, row.rule, row.action, row.reason, row.notional])).toEqual([
      ["2024-01-05", "rotate", "Entry blocked", "warming_up", null],
      ["2024-01-05", null, "Establish base", null, 50000],
      ["2024-01-08", "rotate", "Enter", null, 25000]
    ]);
    expect(rows[0].series).toEqual({ z: 2.1, spread: null });
    expect(new Set(rows.map((row) => row.id)).size).toBe(3);
    expect(decisionSeriesNames(["spread", "z"], rows)).toEqual(["spread", "z", "extra"]);
    expect(buildDecisionRows(null)).toEqual([]);
  });

  it("describes the equity curve and samples long runs for the accessible table", () => {
    expect(buildEquityChart([{ date: "2024-01-02", equity: 100000 }])).toBeNull();
    const chart = buildEquityChart([
      { date: "2024-01-02", equity: 100000 }, { date: "2024-01-03", equity: 99000 }, { date: "2024-01-04", equity: 101500 }
    ]);
    expect(chart?.points).toEqual([100000, 99000, 101500]);
    expect(chart?.labels).toEqual(["2024-01-02", "2024-01-03", "2024-01-04"]);
    expect(chart?.description).toBe(
      "Equity from 100,000.00 on 2024-01-02 to 101,500.00 on 2024-01-04; low 99,000.00 on 2024-01-03, high 101,500.00 on 2024-01-04."
    );
    expect(chart?.accessibleData.rows).toHaveLength(3);

    const long = buildEquityChart(Array.from({ length: 500 }, (_, index) => ({ date: `day-${index}`, equity: 1000 + index })));
    expect(long?.points).toHaveLength(500);
    expect(long?.accessibleData.rows.length).toBeLessThanOrEqual(61);
    expect(long?.accessibleData.rows.at(-1)?.[0]).toBe("day-499");
  });
});

describe("error copy", () => {
  it("explains a refused read and a refused manage action differently", () => {
    const forbidden = new ApiError({ path: "/x", status: 403 });
    expect(describeBuilderError(forbidden, "read", "fallback")).toBe("Your role does not include permission to view strategies.");
    expect(describeBuilderError(forbidden, "manage", "fallback")).toMatch(/cannot save, delete or backtest/);
  });

  it("uses the service's reason, then the fallback", () => {
    expect(describeBuilderError(new ApiError({ path: "/x", status: 501, detail: "The strategy builder is not configured on this host." }), "read", "fallback"))
      .toBe("The strategy builder is not configured on this host.");
    expect(describeBuilderError("nope", "read", "fallback")).toBe("fallback");
  });
});
