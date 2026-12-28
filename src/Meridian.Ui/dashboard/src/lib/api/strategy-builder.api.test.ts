import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  STRATEGY_BUILDER_API_ENDPOINTS,
  strategyBuilderDefinitionEndpoint,
  strategyBuilderDividendsEndpoint,
  strategyBuilderEvidenceEndpoint,
  strategyBuilderResearchEndpoint,
  strategyBuilderSavedScanEndpoint,
  strategyBuilderSavedScanRunEndpoint,
  strategyBuilderScanSymbolsEndpoint,
  strategyBuilderSweepExperimentsEndpoint,
  strategyBuilderThesisEndpoint,
  strategyBuilderTrialsEndpoint
} from "@/lib/workstation-endpoints.strategy-builder";
import type { StrategyDefinition } from "@/types";
import {
  deleteStrategyBuilderDefinition,
  deleteStrategyBuilderDividends,
  deleteStrategyBuilderSavedScan,
  getStrategyBuilderDividendHistory,
  getStrategyBuilderDividends,
  getStrategyBuilderEvidence,
  getStrategyBuilderResearch,
  getStrategyBuilderSavedScans,
  getStrategyBuilderBarVersions,
  getStrategyBuilderScanSymbols,
  getStrategyBuilderSweepExperiment,
  getStrategyBuilderSweepExperiments,
  getStrategyBuilderTrials,
  importStrategyBuilderDividends,
  runStrategyBuilderPairStatistics,
  runStrategyBuilderSavedScan,
  runStrategyBuilderSignalScan,
  runStrategyBuilderUniverseScan,
  saveStrategyBuilderScan,
  readStrategyBuilderBacktestRefusal,
  readStrategyBuilderDividendImportRefusal,
  readStrategyBuilderEvidenceRefusal,
  recordStrategyBuilderEvidence,
  reproduceStrategyBuilderEvidence,
  readStrategyBuilderSaveConflict,
  runStrategyBuilderBacktest,
  runStrategyBuilderCombination,
  runStrategyBuilderCostSensitivity,
  runStrategyBuilderPeriods,
  runStrategyBuilderPlacebo,
  runStrategyBuilderDecisiveDays,
  runStrategyBuilderProviderSensitivity,
  runStrategyBuilderSweep,
  runStrategyBuilderWalkForward,
  saveStrategyBuilderDefinition,
  saveStrategyBuilderThesis,
  validateStrategyBuilderDefinition
} from "./strategy-builder.api";

const definition = { name: "Pair" } as StrategyDefinition;

function respond(status: number, body: unknown) {
  const text = body === undefined ? "" : JSON.stringify(body);
  return vi.fn(async () => new Response(status === 204 ? null : text, { status, headers: { "Content-Type": "application/json" } }));
}

afterEach(() => vi.unstubAllGlobals());

describe("strategy builder endpoints", () => {
  it("builds the saved-definition route from the generated template", () => {
    expect(strategyBuilderDefinitionEndpoint("pair-rotation")).toBe("/api/workstation/strategy/builder/definitions/pair-rotation");
    expect(strategyBuilderDefinitionEndpoint("pair rotation", "rev/1"))
      .toBe("/api/workstation/strategy/builder/definitions/pair%20rotation?revision=rev%2F1");
    expect(() => strategyBuilderDefinitionEndpoint(" ")).toThrow(/definitionId is required/);
  });
});

