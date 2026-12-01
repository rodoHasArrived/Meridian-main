import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { STRATEGY_BUILDER_API_ENDPOINTS, strategyBuilderDefinitionEndpoint } from "@/lib/workstation-endpoints";
import type { StrategyDefinition } from "@/types";
import {
  deleteStrategyBuilderDefinition,
  readStrategyBuilderBacktestRefusal,
  readStrategyBuilderSaveConflict,
  runStrategyBuilderBacktest,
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
