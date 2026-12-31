import { describe, expect, it } from "vitest";
import { ApiError } from "@/lib/api-errors";
import type { SecurityMasterEntry, StrategyBuilderCatalog, StrategyBuilderValidation, StrategyDefinition, StrategyInstrumentCard } from "@/types";
import {
  addMapEntry,
  appendDefinitionItem,
  buildAttributionTiles,
  buildBacktestRequest,
  buildBacktestTiles,
  buildBaselineComparison,
  buildDataQualityRows,
  buildDecisionRows,
  buildEquityChart,
  buildExitReasonRows,
  buildTradeRows,
  buildTradeStatisticTiles,
  splitBacktestWarnings,
  buildInstrumentCards,
  buildInstrumentStatusLines,
  buildSecuritySearchOptions,
  cashEventsAllowed,
  cashEventsDescription,
  CORPORATE_ACTION_OPTIONS,
  describeSecuritySearchFailure,
  instrumentStatusPresentation,
  isSecurityMasterUnavailable,
  REFERENCE_DATA_NOTE,
  suggestAlias,
  summarizeDistributions,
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
  expressionSemanticsOf,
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
  upgradeExpressionSemantics,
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
  it("creates a blank definition holding the server's defaults, except that it is deliberately aligned-v2", () => {
    expect(createBlankDefinition()).toEqual({
      name: "", description: "", version: "1", instruments: [], parameters: {}, series: [], baseAllocations: [],
      rules: [], rebalances: [], halts: [], data: { maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: false }, maxOpenTrades: 1, allowShort: false,
      expressionSemantics: "aligned-v2"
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
    expect(parsed.definition.data).toEqual({ maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: false });
    expect(parsed.definition.maxOpenTrades).toBe(1);
    expect(parsed.definition.rules[0]).toMatchObject({
      entryOrderWorkingDays: 3, cooldownDays: 0, filters: [], exits: [],
      entryOrder: { type: "Market", limitOffsetBps: 0 }, legs: [{ instrument: "A", side: "Buy", weight: 1 }]
    });
    expect(parsed.definition.rebalances[0]).toMatchObject({ when: "true", tolerance: 0.01, targets: [] });
  });

  it("drops properties the server would reject and says which", () => {
    const parsed = normalizeDefinition({ name: "X", revision: "abc", series: [{ name: "s", expression: "1", note: "n" }], data: { extra: 1 } });
    expect(parsed).toMatchObject({ ok: true, ignored: ["revision", "data.extra", "series[0].note"] });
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
        "parameters.window must be a number.",
        "series must be a list.",
        "rules[0].legs[0].side must be one of Buy, Sell.",
        "rules[0].entryOrder.type must be one of Market, Limit.",
        "maxOpenTrades must be a number."
      ]
    });
  });

  it("reads an unversioned definition as builder-v1 and keeps an explicit version", () => {
    const legacy = normalizeDefinition({ name: "Saved before versions" });
    expect(legacy).toMatchObject({ ok: true, ignored: [] });
    if (!legacy.ok) throw new Error(JSON.stringify(legacy));
    expect(legacy.definition).not.toHaveProperty("expressionSemantics");
    expect(expressionSemanticsOf(legacy.definition)).toBe("builder-v1");
    expect(normalizeDefinition({ name: "Explicit", expressionSemantics: "builder-v1" }))
      .toMatchObject({ ok: true, definition: { expressionSemantics: "builder-v1" } });
    expect(normalizeDefinition({ name: "New", expressionSemantics: "aligned-v2" }))
      .toMatchObject({ ok: true, definition: { expressionSemantics: "aligned-v2" } });
    expect(normalizeDefinition({ name: "Bad", expressionSemantics: "aligned-v3" }))
      .toEqual({ ok: false, errors: ["expressionSemantics must be one of builder-v1, aligned-v2."] });
    // The server reads the version trimmed and case-insensitively; so does the dashboard.
    expect(normalizeDefinition({ name: "Spelt", expressionSemantics: " Aligned-V2 " }))
      .toMatchObject({ ok: true, definition: { expressionSemantics: "aligned-v2" } });
    expect(normalizeDefinition({ name: "Blank", expressionSemantics: "  " }))
      .toMatchObject({ ok: true, definition: { expressionSemantics: "builder-v1" } });
    expect(normalizeDefinition({ name: "Number", expressionSemantics: 2 }))
      .toEqual({ ok: false, errors: ["expressionSemantics must be one of builder-v1, aligned-v2."] });
  });

  it("upgrades builder-v1 to aligned-v2 without touching the expressions", () => {
    const legacy = { ...pairDefinition(), expressionSemantics: undefined };
    expect(expressionSemanticsOf(legacy)).toBe("builder-v1");
    const upgraded = upgradeExpressionSemantics(legacy);
    expect(expressionSemanticsOf(upgraded)).toBe("aligned-v2");
    expect({ ...upgraded, expressionSemantics: undefined }).toEqual(legacy);
    expect(isDefinitionDirty(upgraded, definitionFingerprint(legacy))).toBe(true);
    expect(upgradeExpressionSemantics(upgraded)).toBe(upgraded);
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

  it("adds a reference-data group with its caveat, inserted through the alias like a field", () => {
    const groups = buildVocabularyGroups({ ...catalog, referenceFields: [{ name: "dividend_rate", description: "Stated dividend rate." }] }, "");
    expect(groups.map((group) => group.title)).toEqual(["Math functions", "Rolling functions", "Fields", "Reference data", "Variables", "Operators"]);
    const reference = groups[3];
    expect(reference.note).toBe(REFERENCE_DATA_NOTE);
    expect(reference.entries[0]).toMatchObject({ kind: "reference", name: "dividend_rate", signature: "Alias.dividend_rate" });
    expect(vocabularyInsertText(reference.entries[0], "B", ["A", "B"])).toBe(".dividend_rate");
    expect(vocabularyInsertText(reference.entries[0], "", ["A", "B"])).toBe("A.dividend_rate");
    expect(buildVocabularyGroups(catalog, "").some((group) => group.title === "Reference data")).toBe(false);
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
      initialCash: "100000", maxParticipationRate: "0.10", slippageBasisPoints: "5", commissionPerShare: "0.005", commissionMinimum: "1", cashEvents: [],
      corporateActions: "SecurityMaster", requireSecurityMaster: false, useStoredDividends: true
    });
  });

  it("builds a request and omits cash events when there are none", () => {
    expect(buildBacktestRequest(definition, dated)).toEqual({
      ok: true,
      request: {
        definition, from: "2024-01-02", to: "2024-06-28", initialCash: 100000, maxParticipationRate: 0.1,
        slippageBasisPoints: 5, commissionPerShare: 0.005, commissionMinimum: 1, corporateActions: "SecurityMaster",
        useStoredDividends: true
      }
    });
  });

  it("sends the imported-dividends choice either way, so turning it off is explicit", () => {
    const result = buildBacktestRequest(definition, { ...dated, useStoredDividends: false });
    expect(result.ok === true && result.request.useStoredDividends).toBe(false);
  });

  it("sends the chosen corporate-action source and the Security Master requirement only when asked for", () => {
    const result = buildBacktestRequest(definition, { ...dated, corporateActions: "CashEventsOnly", requireSecurityMaster: true });
    expect(result.ok === true && result.request).toMatchObject({ corporateActions: "CashEventsOnly", requireSecurityMaster: true });
    const plain = buildBacktestRequest(definition, dated);
    expect(plain.ok === true && "requireSecurityMaster" in plain.request).toBe(false);
  });

  it("neither checks nor sends cash events with adjusted prices, which the service would refuse", () => {
    const result = buildBacktestRequest(definition, {
      ...dated, corporateActions: "AdjustedPrices",
      cashEvents: [{ symbol: "AAA", date: "2024-03-15", cashPerShare: "0.42" }, { symbol: "AAA", date: "", cashPerShare: "x" }]
    });
    expect(result.ok).toBe(true);
    expect(result.ok === true && result.request.corporateActions).toBe("AdjustedPrices");
    expect(result.ok === true && "cashEvents" in result.request).toBe(false);
    expect(cashEventsAllowed("AdjustedPrices")).toBe(false);
    expect(cashEventsAllowed("SecurityMaster")).toBe(true);
    expect(cashEventsDescription("SecurityMaster")).toMatch(/on top of the dividends and splits the Security Master supplies/);
    expect(CORPORATE_ACTION_OPTIONS.map((option) => option.value)).toEqual(["SecurityMaster", "CashEventsOnly", "AdjustedPrices"]);
  });

  it("never carries response-only Security Master data in a request", () => {
    const wrapped = normalizeDefinition({
      definition,
      validation: { isRunnable: true, diagnostics: [], securityMasterAvailable: true, instruments: [{ alias: "A", symbol: "AAA", status: "Resolved" }] }
    });
    expect(wrapped.ok === true && wrapped.definition).toEqual(definition);
    const polluted = normalizeDefinition({ ...definition, securityMasterAvailable: true, instruments: [{ ...definition.instruments[0], status: "Resolved", referenceConstants: { coupon: 1 } }] });
    expect(polluted).toMatchObject({ ok: true, ignored: ["securityMasterAvailable", "instruments[0].status", "instruments[0].referenceConstants"] });
    const built = buildBacktestRequest(polluted.ok === true ? polluted.definition : definition, dated);
    const sent = JSON.stringify(built.ok === true ? built.request : null);
    expect(sent).not.toMatch(/securityMasterAvailable|referenceConstants|"status"/);
    expect(JSON.stringify(buildSaveRequest(polluted.ok === true ? polluted.definition : definition, {}))).not.toMatch(/securityMasterAvailable|referenceConstants/);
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

  it("shows an aligned-v2 gate that had no value as a warning, not as a quiet day", () => {
    const rows = buildDecisionRows([
      { date: "2024-01-05", series: {}, events: [{ rule: null, action: "Unavailable", reason: "halt:drawdown", notional: null }] }
    ]);
    expect(rows.map((row) => [row.action, row.variant, row.reason])).toEqual([["Gate unavailable", "warning", "halt:drawdown"]]);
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

  it("adds the baseline to the equity chart only when every drawn day has one", () => {
    const without = buildEquityChart([{ date: "2024-01-02", equity: 100000 }, { date: "2024-01-03", equity: 99000, baselineEquity: null }]);
    expect(without?.baselinePoints).toBeNull();
    expect(without?.accessibleData.columns).toEqual(["Date", "Equity"]);

    const partial = buildEquityChart([{ date: "2024-01-02", equity: 100000, baselineEquity: 100000 }, { date: "2024-01-03", equity: 99000 }]);
    expect(partial?.baselinePoints).toBeNull();

    const chart = buildEquityChart([
      { date: "2024-01-02", equity: 100000, baselineEquity: 100000 },
      { date: "2024-01-03", equity: 99000, baselineEquity: 100250 },
      { date: "2024-01-04", equity: 101500, baselineEquity: 100500 }
    ]);
    expect(chart?.points).toEqual([100000, 99000, 101500]);
    expect(chart?.baselinePoints).toEqual([100000, 100250, 100500]);
    expect(chart?.description).toContain("Baseline from 100,000.00 to 100,500.00.");
    expect(chart?.accessibleData.columns).toEqual(["Date", "Equity", "Baseline"]);
    expect(chart?.accessibleData.rows[1]).toEqual(["2024-01-03", "99,000.00", "100,250.00"]);
  });

  it("sets the strategy's figures beside the baseline's with the difference", () => {
    const summary = {
      initialCapital: 100000, finalEquity: 112000, netPnl: 12000, totalReturn: 0.12, annualizedReturn: 0.25,
      sharpeRatio: 1.4, maxDrawdownPercent: 0.08, totalTrades: 3, winRate: 0.5, totalCommissions: 40,
      cashEventIncome: 300, fillCount: 12, tradingDays: 120
    };
    const baseline = { ...summary, finalEquity: 105000, netPnl: 5000, totalReturn: 0.05, annualizedReturn: 0.1, sharpeRatio: null, maxDrawdownPercent: 0.11, totalCommissions: 10, cashEventIncome: 450, fillCount: 2 };
    expect(buildBaselineComparison(summary, null)).toEqual([]);
    expect(buildBaselineComparison(summary, undefined)).toEqual([]);
    const rows = buildBaselineComparison(summary, baseline);
    const row = (id: string) => rows.find((entry) => entry.id === id);
    expect(row("net-pnl")).toMatchObject({ strategy: "+12,000.00", baseline: "+5,000.00", difference: "+7,000.00" });
    expect(row("total-return")).toMatchObject({ strategy: "+12.00%", baseline: "+5.00%", difference: "+7.00 pts" });
    expect(row("max-drawdown")).toMatchObject({ strategy: "8.00%", baseline: "11.00%", difference: "-3.00 pts" });
    expect(row("sharpe")).toMatchObject({ strategy: "1.40", baseline: "Not available", difference: "Not available" });
    expect(row("cash-event-income")).toMatchObject({ strategy: "300.00", baseline: "450.00", difference: "-150.00" });
    expect(row("fills")).toMatchObject({ strategy: "12", baseline: "2", difference: null });
  });

  it("builds attribution tiles with the baseline's income and commissions as context", () => {
    expect(buildAttributionTiles(null)).toEqual([]);
    const tiles = buildAttributionTiles({
      netPnl: 12000, baselineNetPnl: 5000, ruleContribution: 7000, closedTradePnl: -6400.5,
      cashEventIncome: 300, baselineCashEventIncome: 450, commissions: 40, baselineCommissions: 10
    });
    const tile = (id: string) => tiles.find((entry) => entry.id === id);
    expect(tiles.map((entry) => entry.id)).toEqual(["net-pnl", "baseline-net-pnl", "rule-contribution", "closed-trade-pnl", "cash-event-income", "commissions"]);
    expect(tile("rule-contribution")).toMatchObject({ value: "+7,000.00", tone: "success" });
    expect(tile("closed-trade-pnl")).toMatchObject({ value: "-6,400.50", tone: "danger" });
    expect(tile("cash-event-income")).toMatchObject({ value: "300.00", context: "Baseline 450.00" });
    expect(tile("commissions")).toMatchObject({ value: "40.00", context: "Baseline 10.00" });
  });

  it("formats trade statistics and the exit-reason breakdown, leaving missing figures unavailable", () => {
    expect(buildTradeStatisticTiles(null)).toEqual([]);
    expect(buildExitReasonRows(undefined)).toEqual([]);
    const statistics = {
      closedTrades: 4, unfinishedTrades: 1, wins: 3, winRate: 0.75, totalRelativePnl: 820.5, averageReturn: 0.0123, medianReturn: 0.01,
      bestReturn: 0.045, worstReturn: -0.021, averageHoldingDays: 7.25, totalCommissions: 16,
      byExitReason: [
        { reason: "reverted", trades: 3, wins: 3, relativePnl: 1000, averageReturn: 0.02 },
        { reason: "", trades: 1, wins: 0, relativePnl: -179.5, averageReturn: null }
      ]
    };
    const tiles = buildTradeStatisticTiles(statistics);
    const value = (id: string) => tiles.find((tile) => tile.id === id)?.value;
    expect(value("closed-trades")).toBe("4");
    expect(value("unfinished-trades")).toBe("1");
    expect(value("win-rate")).toBe("75.00%");
    expect(value("average-return")).toBe("+1.23%");
    expect(value("median-return")).toBe("+1.00%");
    expect(value("best-return")).toBe("+4.50%");
    expect(value("worst-return")).toBe("-2.10%");
    expect(value("average-holding-days")).toBe("7.3");
    expect(tiles.find((tile) => tile.id === "worst-return")?.tone).toBe("danger");

    const empty = buildTradeStatisticTiles({ ...statistics, winRate: null, averageReturn: null, medianReturn: null, bestReturn: null, worstReturn: null, averageHoldingDays: null });
    expect(empty.find((tile) => tile.id === "win-rate")?.value).toBe("Not available");
    expect(empty.find((tile) => tile.id === "average-holding-days")?.value).toBe("Not available");
    expect(empty.find((tile) => tile.id === "best-return")?.tone).toBe("neutral");

    const reasons = buildExitReasonRows(statistics);
    expect(reasons[0]).toMatchObject({ reason: "reverted", trades: 3, wins: 3, winRate: 1, relativePnl: 1000, averageReturn: 0.02 });
    expect(reasons[1]).toMatchObject({ reason: "No reason recorded", winRate: 0, averageReturn: null });
  });

  it("builds trade rows with legs, and derives a missing return from P&L over notional", () => {
    expect(buildTradeRows(null)).toEqual([]);
    const leg = { instrument: "A", symbol: "AAA", side: "Sell" as const, entryQuantity: 1200, entryNotional: 30000, exitQuantity: 1200, exitNotional: 29500, commission: 12 };
    const rows = buildTradeRows([
      {
        rule: "rotate", status: "Closed", entryDate: "2024-01-03", exitDate: "2024-01-12", exitReason: "reverted", closedDate: "2024-01-15",
        holdingDays: 7, notional: 30000, relativePnl: 450, commissions: 24, return: 0.015,
        legs: [leg, { ...leg, instrument: "BBB", symbol: "BBB", side: "Buy", entryQuantity: 950, exitQuantity: 900 }]
      },
      {
        rule: "rotate", status: "Exiting", entryDate: "2024-02-01", exitDate: "2024-02-09", exitReason: "stop", closedDate: null,
        holdingDays: 6, notional: 20000, relativePnl: -500, commissions: 10, legs: [leg]
      },
      {
        rule: "rotate", status: "Open", entryDate: "2024-03-01", exitDate: null, exitReason: null, closedDate: null,
        holdingDays: null, notional: 0, relativePnl: null, commissions: 5, legs: []
      }
    ]);
    expect(rows[0]).toMatchObject({ rule: "rotate", status: "Closed", final: true, exitReason: "reverted", holdingDays: 7, relativePnl: 450, return: 0.015 });
    expect(rows[0].legs).toEqual([
      { id: "0:A", instrument: "A · AAA", side: "Sell", entryQuantity: "1,200", exitQuantity: "1,200" },
      { id: "1:BBB", instrument: "BBB", side: "Buy", entryQuantity: "950", exitQuantity: "900" }
    ]);
    expect(rows[1]).toMatchObject({ status: "Exiting", final: false, return: -0.025 });
    expect(rows[2]).toMatchObject({ status: "Open", final: false, exitDate: null, exitReason: null, holdingDays: null, relativePnl: null, return: null, legs: [] });
    expect(new Set(rows.map((row) => row.id)).size).toBe(3);
  });

  it("builds per-instrument data quality rows and shows data-quality warnings once", () => {
    expect(buildDataQualityRows(null)).toEqual([]);
    const report = {
      tradingDays: 250, daysWithCarriedPrice: 5,
      instruments: [
        { instrument: "A", symbol: "AAA", tradingDays: 250, printedDays: 245, carriedForwardDays: 3, staleDays: 1, daysBeforeFirstBar: 1,
          zeroVolumeDays: 2, firstBar: "2024-01-03", lastBar: "2024-12-31", wholeCentCloseShare: 0.42, suspectAdjustedYears: [2019, 2020] },
        { instrument: "B", symbol: "BBB", tradingDays: 0, printedDays: 0, carriedForwardDays: 0, staleDays: 0, daysBeforeFirstBar: 0,
          zeroVolumeDays: 0, firstBar: null, lastBar: null, wholeCentCloseShare: null, suspectAdjustedYears: [] }
      ],
      warnings: ["AAA looks back-adjusted in 2019 and 2020.", "AAA looks back-adjusted in 2019 and 2020."]
    };
    const rows = buildDataQualityRows(report);
    expect(rows[0]).toMatchObject({ instrument: "A · AAA", coverage: 0.98, carriedForwardDays: 3, staleDays: 1, suspectAdjustedYears: "2019, 2020" });
    expect(rows[1]).toMatchObject({ instrument: "B · BBB", coverage: null, firstBar: null, wholeCentCloseShare: null, suspectAdjustedYears: "" });

    expect(splitBacktestWarnings(["Applied 2 dividends.", "AAA looks back-adjusted in 2019 and 2020."], report)).toEqual({
      dataQuality: ["AAA looks back-adjusted in 2019 and 2020."],
      other: ["Applied 2 dividends."]
    });
    expect(splitBacktestWarnings(["Applied 2 dividends."], null)).toEqual({ dataQuality: [], other: ["Applied 2 dividends."] });
    expect(splitBacktestWarnings(null, undefined)).toEqual({ dataQuality: [], other: [] });
  });
});

describe("Security Master", () => {
  const card: StrategyInstrumentCard = {
    alias: "A", symbol: "AAA", status: "Resolved",
    referenceConstants: { coupon: 1.375, dividend_rate: 0.055 },
    referenceDates: { call: "2027-03-15" },
    distributions: [
      { exDate: "2025-11-14", amountPerShare: 0.34 }, { exDate: "2026-02-13", amountPerShare: 0.34375 },
      { exDate: "2026-05-15", amountPerShare: 0.34375 }, { exDate: "2026-08-14", amountPerShare: 0.34375 },
      { exDate: "2026-11-13", amountPerShare: 0.34375 }, { exDate: "2027-02-12", amountPerShare: 0.34375 }
    ],
    unsupportedActions: ["Merger on 2026-07-01"],
    securityId: "sec-1", displayName: "AAA Preferred Series A", assetClass: "Equity", classification: "Preferred share",
    currency: "USD", issuer: "AAA Corp", exchange: "NYSE", country: "US", dividendType: "Fixed", dividendFrequency: "Quarterly",
    creditRating: null, identifiers: [{ kind: "Ticker", value: "AAA" }, { kind: "Isin", value: "US0000000001" }]
  };
  const validation: StrategyBuilderValidation = {
    isRunnable: true, diagnostics: [], securityMasterAvailable: true,
    instruments: [card, { ...card, alias: "B", symbol: "BBB", status: "NotFound", referenceConstants: {}, referenceDates: {}, distributions: [], unsupportedActions: [], displayName: null, identifiers: [] }]
  };

  it("keeps both dividend dimensions without repeating the legacy label", () => {
    const [first] = buildInstrumentCards(pairDefinition(), { ...validation, instruments: [
      { ...card, dividendType: "Cumulative", dividendCalculation: "Fixed", dividendAccumulation: "Cumulative" }
    ] }, "2026-12-01");
    expect(first?.facts).toContainEqual({ label: "Dividends", value: "Fixed · Cumulative · Quarterly" });
  });

  it("builds a card with recorded values, dates, facts and insertion text", () => {
    const [first, second] = buildInstrumentCards(pairDefinition(), validation, "2026-12-01");
    expect(first).toMatchObject({
      index: 0, alias: "A", symbol: "AAA", displayName: "AAA Preferred Series A", status: { label: "Resolved", severity: "ready" },
      unsupportedActions: ["Merger on 2026-07-01"]
    });
    expect(first?.facts).toEqual([
      { label: "Asset class", value: "Equity · Preferred share" }, { label: "Currency", value: "USD" }, { label: "Issuer", value: "AAA Corp" },
      { label: "Exchange", value: "NYSE" }, { label: "Country", value: "US" }, { label: "Dividends", value: "Fixed · Quarterly" }
    ]);
    // The definition types coupon = 1.5, which overrides the recorded 1.375.
    expect(first?.values).toEqual([
      { name: "coupon", value: "1.375", insertText: "A.coupon", typedValue: "1.5", typedDiffers: true },
      { name: "dividend_rate", value: "0.055", insertText: "A.dividend_rate", typedValue: null, typedDiffers: false }
    ]);
    expect(first?.dates).toEqual([{ name: "call", date: "2027-03-15", insertText: "A.days_to_call" }]);
    expect(second).toMatchObject({ status: { label: "Not found", severity: "blocked" }, displayName: null, values: [], dividends: null });
  });

  it("totals the trailing year from ex-dates up to today, leaving out announced future ones", () => {
    expect(summarizeDistributions(card.distributions, "2026-12-01")).toEqual({
      count: 6, lastExDate: "2027-02-12", lastAmount: "0.34375", trailingYearTotal: "1.375", trailingYearCount: 4
    });
    expect(summarizeDistributions([], "2026-12-01")).toBeNull();
    expect(summarizeDistributions(null, "2026-12-01")).toBeNull();
  });

  it("drops a card once the symbol or alias typed no longer matches it, and when nothing is known", () => {
    const retyped = setDefinitionValue(pairDefinition(), "instruments[0].symbol", "ZZZ");
    expect(buildInstrumentCards(retyped, validation, "2026-12-01")[0]).toBeNull();
    expect(buildInstrumentCards(setDefinitionValue(pairDefinition(), "instruments[0].symbol", " aaa "), validation, "2026-12-01")[0]).not.toBeNull();
    expect(buildInstrumentCards(setDefinitionValue(pairDefinition(), "instruments[0].alias", "X"), validation, "2026-12-01")[0]).toBeNull();
    expect(buildInstrumentCards(pairDefinition(), { isRunnable: true, diagnostics: [], instruments: null }, "2026-12-01")).toEqual([null, null]);
    expect(buildInstrumentCards(pairDefinition(), null, "2026-12-01")).toEqual([null, null]);
  });

  it("offers no insertion text while the instrument has no alias", () => {
    const unnamed = setDefinitionValue(pairDefinition(), "instruments[0].alias", "");
    const cards = buildInstrumentCards(unnamed, { ...validation, instruments: [{ ...card, alias: "" }] }, "2026-12-01");
    expect(cards[0]?.values[0].insertText).toBeNull();
    expect(cards[0]?.dates[0].insertText).toBeNull();
  });

  it("treats only an explicit false as unavailable", () => {
    expect(isSecurityMasterUnavailable({ isRunnable: true, diagnostics: [], securityMasterAvailable: false })).toBe(true);
    expect(isSecurityMasterUnavailable({ isRunnable: true, diagnostics: [] })).toBe(false);
    expect(isSecurityMasterUnavailable(validation)).toBe(false);
    expect(isSecurityMasterUnavailable(null)).toBe(false);
  });

  it("labels each status and summarizes them for a backtest result", () => {
    expect(instrumentStatusPresentation("Inactive")).toEqual({ label: "Inactive", severity: "review" });
    expect(instrumentStatusPresentation("Unavailable")).toEqual({ label: "Security Master unavailable", severity: "info" });
    expect(buildInstrumentStatusLines(validation).map((line) => [line.alias, line.symbol, line.label])).toEqual([
      ["A", "AAA", "Resolved"], ["B", "BBB", "Not found"]
    ]);
    expect(buildInstrumentStatusLines({ isRunnable: true, diagnostics: [], instruments: null })).toEqual([]);
  });

  it("places the Security Master findings on the symbol, the constant row and the instruments list", () => {
    const grouped = groupDiagnostics(pairDefinition(), [
      { severity: "Warning", path: "instruments", message: "Terms are read as they stand today." },
      { severity: "Error", path: "instruments[1].symbol", message: "BBB is not in the Security Master." },
      { severity: "Warning", path: "instruments[0].constants.coupon", message: "Typed 1.5 differs from the recorded 1.375." }
    ]);
    expect(Object.keys(grouped.byPath)).toEqual(["instruments", "instruments[1].symbol", "instruments[0].constants.coupon"]);
    expect(grouped.unmapped).toEqual([]);
    expect(countDiagnosticsBySection(grouped).instruments).toEqual({ errors: 1, warnings: 2 });
  });

  it("turns search hits into symbols, preferring the matched ticker and flagging a non-ticker", () => {
    const entry = (id: string, classification: Partial<SecurityMasterEntry["classification"]>, status: SecurityMasterEntry["status"] = "Active"): SecurityMasterEntry => ({
      securityId: id, displayName: `Security ${id}`, status,
      classification: { assetClass: "Equity", subType: null, primaryIdentifierKind: null, primaryIdentifierValue: null, ...classification },
      economicDefinition: { currency: "USD", version: 1, effectiveFrom: null, effectiveTo: null } as SecurityMasterEntry["economicDefinition"]
    });
    expect(buildSecuritySearchOptions([
      entry("1", { primaryIdentifierKind: "Ticker", primaryIdentifierValue: "AAA" }),
      entry("2", { primaryIdentifierKind: "Isin", primaryIdentifierValue: "US0000000002", matchedIdentifierKind: "Ticker", matchedIdentifierValue: "BBB" }),
      entry("3", { primaryIdentifierKind: "Isin", primaryIdentifierValue: "US0000000003" }, "Inactive"),
      entry("4", {}),
      entry("1", { primaryIdentifierKind: "Ticker", primaryIdentifierValue: "DUP" })
    ])).toEqual([
      { securityId: "1", symbol: "AAA", symbolKind: null, displayName: "Security 1", detail: "Equity · USD" },
      { securityId: "2", symbol: "BBB", symbolKind: null, displayName: "Security 2", detail: "Equity · USD" },
      { securityId: "3", symbol: "US0000000003", symbolKind: "Isin", displayName: "Security 3", detail: "Equity · USD · Inactive" }
    ]);
    expect(buildSecuritySearchOptions(null)).toEqual([]);
  });

  it("suggests the first unused alias", () => {
    expect(suggestAlias(createBlankDefinition())).toBe("A");
    expect(suggestAlias(pairDefinition())).toBe("C");
  });

  it("stops searching after a refusal but not after a transient failure", () => {
    expect(describeSecuritySearchFailure(new ApiError({ path: "/x", status: 403 }))).toMatchObject({ permanent: true });
    expect(describeSecuritySearchFailure(new ApiError({ path: "/x", status: 403 })).message).toMatch(/not available with your permissions/);
    expect(describeSecuritySearchFailure(new ApiError({ path: "/x", status: 503 }))).toMatchObject({ permanent: false });
    expect(describeSecuritySearchFailure(new Error("offline")).message).toMatch(/unavailable right now/);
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

describe("leg balancing and the regime series", () => {
  it("defaults balanceLegs to false and round-trips it through normalize and the JSON text", () => {
    expect(createRule().balanceLegs).toBe(false);
    const omitted = normalizeDefinition({ name: "Minimal", rules: [{ name: "r" }] });
    expect(omitted.ok === true && omitted.definition.rules[0]!.balanceLegs).toBe(false);

    const definition = { ...createBlankDefinition(), rules: [{ ...createRule(), name: "rotate", balanceLegs: true }] };
    const parsed = parseDefinitionJson(serializeDefinition(definition));
    expect(parsed).toEqual({ ok: true, definition, ignored: [] });
    expect(JSON.parse(serializeDefinition(definition)).rules[0].balanceLegs).toBe(true);
    // An imported saved definition or example wraps the definition; the flag survives that too.
    const wrapped = normalizeDefinition({ definitionId: "x", definition });
    expect(wrapped.ok === true && wrapped.definition.rules[0]!.balanceLegs).toBe(true);

    expect(normalizeDefinition({ name: "Bad", rules: [{ balanceLegs: "yes" }] })).toEqual({ ok: false, errors: ["rules[0].balanceLegs must be true or false."] });
    expect(getDefinitionValue(setDefinitionValue(definition, "rules[0].balanceLegs", false), "rules[0].balanceLegs")).toBe(false);
    expect(resolveDiagnosticTarget(definition, "rules[0].balanceLegs")).toBe("rules[0].balanceLegs");
  });

  it("sends regimeSeries only when one is chosen, and refuses a series the definition no longer has", () => {
    const definition = { ...createBlankDefinition(), series: [{ name: "z", expression: "1" }] };
    const dated = { ...createBacktestForm(), from: "2024-01-02", to: "2024-06-28" };
    expect(createBacktestForm().regimeSeries).toBe("");
    const none = buildBacktestRequest(definition, dated);
    expect(none.ok === true && "regimeSeries" in none.request).toBe(false);
    const chosen = buildBacktestRequest(definition, { ...dated, regimeSeries: "z" });
    expect(chosen.ok === true && chosen.request.regimeSeries).toBe("z");
    expect(buildBacktestRequest(definition, { ...dated, regimeSeries: "gone" }))
      .toEqual({ ok: false, errors: { regimeSeries: '"gone" is no longer a series of the definition. Choose another, or none.' } });
  });
});