describe("runStrategyBuilderBacktest", () => {
  const request = { definition, from: "2024-01-02", to: "2024-02-02" };

  it("posts the request and returns a completed run", async () => {
    const fetchMock = respond(200, { validation: { isRunnable: true, diagnostics: [] }, summary: { finalEquity: 1 } });
    vi.stubGlobal("fetch", fetchMock);
    const result = await runStrategyBuilderBacktest(request);
    expect(result.summary).toEqual({ finalEquity: 1 });
    const [path, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(path).toBe(STRATEGY_BUILDER_API_ENDPOINTS.runBacktest);
    expect(init.method).toBe("POST");
    expect(JSON.parse(String(init.body))).toEqual(request);
  });

  it("returns, rather than throws, the body of a run the service declined", async () => {
    const body = { validation: { isRunnable: true, diagnostics: [] }, error: "No stored daily bars for AAA." };
    vi.stubGlobal("fetch", respond(400, body));
    await expect(runStrategyBuilderBacktest(request)).resolves.toEqual(body);
  });

  it("still rejects a 400 that is not a backtest response, and other failures", async () => {
    vi.stubGlobal("fetch", respond(400, { error: "A strategy definition is required." }));
    await expect(runStrategyBuilderBacktest(request)).rejects.toMatchObject({ status: 400, detail: "A strategy definition is required." });
    vi.stubGlobal("fetch", respond(403, undefined));
    await expect(runStrategyBuilderBacktest(request)).rejects.toMatchObject({ status: 403 });
  });

  it("reads a refusal only from a 400 carrying a validation", () => {
    const refusal = new ApiError({ path: "/x", status: 400, responseBody: JSON.stringify({ validation: { isRunnable: false, diagnostics: [] } }) });
    expect(readStrategyBuilderBacktestRefusal(refusal)).toEqual({ validation: { isRunnable: false, diagnostics: [] } });
    expect(readStrategyBuilderBacktestRefusal(new ApiError({ path: "/x", status: 500, responseBody: refusal.responseBody }))).toBeNull();
    expect(readStrategyBuilderBacktestRefusal(new ApiError({ path: "/x", status: 400, responseBody: "not json" }))).toBeNull();
    expect(readStrategyBuilderBacktestRefusal(new Error("offline"))).toBeNull();
  });
});

describe("Security Master additions", () => {
  it("sends the corporate-action source and requirement, and returns instrument cards from the validation", async () => {
    const validation = {
      isRunnable: true, diagnostics: [], securityMasterAvailable: true,
      instruments: [{ alias: "A", symbol: "AAA", status: "Resolved", referenceConstants: { dividend_rate: 0.055 } }]
    };
    const fetchMock = respond(200, { validation, summary: { finalEquity: 1 }, warnings: ["Applied 4 dividends for AAA."] });
    vi.stubGlobal("fetch", fetchMock);
    const result = await runStrategyBuilderBacktest({
      definition, from: "2024-01-02", to: "2024-02-02", corporateActions: "CashEventsOnly", requireSecurityMaster: true
    });
    const [, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(JSON.parse(String(init.body))).toMatchObject({ corporateActions: "CashEventsOnly", requireSecurityMaster: true });
    expect(result.validation.securityMasterAvailable).toBe(true);
    expect(result.validation.instruments?.[0]).toMatchObject({ status: "Resolved", referenceConstants: { dividend_rate: 0.055 } });
  });

  it("returns the refusal when cash events are sent with adjusted prices or an instrument is required and missing", async () => {
    const body = {
      validation: { isRunnable: true, diagnostics: [], securityMasterAvailable: true, instruments: [{ alias: "B", symbol: "BBB", status: "NotFound" }] },
      error: "Every instrument must be in the Security Master: BBB was not found."
    };
    vi.stubGlobal("fetch", respond(400, body));
    await expect(runStrategyBuilderBacktest({ definition, from: "2024-01-02", to: "2024-02-02", requireSecurityMaster: true })).resolves.toEqual(body);
  });

  it("posts only the definition to validate and passes the Security Master fields of the answer through", async () => {
    const fetchMock = respond(200, { isRunnable: true, diagnostics: [], securityMasterAvailable: false, instruments: null });
    vi.stubGlobal("fetch", fetchMock);
    const result = await validateStrategyBuilderDefinition(definition);
    const [path, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(path).toBe(STRATEGY_BUILDER_API_ENDPOINTS.validate);
    expect(JSON.parse(String(init.body))).toEqual(definition);
    expect(result).toMatchObject({ securityMasterAvailable: false, instruments: null });
  });
});

describe("saving and deleting", () => {
  it("surfaces a revision conflict with the stored revision", async () => {
    vi.stubGlobal("fetch", respond(409, { error: "The saved definition changed. Reopen the latest revision before saving.", currentRevision: "rev-2" }));
    const failure = await saveStrategyBuilderDefinition({ definition, definitionId: "pair", expectedRevision: "rev-1" }).catch((error: unknown) => error);
    expect(readStrategyBuilderSaveConflict(failure)).toEqual({
      message: "The saved definition changed. Reopen the latest revision before saving.",
      currentRevision: "rev-2"
    });
  });

  it("reports a conflict whose definition is gone, and ignores other failures", () => {
    const gone = new ApiError({ path: "/x", status: 409, responseBody: JSON.stringify({ error: "The definition no longer exists.", currentRevision: null }) });
    expect(readStrategyBuilderSaveConflict(gone)).toEqual({ message: "The definition no longer exists.", currentRevision: null });
    expect(readStrategyBuilderSaveConflict(new ApiError({ path: "/x", status: 400 }))).toBeNull();
    expect(readStrategyBuilderSaveConflict(new Error("offline"))).toBeNull();
  });

  it("deletes the named revision", async () => {
    const fetchMock = respond(204, undefined);
    vi.stubGlobal("fetch", fetchMock);
    await expect(deleteStrategyBuilderDefinition("pair", "rev-1")).resolves.toBeUndefined();
    const [path, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(path).toBe("/api/workstation/strategy/builder/definitions/pair?revision=rev-1");
    expect(init.method).toBe("DELETE");
  });
});

describe("research studies", () => {
  const backtest = { definition, from: "2024-01-02", to: "2024-12-31", useStoredDividends: false };
  const validation = { isRunnable: true, diagnostics: [] };

  function sent(fetchMock: ReturnType<typeof respond>) {
    const [path, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    return { path, method: init.method, body: JSON.parse(String(init.body)) as unknown };
  }

  it("uses the generated study and dividend routes", () => {
    expect(STRATEGY_BUILDER_API_ENDPOINTS).toMatchObject({
      sweep: "/api/workstation/strategy/builder/sweep",
      walkForward: "/api/workstation/strategy/builder/walk-forward",
      costSensitivity: "/api/workstation/strategy/builder/cost-sensitivity",
      dividends: "/api/workstation/strategy/builder/dividends"
    });
    expect(strategyBuilderDividendsEndpoint("PCG-PA")).toBe("/api/workstation/strategy/builder/dividends/PCG-PA");
    expect(strategyBuilderDividendsEndpoint("BRK.B")).toBe("/api/workstation/strategy/builder/dividends/BRK.B");
    expect(() => strategyBuilderDividendsEndpoint(" ")).toThrow(/symbol is required/);
  });

  it("posts a sweep with the backtest, the ranges and the objective", async () => {
    const request = { backtest, parameters: [{ name: "window", values: [10, 20] }], objective: "SharpeRatio" as const };
    const body = { validation, objective: "SharpeRatio", runs: [{ parameters: { window: 10 }, objective: 1.2 }], bestRun: 0, warnings: [] };
    const fetchMock = respond(200, body);
    vi.stubGlobal("fetch", fetchMock);
    await expect(runStrategyBuilderSweep(request)).resolves.toEqual(body);
    expect(sent(fetchMock)).toEqual({ path: STRATEGY_BUILDER_API_ENDPOINTS.sweep, method: "POST", body: request });
  });

  it("posts a walk-forward study with its periods", async () => {
    const request = {
      backtest, parameters: [{ name: "window", values: [10, 20] }],
      trainingDays: 180, testDays: 60, stepDays: 0, anchoredTraining: true, objective: "RuleContribution" as const
    };
    const fetchMock = respond(200, { validation, objective: "RuleContribution", windows: [], outOfSampleClosedTrades: 0 });
    vi.stubGlobal("fetch", fetchMock);
    const result = await runStrategyBuilderWalkForward(request);
    expect(result.windows).toEqual([]);
    expect(sent(fetchMock)).toEqual({ path: STRATEGY_BUILDER_API_ENDPOINTS.walkForward, method: "POST", body: request });
  });

  it("keeps structured source inventory on a refused study and posts the revised restriction", async () => {
    const path = "/api/workstation/strategy/builder/provider-sensitivity";
    const refusal = { validation, priceToleranceBasisPoints: 10, storedSources: ["A", "B", "C", "D", "E", "F", "G"], error: "At most six." };
    vi.stubGlobal("fetch", respond(400, refusal));
    expect(await runStrategyBuilderProviderSensitivity({ backtest })).toEqual(refusal);
    const request = { backtest, sources: ["A", "G"], priceToleranceBasisPoints: 0.001 };
    const retry = respond(200, { validation, runs: [], comparisons: [] });
    vi.stubGlobal("fetch", retry);
    await runStrategyBuilderProviderSensitivity(request);
    expect(sent(retry)).toEqual({ path, method: "POST", body: request });
  });

  it("posts a disputed-day test and returns a refusal with its suggested tolerance", async () => {
    const request = { backtest, baseSource: "ALPHA", otherSource: "BETA", priceToleranceBasisPoints: 10 };
    const refusal = { validation, priceToleranceBasisPoints: 10, disputedDays: 118, toleranceForLimit: 42.17, error: "118 days are disputed at 10 bp." };
    const fetchMock = respond(400, refusal);
    vi.stubGlobal("fetch", fetchMock);
    expect(await runStrategyBuilderDecisiveDays(request)).toEqual(refusal);
    expect(sent(fetchMock)).toEqual({ path: "/api/workstation/strategy/builder/provider-sensitivity/days", method: "POST", body: request });
  });

  it("posts a cost sensitivity study with its slippage levels", async () => {
    const request = { backtest, slippageBasisPoints: [0, 5, 10] };
    const fetchMock = respond(200, { validation, runs: [], breakevenSlippageBasisPoints: 7.5, warnings: [] });
    vi.stubGlobal("fetch", fetchMock);
    const result = await runStrategyBuilderCostSensitivity(request);
    expect(result.breakevenSlippageBasisPoints).toBe(7.5);
    expect(sent(fetchMock)).toEqual({ path: STRATEGY_BUILDER_API_ENDPOINTS.costSensitivity, method: "POST", body: request });
  });

  it("posts a placebo study to its generated route and returns a refusal as an answer", async () => {
    expect(STRATEGY_BUILDER_API_ENDPOINTS.placebo).toBe("/api/workstation/strategy/builder/placebo");

    const request = { backtest, draws: 500, seed: 7 };
    let fetchMock = respond(200, { validation, result: { tradesCompared: 12, pValue: 0.02, reading: "BeatsRandomTiming" } });
    vi.stubGlobal("fetch", fetchMock);
    await expect(runStrategyBuilderPlacebo(request)).resolves.toMatchObject({ result: { tradesCompared: 12, reading: "BeatsRandomTiming" } });
    expect(sent(fetchMock)).toEqual({ path: STRATEGY_BUILDER_API_ENDPOINTS.placebo, method: "POST", body: request });

    const refused = { validation, error: "A placebo comparison needs at least 10 closed trades; this run closed 3." };
    fetchMock = respond(400, refused);
    vi.stubGlobal("fetch", fetchMock);
    await expect(runStrategyBuilderPlacebo({ backtest })).resolves.toEqual(refused);
  });

  it("posts a period study and a combination to their generated routes", async () => {
    expect(STRATEGY_BUILDER_API_ENDPOINTS).toMatchObject({
      periods: "/api/workstation/strategy/builder/periods",
      combination: "/api/workstation/strategy/builder/combination"
    });

    const periods = { backtest, period: "Quarter" as const };
    let fetchMock = respond(200, { validation, period: "Quarter", periods: [] });
    vi.stubGlobal("fetch", fetchMock);
    await expect(runStrategyBuilderPeriods(periods)).resolves.toMatchObject({ periods: [] });
    expect(sent(fetchMock)).toEqual({ path: STRATEGY_BUILDER_API_ENDPOINTS.periods, method: "POST", body: periods });

    const combination = { sleeves: [{ label: "One", backtest }, { backtest: { ...backtest, initialCash: 5000 } }] };
    fetchMock = respond(200, { validation, combined: { netPnl: 12 } });
    vi.stubGlobal("fetch", fetchMock);
    await expect(runStrategyBuilderCombination(combination)).resolves.toMatchObject({ combined: { netPnl: 12 } });
    expect(sent(fetchMock)).toEqual({ path: STRATEGY_BUILDER_API_ENDPOINTS.combination, method: "POST", body: combination });

    const refused = { validation, error: "A combination takes between 2 and 8 sleeves." };
    vi.stubGlobal("fetch", respond(400, refused));
    await expect(runStrategyBuilderCombination({ sleeves: [] })).resolves.toEqual(refused);
  });

  it("returns a refused study in its ordinary shape and rejects any other failure", async () => {
    const refused = { validation, objective: "RuleContribution", error: "The ranges make more than 200 combinations. Use fewer values." };
    vi.stubGlobal("fetch", respond(400, refused));
    await expect(runStrategyBuilderSweep({ backtest, parameters: [], objective: "RuleContribution" })).resolves.toEqual(refused);

    vi.stubGlobal("fetch", respond(400, { error: "The request body is not valid: unknown property." }));
    await expect(runStrategyBuilderCostSensitivity({ backtest })).rejects.toMatchObject({ status: 400 });
    vi.stubGlobal("fetch", respond(403, undefined));
    await expect(runStrategyBuilderWalkForward({
      backtest, parameters: [], trainingDays: 1, testDays: 1, stepDays: 0, anchoredTraining: false, objective: "NetPnl"
    })).rejects.toMatchObject({ status: 403 });
  });
});

describe("dividend histories", () => {
  const history = { symbol: "PCG-PA", updatedAt: "2026-11-30T15:04:00Z", updatedBy: "operator", dividends: [{ exDate: "2024-03-15", amountPerShare: 0.4375 }] };

  it("lists histories and reads one symbol", async () => {
    const listMock = respond(200, [{ symbol: "PCG-PA", count: 1, first: "2024-03-15", last: "2024-03-15", updatedAt: history.updatedAt, updatedBy: "operator" }]);
    vi.stubGlobal("fetch", listMock);
    await expect(getStrategyBuilderDividends()).resolves.toHaveLength(1);
    expect((listMock.mock.calls[0] as unknown as [string])[0]).toBe(STRATEGY_BUILDER_API_ENDPOINTS.dividends);

    const oneMock = respond(200, history);
    vi.stubGlobal("fetch", oneMock);
    await expect(getStrategyBuilderDividendHistory("PCG-PA")).resolves.toEqual(history);
    expect((oneMock.mock.calls[0] as unknown as [string])[0]).toBe("/api/workstation/strategy/builder/dividends/PCG-PA");

    vi.stubGlobal("fetch", respond(404, { error: "No dividend history is recorded for that symbol." }));
    await expect(getStrategyBuilderDividendHistory("NONE")).rejects.toMatchObject({ status: 404 });
  });

  it("puts CSV text for a symbol and returns the stored history", async () => {
    const fetchMock = respond(200, { history, errors: [] });
    vi.stubGlobal("fetch", fetchMock);
    await expect(importStrategyBuilderDividends("PCG-PA", { csv: "Date,Dividend\n2024-03-15,0.4375" })).resolves.toEqual({ history, errors: [] });
    const [path, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(path).toBe("/api/workstation/strategy/builder/dividends/PCG-PA");
    expect(init.method).toBe("PUT");
    expect(JSON.parse(String(init.body))).toEqual({ csv: "Date,Dividend\n2024-03-15,0.4375" });
  });

  it("returns a refused import with its errors and rejects any other failure", async () => {
    const errors = ["Line 3: 'soon' is not a date.", "2024-03-15 appears 2 times. Combine payments with the same ex-date into one row."];
    vi.stubGlobal("fetch", respond(400, { history: null, errors }));
    await expect(importStrategyBuilderDividends("PCG-PA", { csv: "x" })).resolves.toEqual({ history: null, errors });

    vi.stubGlobal("fetch", respond(400, { error: "A request body is required." }));
    await expect(importStrategyBuilderDividends("PCG-PA", {})).rejects.toMatchObject({ status: 400 });
    vi.stubGlobal("fetch", respond(403, undefined));
    await expect(importStrategyBuilderDividends("PCG-PA", { csv: "x" })).rejects.toMatchObject({ status: 403 });

    expect(readStrategyBuilderDividendImportRefusal(new ApiError({ path: "/x", status: 400, responseBody: JSON.stringify({ history: null, errors: ["a", 1] }) })))
      .toEqual({ history: null, errors: ["a"] });
    expect(readStrategyBuilderDividendImportRefusal(new ApiError({ path: "/x", status: 500, responseBody: JSON.stringify({ errors: ["a"] }) }))).toBeNull();
    expect(readStrategyBuilderDividendImportRefusal(new Error("offline"))).toBeNull();
  });

  it("deletes a symbol's history", async () => {
    const fetchMock = respond(204, undefined);
    vi.stubGlobal("fetch", fetchMock);
    await expect(deleteStrategyBuilderDividends("PCG-PA")).resolves.toBeUndefined();
    const [path, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(path).toBe("/api/workstation/strategy/builder/dividends/PCG-PA");
    expect(init.method).toBe("DELETE");
  });
});

describe("scans", () => {
  const backtest = { definition, from: "2024-01-02", to: "2024-12-31", regimeSeries: "z" };
  const validation = { isRunnable: true, diagnostics: [] };
  const call = (mock: ReturnType<typeof respond>) => mock.mock.calls[0] as unknown as [string, RequestInit];

  it("builds the scan and saved-scan routes from the generated templates", () => {
    expect(STRATEGY_BUILDER_API_ENDPOINTS.scanUniverse).toBe("/api/workstation/strategy/builder/scan/universe");
    expect(STRATEGY_BUILDER_API_ENDPOINTS.scanSignals).toBe("/api/workstation/strategy/builder/scan/signals");
    expect(STRATEGY_BUILDER_API_ENDPOINTS.scanPairs).toBe("/api/workstation/strategy/builder/scan/pairs");
    expect(strategyBuilderScanSymbolsEndpoint("2024-01-02", "2024-12-31"))
      .toBe("/api/workstation/strategy/builder/scan/symbols?from=2024-01-02&to=2024-12-31");
    expect(strategyBuilderSavedScanEndpoint("ab12")).toBe("/api/workstation/strategy/builder/saved-scans/ab12");
    expect(strategyBuilderSavedScanRunEndpoint("ab12", "2024-06-28")).toBe("/api/workstation/strategy/builder/saved-scans/ab12/run?asOf=2024-06-28");
    expect(strategyBuilderSavedScanRunEndpoint("ab12")).toBe("/api/workstation/strategy/builder/saved-scans/ab12/run");
  });

  it("posts a universe scan and returns a refused one instead of throwing", async () => {
    const request = { backtest, universe: { symbols: ["AAA", "BBB"] }, objective: "RuleContribution" as const };
    const fetchMock = respond(200, { validation, objective: "RuleContribution", rows: [] });
    vi.stubGlobal("fetch", fetchMock);
    await expect(runStrategyBuilderUniverseScan(request)).resolves.toMatchObject({ rows: [] });
    const [path, init] = call(fetchMock);
    expect(path).toBe(STRATEGY_BUILDER_API_ENDPOINTS.scanUniverse);
    expect(init.method).toBe("POST");
    expect(JSON.parse(String(init.body))).toEqual(request);

    const refused = { validation, objective: "RuleContribution", error: "301 candidates exceed the limit of 300. Use fewer symbols or list candidates explicitly." };
    vi.stubGlobal("fetch", respond(400, refused));
    await expect(runStrategyBuilderUniverseScan(request)).resolves.toEqual(refused);
    vi.stubGlobal("fetch", respond(403, undefined));
    await expect(runStrategyBuilderUniverseScan(request)).rejects.toMatchObject({ status: 403 });
  });

  it("posts a signal scan and returns a refused one instead of throwing", async () => {
    const request = { definition, universe: { candidates: [{ symbols: { A: "AAA", B: "BBB" }, label: "first" }] }, asOf: "2024-06-28", lookbackDays: 250 };
    const fetchMock = respond(200, { validation, asOf: "2024-06-28", rows: [] });
    vi.stubGlobal("fetch", fetchMock);
    await expect(runStrategyBuilderSignalScan(request)).resolves.toMatchObject({ asOf: "2024-06-28" });
    const [path, init] = call(fetchMock);
    expect(path).toBe(STRATEGY_BUILDER_API_ENDPOINTS.scanSignals);
    expect(JSON.parse(String(init.body))).toEqual(request);

    const refused = { validation: { isRunnable: false, diagnostics: [] }, error: "The lookback must be between 1 and 3660 days." };
    vi.stubGlobal("fetch", respond(400, refused));
    await expect(runStrategyBuilderSignalScan(request)).resolves.toEqual(refused);
    vi.stubGlobal("fetch", respond(403, undefined));
    await expect(runStrategyBuilderSignalScan(request)).rejects.toMatchObject({ status: 403 });
  });

  it("posts pair statistics and returns a refusal, which carries no validation, as its error", async () => {
    const request = { from: "2024-01-02", to: "2024-12-31", symbols: ["AAA", "BBB"], window: 250, spreadExpression: "log(A.close / B.close)", requireFreshPrices: true };
    const fetchMock = respond(200, { rows: [{ a: "AAA", b: "BBB", observations: 250 }], warnings: [] });
    vi.stubGlobal("fetch", fetchMock);
    await expect(runStrategyBuilderPairStatistics(request)).resolves.toMatchObject({ rows: [{ a: "AAA", b: "BBB" }] });
    const [path, init] = call(fetchMock);
    expect(path).toBe(STRATEGY_BUILDER_API_ENDPOINTS.scanPairs);
    expect(JSON.parse(String(init.body))).toEqual(request);

    vi.stubGlobal("fetch", respond(400, { rows: null, warnings: null, error: "The window must be between 3 and 5000 trading days." }));
    await expect(runStrategyBuilderPairStatistics(request)).resolves.toEqual({ error: "The window must be between 3 and 5000 trading days." });
    vi.stubGlobal("fetch", respond(400, undefined));
    await expect(runStrategyBuilderPairStatistics(request)).rejects.toMatchObject({ status: 400 });
    vi.stubGlobal("fetch", respond(403, undefined));
    await expect(runStrategyBuilderPairStatistics(request)).rejects.toMatchObject({ status: 403 });
  });

  it("reads the symbols with stored bars for a window", async () => {
    const fetchMock = respond(200, ["PCG-PA", "PCG-PB"]);
    vi.stubGlobal("fetch", fetchMock);
    await expect(getStrategyBuilderScanSymbols("2012-01-03", "2018-12-31")).resolves.toEqual(["PCG-PA", "PCG-PB"]);
    expect(call(fetchMock)[0]).toBe("/api/workstation/strategy/builder/scan/symbols?from=2012-01-03&to=2018-12-31");
  });

  it("asks for the stored versions of the bars, at a cutoff when one is given", async () => {
    const fetchMock = respond(200, { changedSessions: 0, bars: [] });
    vi.stubGlobal("fetch", fetchMock);
    await expect(getStrategyBuilderBarVersions(["PCG-PA", "PCG-PB"], "2012-01-03", "2018-12-31", "2026-12-20T09:30:00+00:00"))
      .resolves.toEqual({ changedSessions: 0, bars: [] });
    const url = new URL(call(fetchMock)[0], "http://host");
    expect(url.pathname).toBe("/api/workstation/strategy/builder/bar-versions");
    expect(Object.fromEntries(url.searchParams)).toEqual({
      symbols: "PCG-PA,PCG-PB", from: "2012-01-03", to: "2018-12-31", receivedThrough: "2026-12-20T09:30:00+00:00"
    });
  });
});

describe("saved scans", () => {
  const scan = { definition, universe: { symbols: ["AAA", "BBB"] }, asOf: "2024-06-28", lookbackDays: 250 };
  const call = (mock: ReturnType<typeof respond>) => mock.mock.calls[0] as unknown as [string, RequestInit];

  it("lists saved scans and posts the name and the scan to save one", async () => {
    const listMock = respond(200, [{ scanId: "ab12", name: "Pairs" }]);
    vi.stubGlobal("fetch", listMock);
    await expect(getStrategyBuilderSavedScans()).resolves.toHaveLength(1);
    expect(call(listMock)[0]).toBe(STRATEGY_BUILDER_API_ENDPOINTS.savedScans);

    const saveMock = respond(200, { scanId: "ab12", name: "Pairs" });
    vi.stubGlobal("fetch", saveMock);
    await expect(saveStrategyBuilderScan({ name: "Pairs", scan })).resolves.toMatchObject({ scanId: "ab12" });
    const [path, init] = call(saveMock);
    expect(path).toBe(STRATEGY_BUILDER_API_ENDPOINTS.savedScans);
    expect(init.method).toBe("POST");
    expect(JSON.parse(String(init.body))).toEqual({ name: "Pairs", scan });
    vi.stubGlobal("fetch", respond(403, undefined));
    await expect(saveStrategyBuilderScan({ scan })).rejects.toMatchObject({ status: 403 });
  });

  it("runs a saved scan as of a day with an empty POST, and deletes one", async () => {
    const result = { saved: { scanId: "ab12" }, result: { validation: { isRunnable: true, diagnostics: [] }, rows: [] }, newSignals: [], endedSignals: [], hadPreviousRun: false };
    const runMock = respond(200, result);
    vi.stubGlobal("fetch", runMock);
    await expect(runStrategyBuilderSavedScan("ab12", "2024-06-28")).resolves.toEqual(result);
    const [path, init] = call(runMock);
    expect(path).toBe("/api/workstation/strategy/builder/saved-scans/ab12/run?asOf=2024-06-28");
    expect(init.method).toBe("POST");
    expect(init.body).toBeUndefined();
    vi.stubGlobal("fetch", respond(400, { error: "The definition has errors and cannot be run." }));
    await expect(runStrategyBuilderSavedScan("ab12", "2024-06-28")).rejects.toMatchObject({ status: 400, detail: "The definition has errors and cannot be run." });

    const deleteMock = respond(204, undefined);
    vi.stubGlobal("fetch", deleteMock);
    await expect(deleteStrategyBuilderSavedScan("ab12")).resolves.toBeUndefined();
    expect(call(deleteMock)[0]).toBe("/api/workstation/strategy/builder/saved-scans/ab12");
    expect(call(deleteMock)[1].method).toBe("DELETE");
  });
});

describe("retained research", () => {
  const research = "/api/workstation/strategy/builder/definitions/pair/research";
  const thesis = { rationale: "Yields converge.", expectedEdge: "The gap.", falsificationCriterion: "Rules add nothing after costs." };
  const record = { kind: "Backtest" as const, expectedRevision: "rev-1", backtest: { from: "2024-01-02", to: "2024-12-31" } };

  function sent(fetchMock: ReturnType<typeof respond>) {
    const [path, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    return { path, method: init.method ?? "GET", body: init.body === undefined ? undefined : JSON.parse(String(init.body)) as unknown };
  }

  it("builds the research routes from the generated templates", () => {
    expect(strategyBuilderResearchEndpoint("pair")).toBe(research);
    expect(strategyBuilderResearchEndpoint("pair", 365)).toBe(`${research}?maxEvidenceAgeDays=365`);
    expect(strategyBuilderThesisEndpoint("pair")).toBe(`${research}/thesis`);
    expect(strategyBuilderEvidenceEndpoint("pair")).toBe(`${research}/evidence`);
    expect(strategyBuilderEvidenceEndpoint("pair", "ev 1")).toBe(`${research}/evidence/ev%201`);
    expect(strategyBuilderEvidenceEndpoint("pair", "ev-1", "reproduce")).toBe(`${research}/evidence/ev-1/reproduce`);
    expect(() => strategyBuilderResearchEndpoint(" ")).toThrow(/definitionId is required/);
  });

  it("reads the research file and one record", async () => {
    const file = { definitionId: "pair", currentRevision: "rev-1", thesisHistory: [], evidence: [], unreadableRecords: 0 };
    let fetchMock = respond(200, file);
    vi.stubGlobal("fetch", fetchMock);
    await expect(getStrategyBuilderResearch("pair", 30)).resolves.toEqual(file);
    expect(fetchMock.mock.calls[0]?.[0 as never]).toBe(`${research}?maxEvidenceAgeDays=30`);

    fetchMock = respond(200, { evidenceId: "ev-1" });
    vi.stubGlobal("fetch", fetchMock);
    await expect(getStrategyBuilderEvidence("pair", "ev-1")).resolves.toEqual({ evidenceId: "ev-1" });
    expect(fetchMock.mock.calls[0]?.[0 as never]).toBe(`${research}/evidence/ev-1`);
  });

  it("puts the thesis, posts the record request and posts a re-run with no body", async () => {
    let fetchMock = respond(200, { status: "Recorded", thesis: { sequence: 1 } });
    vi.stubGlobal("fetch", fetchMock);
    await expect(saveStrategyBuilderThesis("pair", thesis)).resolves.toMatchObject({ status: "Recorded" });
    expect(sent(fetchMock)).toEqual({ path: `${research}/thesis`, method: "PUT", body: thesis });

    fetchMock = respond(200, { status: "Recorded", evidence: { evidenceId: "ev-1" } });
    vi.stubGlobal("fetch", fetchMock);
    await expect(recordStrategyBuilderEvidence("pair", record)).resolves.toMatchObject({ evidence: { evidenceId: "ev-1" } });
    expect(sent(fetchMock)).toEqual({ path: `${research}/evidence`, method: "POST", body: record });

    fetchMock = respond(200, { status: "Recorded", check: { outcome: "Reproduced" } });
    vi.stubGlobal("fetch", fetchMock);
    await expect(reproduceStrategyBuilderEvidence("pair", "ev-1")).resolves.toMatchObject({ check: { outcome: "Reproduced" } });
    expect(sent(fetchMock)).toEqual({ path: `${research}/evidence/ev-1/reproduce`, method: "POST", body: undefined });
  });

  it("returns, rather than throws, a write the service declined, and rejects other failures", async () => {
    vi.stubGlobal("fetch", respond(409, { status: "RevisionConflict", error: "The saved definition changed.", currentRevision: "rev-2" }));
    await expect(recordStrategyBuilderEvidence("pair", record)).resolves.toEqual({
      status: "RevisionConflict", error: "The saved definition changed.", currentRevision: "rev-2"
    });
    vi.stubGlobal("fetch", respond(400, { status: "Refused", error: "Say what result would mean the idea is wrong." }));
    await expect(saveStrategyBuilderThesis("pair", thesis)).resolves.toMatchObject({ status: "Refused", currentRevision: null });
    vi.stubGlobal("fetch", respond(404, { status: "NotFound", error: "The evidence was not found." }));
    await expect(reproduceStrategyBuilderEvidence("pair", "ev-9")).resolves.toMatchObject({ status: "NotFound" });

    vi.stubGlobal("fetch", respond(403, { error: "Forbidden" }));
    await expect(recordStrategyBuilderEvidence("pair", record)).rejects.toMatchObject({ status: 403 });
    vi.stubGlobal("fetch", respond(400, { error: "The request body is not valid." }));
    await expect(recordStrategyBuilderEvidence("pair", record)).rejects.toMatchObject({ status: 400 });
  });

  it("reads only a declined research write as a refusal", () => {
    const refused = new ApiError({ path: "/x", status: 409, responseBody: JSON.stringify({ status: "LimitReached", error: "Full." }) });
    expect(readStrategyBuilderEvidenceRefusal(refused)).toEqual({ status: "LimitReached", error: "Full.", currentRevision: null });
    expect(readStrategyBuilderEvidenceRefusal(new ApiError({ path: "/x", status: 409, responseBody: JSON.stringify({ status: "Recorded" }) }))).toBeNull();
    expect(readStrategyBuilderEvidenceRefusal(new ApiError({ path: "/x", status: 500, responseBody: JSON.stringify({ status: "Refused" }) }))).toBeNull();
    expect(readStrategyBuilderEvidenceRefusal(new Error("offline"))).toBeNull();
  });

  it("sends a saved definition's runs through the counted routes, and plain runs through the uncounted ones", async () => {
    const fetchMock = respond(200, { validation: { isRunnable: true, diagnostics: [] } });
    vi.stubGlobal("fetch", fetchMock);
    const backtest = { definition, from: "2024-01-01", to: "2024-12-31" };

    await runStrategyBuilderSweep({ backtest, parameters: [], objective: "NetPnl" }, { countFor: "weekly-dip" });
    await runStrategyBuilderBacktest(backtest, { countFor: "weekly-dip" });
    await runStrategyBuilderSweep({ backtest, parameters: [], objective: "NetPnl" }, { countFor: null });
    await runStrategyBuilderBacktest(backtest);
    await getStrategyBuilderTrials("weekly-dip");

    expect((fetchMock.mock.calls as unknown as [RequestInfo | URL][]).map(([url]) => String(url))).toEqual([
      "/api/workstation/strategy/builder/definitions/weekly-dip/research/trials/sweep",
      "/api/workstation/strategy/builder/definitions/weekly-dip/research/trials/backtest",
      STRATEGY_BUILDER_API_ENDPOINTS.sweep,
      STRATEGY_BUILDER_API_ENDPOINTS.runBacktest,
      "/api/workstation/strategy/builder/definitions/weekly-dip/research/trials"
    ]);
    expect(strategyBuilderTrialsEndpoint("a/b", "sweep")).toContain("a%2Fb");
  });

  it("builds the kept-sweep routes from the generated templates and escapes both identifiers", () => {
    expect(STRATEGY_BUILDER_API_ENDPOINTS.sweepExperiments).toBe("/api/workstation/strategy/builder/definitions/{definitionId}/research/sweeps");
    expect(strategyBuilderSweepExperimentsEndpoint("weekly-dip")).toBe("/api/workstation/strategy/builder/definitions/weekly-dip/research/sweeps");
    expect(strategyBuilderSweepExperimentsEndpoint("weekly dip", "20261224090000000-ab12cd34"))
      .toBe("/api/workstation/strategy/builder/definitions/weekly%20dip/research/sweeps/20261224090000000-ab12cd34");
    expect(strategyBuilderSweepExperimentsEndpoint("a/b", "../c")).toBe("/api/workstation/strategy/builder/definitions/a%2Fb/research/sweeps/..%2Fc");
    expect(() => strategyBuilderSweepExperimentsEndpoint("weekly-dip", " ")).toThrow(/experimentId is required/);
    expect(() => strategyBuilderSweepExperimentsEndpoint(" ")).toThrow(/definitionId is required/);
  });

  it("reads the kept sweeps of a definition and one of them with GET", async () => {
    const list = { definitionId: "weekly-dip", experiments: [], unreadable: 1 };
    const fetchMock = respond(200, list);
    vi.stubGlobal("fetch", fetchMock);

    await expect(getStrategyBuilderSweepExperiments("weekly-dip")).resolves.toEqual(list);
    await getStrategyBuilderSweepExperiment("weekly-dip", "20261224090000000-ab12cd34");

    const calls = fetchMock.mock.calls as unknown as [RequestInfo | URL, RequestInit | undefined][];
    expect(calls.map(([url]) => String(url))).toEqual([
      "/api/workstation/strategy/builder/definitions/weekly-dip/research/sweeps",
      "/api/workstation/strategy/builder/definitions/weekly-dip/research/sweeps/20261224090000000-ab12cd34"
    ]);
    expect(calls.every(([, init]) => (init?.method ?? "GET") === "GET")).toBe(true);
  });

  it("rejects with the 404 when a definition has no kept sweeps in the scope", async () => {
    vi.stubGlobal("fetch", respond(404, { error: "The strategy definition was not found." }));

    await expect(getStrategyBuilderSweepExperiments("never-saved")).rejects.toMatchObject({ status: 404 });
    await expect(getStrategyBuilderSweepExperiment("weekly-dip", "20261224090000000-ab12cd34")).rejects.toBeInstanceOf(ApiError);
  });

  it("runs the research uncounted when the saved definition is gone, instead of refusing it", async () => {
    const answers = [
      new Response(JSON.stringify({ error: "The strategy definition was not found." }), { status: 404, headers: { "Content-Type": "application/json" } }),
      new Response(JSON.stringify({ validation: { isRunnable: true, diagnostics: [] }, runs: [] }), { status: 200, headers: { "Content-Type": "application/json" } })
    ];
    const fetchMock = vi.fn(async (_url: RequestInfo | URL, _init?: RequestInit) => answers.shift()!);
    vi.stubGlobal("fetch", fetchMock);

    const response = await runStrategyBuilderSweep({ backtest: { definition, from: "2024-01-01", to: "2024-12-31" }, parameters: [], objective: "NetPnl" }, { countFor: "deleted-elsewhere" });

    expect(response.runs).toEqual([]);
    expect(fetchMock.mock.calls.map(([url]) => String(url))).toEqual([
      "/api/workstation/strategy/builder/definitions/deleted-elsewhere/research/trials/sweep",
      STRATEGY_BUILDER_API_ENDPOINTS.sweep
    ]);
  });

  it("reports a 404 that is not the definition-missing answer instead of dropping the count silently", async () => {
    const fetchMock = respond(404, { error: "Not Found" });
    vi.stubGlobal("fetch", fetchMock);
    await expect(runStrategyBuilderSweep({ backtest: { definition, from: "2024-01-01", to: "2024-12-31" }, parameters: [], objective: "NetPnl" }, { countFor: "weekly-dip" }))
      .rejects.toBeInstanceOf(ApiError);
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it("does not retry a counted run that failed for any other reason", async () => {
    const fetchMock = respond(500, { error: "boom" });
    vi.stubGlobal("fetch", fetchMock);
    await expect(runStrategyBuilderSweep({ backtest: { definition, from: "2024-01-01", to: "2024-12-31" }, parameters: [], objective: "NetPnl" }, { countFor: "weekly-dip" }))
      .rejects.toBeInstanceOf(ApiError);
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });
});
