import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  STRATEGY_BUILDER_API_ENDPOINTS,
  strategyBuilderDefinitionEndpoint,
  strategyBuilderDividendsEndpoint,
  strategyBuilderRunEndpoint,
  strategyBuilderSavedScanEndpoint,
  strategyBuilderSavedScanRunEndpoint,
  strategyBuilderScanSymbolsEndpoint
} from "@/lib/workstation-endpoints";
import type { StrategyDefinition } from "@/types";
import {
  deleteStrategyBuilderDefinition,
  deleteStrategyBuilderDividends,
  deleteStrategyBuilderRun,
  deleteStrategyBuilderSavedScan,
  getStrategyBuilderDividendHistory,
  getStrategyBuilderDividends,
  getStrategyBuilderRun,
  getStrategyBuilderRuns,
  getStrategyBuilderSavedScans,
  getStrategyBuilderScanSymbols,
  importStrategyBuilderDividends,
  runStrategyBuilderPairStatistics,
  runStrategyBuilderSavedScan,
  runStrategyBuilderSignalScan,
  runStrategyBuilderUniverseScan,
  saveStrategyBuilderRun,
  saveStrategyBuilderScan,
  readStrategyBuilderBacktestRefusal,
  readStrategyBuilderDividendImportRefusal,
  readStrategyBuilderSaveConflict,
  runStrategyBuilderBacktest,
  runStrategyBuilderCostSensitivity,
  runStrategyBuilderSweep,
  runStrategyBuilderWalkForward,
  saveStrategyBuilderDefinition,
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

  it("posts a cost sensitivity study with its slippage levels", async () => {
    const request = { backtest, slippageBasisPoints: [0, 5, 10] };
    const fetchMock = respond(200, { validation, runs: [], breakevenSlippageBasisPoints: 7.5, warnings: [] });
    vi.stubGlobal("fetch", fetchMock);
    const result = await runStrategyBuilderCostSensitivity(request);
    expect(result.breakevenSlippageBasisPoints).toBe(7.5);
    expect(sent(fetchMock)).toEqual({ path: STRATEGY_BUILDER_API_ENDPOINTS.costSensitivity, method: "POST", body: request });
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

  it("builds the scan, saved-run and saved-scan routes from the generated templates", () => {
    expect(STRATEGY_BUILDER_API_ENDPOINTS.scanUniverse).toBe("/api/workstation/strategy/builder/scan/universe");
    expect(STRATEGY_BUILDER_API_ENDPOINTS.scanSignals).toBe("/api/workstation/strategy/builder/scan/signals");
    expect(STRATEGY_BUILDER_API_ENDPOINTS.scanPairs).toBe("/api/workstation/strategy/builder/scan/pairs");
    expect(strategyBuilderScanSymbolsEndpoint("2024-01-02", "2024-12-31"))
      .toBe("/api/workstation/strategy/builder/scan/symbols?from=2024-01-02&to=2024-12-31");
    expect(strategyBuilderRunEndpoint("0a1b2c3d4e5f6a7b")).toBe("/api/workstation/strategy/builder/runs/0a1b2c3d4e5f6a7b");
    expect(strategyBuilderSavedScanEndpoint("ab12")).toBe("/api/workstation/strategy/builder/saved-scans/ab12");
    expect(strategyBuilderSavedScanRunEndpoint("ab12", "2024-06-28")).toBe("/api/workstation/strategy/builder/saved-scans/ab12/run?asOf=2024-06-28");
    expect(strategyBuilderSavedScanRunEndpoint("ab12")).toBe("/api/workstation/strategy/builder/saved-scans/ab12/run");
    expect(() => strategyBuilderRunEndpoint(" ")).toThrow(/runId is required/);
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
});

describe("saved runs", () => {
  const backtest = { definition, from: "2024-01-02", to: "2024-12-31", initialCash: 25000 };
  const call = (mock: ReturnType<typeof respond>) => mock.mock.calls[0] as unknown as [string, RequestInit];

  it("lists runs and reads one", async () => {
    const listMock = respond(200, [{ runId: "ab12", name: "First" }]);
    vi.stubGlobal("fetch", listMock);
    await expect(getStrategyBuilderRuns()).resolves.toHaveLength(1);
    expect(call(listMock)[0]).toBe(STRATEGY_BUILDER_API_ENDPOINTS.runs);

    const oneMock = respond(200, { runId: "ab12", name: "First" });
    vi.stubGlobal("fetch", oneMock);
    await expect(getStrategyBuilderRun("ab12")).resolves.toMatchObject({ runId: "ab12" });
    expect(call(oneMock)[0]).toBe("/api/workstation/strategy/builder/runs/ab12");
    vi.stubGlobal("fetch", respond(404, { error: "The saved run was not found." }));
    await expect(getStrategyBuilderRun("ab12")).rejects.toMatchObject({ status: 404, detail: "The saved run was not found." });
  });

  it("posts the name and the backtest to save, and rejects with the service's reason when it cannot", async () => {
    const fetchMock = respond(200, { runId: "ab12", name: "First" });
    vi.stubGlobal("fetch", fetchMock);
    await expect(saveStrategyBuilderRun({ name: "First", backtest })).resolves.toMatchObject({ runId: "ab12" });
    const [path, init] = call(fetchMock);
    expect(path).toBe(STRATEGY_BUILDER_API_ENDPOINTS.runs);
    expect(init.method).toBe("POST");
    expect(JSON.parse(String(init.body))).toEqual({ name: "First", backtest });

    vi.stubGlobal("fetch", respond(400, { error: "No stored daily bars for AAA." }));
    await expect(saveStrategyBuilderRun({ backtest })).rejects.toMatchObject({ status: 400, detail: "No stored daily bars for AAA." });
    vi.stubGlobal("fetch", respond(409, { error: "At most 200 runs can be kept. Delete some before saving another." }));
    await expect(saveStrategyBuilderRun({ backtest })).rejects.toMatchObject({ status: 409, detail: "At most 200 runs can be kept. Delete some before saving another." });
    vi.stubGlobal("fetch", respond(403, undefined));
    await expect(saveStrategyBuilderRun({ backtest })).rejects.toMatchObject({ status: 403 });
  });

  it("deletes a run", async () => {
    const fetchMock = respond(204, undefined);
    vi.stubGlobal("fetch", fetchMock);
    await expect(deleteStrategyBuilderRun("ab12")).resolves.toBeUndefined();
    const [path, init] = call(fetchMock);
    expect(path).toBe("/api/workstation/strategy/builder/runs/ab12");
    expect(init.method).toBe("DELETE");
    vi.stubGlobal("fetch", respond(403, undefined));
    await expect(deleteStrategyBuilderRun("ab12")).rejects.toMatchObject({ status: 403 });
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
