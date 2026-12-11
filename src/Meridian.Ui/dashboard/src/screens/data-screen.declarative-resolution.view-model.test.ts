import { describe, expect, it } from "vitest";
import {
  buildDeclarativeCatalogModel,
  buildSourceResolutionModel,
  buildSourceResolutionQuery,
  DEFAULT_SOURCE_RESOLUTION_FORM,
  findingLabel,
  parsePinnedSources
} from "./data-screen.declarative-resolution.view-model";
import { buildDeclarativeResolvePath, type DeclarativeConnectorCatalog, type DeclarativeSourceResolutionResponse } from "@/lib/api/declarative-connectors.api";

function catalog(overrides: Partial<DeclarativeConnectorCatalog> = {}): DeclarativeConnectorCatalog {
  return {
    instances: [
      {
        instanceId: "eod-b", connectorId: "eod", displayName: "EOD backup", connectorVersion: "1.2.0",
        definitionRevision: "d2", instanceRevision: "i2", environment: "production", baseHost: "api.example.test",
        priceBasis: "splitAdjusted", currency: "USD", markets: ["US"], priority: 20, authenticationType: "apiKey",
        secretReference: "EOD_API_KEY", secretSource: "environment", revisionRetained: true
      },
      {
        instanceId: "eod-a", connectorId: "eod", displayName: "EOD primary", connectorVersion: "1.2.0",
        definitionRevision: "d1", instanceRevision: "i1", environment: "production", baseHost: "api.example.test",
        priceBasis: "raw", currency: "USD", markets: [], priority: 10, authenticationType: "none",
        secretReference: null, secretSource: null, revisionRetained: false
      }
    ],
    disabledInstanceIds: ["EOD-B", "legacy"],
    failures: [{ instanceId: "broken", definitionPath: "connectors/broken.json", diagnostics: [
      { path: "$.request.url", code: "private-network", message: "Private hosts are refused." },
      { path: "$.response", code: "required", message: "Response mapping is required." }
    ] }],
    retainedOnlyInstanceIds: ["old-eod"],
    evidenceRetained: true,
    ...overrides
  };
}

function decision(overrides: Partial<DeclarativeSourceResolutionResponse["decision"]> = {}): DeclarativeSourceResolutionResponse {
  return {
    scope: "declarative-instances",
    decision: {
      requirement: { symbol: "AAPL", from: "2020-01-01", to: "2020-12-31", priceBasis: "splitAdjusted", currency: "USD", use: "backtest", market: "US", pinnedSources: null },
      status: "resolved",
      eligibleInOrder: ["eod-b", "eod-a"],
      evaluations: [
        // Deliberately out of order: the view model must follow eligibleInOrder, not array order.
        { sourceId: "eod-a", kind: "declarative", eligible: true, rank: 2, instrument: null,
          findings: [{ code: "instrument-pass-through", detail: "Symbol is sent unchanged.", blocking: false }] },
        { sourceId: "eod-b", kind: "declarative", eligible: true, rank: 1,
          instrument: { canonicalSymbol: "AAPL", status: "partially-mapped", segments: [{ providerSymbol: "AAPL.US", from: "2020-03-01", to: null }], unresolved: [{ from: "2020-01-01", to: "2020-02-29" }] },
          findings: [{ code: "instrument-partially-mapped", detail: "January and February are unmapped.", blocking: false }] },
        { sourceId: "fx-feed", kind: "declarative", eligible: false, rank: null, instrument: null,
          findings: [
            { code: "currency-mismatch", detail: "Declares EUR; USD required.", blocking: true },
            { code: "price-basis-undeclared", detail: "No basis declared.", blocking: false },
            { code: "use-not-entitled", detail: "Not entitled for backtest.", blocking: true }
          ] }
      ],
      ...overrides
    }
  };
}

describe("buildDeclarativeCatalogModel", () => {
  it("orders instances by priority, marks disabled ones and counts each catalog bucket", () => {
    const model = buildDeclarativeCatalogModel(catalog());
    expect(model.rows.map((row) => row.instanceId)).toEqual(["eod-a", "eod-b"]);
    expect(model.rows[1]).toMatchObject({ state: "disabled", stateLabel: "Disabled", severity: "review", priceBasisText: "Split adjusted", marketsText: "US" });
    expect(model.rows[0]).toMatchObject({ state: "registered", marketsText: "Undeclared", credentialText: "No credential" });
    expect(model.counts).toEqual({ registered: 1, disabled: 2, rejected: 1, retainedOnly: 1 });
    expect(model.disabledOnlyIds).toEqual(["legacy"]);
    expect(model.retainedOnlyIds).toEqual(["old-eod"]);
    expect(model.summaryText).toBe("1 registered · 2 disabled · 1 rejected · 1 retained only");
  });

  it("flattens rejected definitions into one diagnostic row per finding", () => {
    const model = buildDeclarativeCatalogModel(catalog());
    expect(model.diagnostics.map((row) => [row.instanceId, row.code])).toEqual([["broken", "private-network"], ["broken", "required"]]);
    expect(model.rejectedInstanceIds).toEqual(["broken"]);
  });

  it("describes credentials by secret name and source only", () => {
    const model = buildDeclarativeCatalogModel(catalog());
    expect(model.rows[1].credentialText).toBe("apiKey · secret name EOD_API_KEY · supply via environment");
  });

  it("reports an empty catalog explicitly", () => {
    const model = buildDeclarativeCatalogModel({ instances: [], disabledInstanceIds: [], failures: [], retainedOnlyInstanceIds: [], evidenceRetained: false });
    expect(model.isEmpty).toBe(true);
    expect(model.evidenceText).toMatch(/not retained/);
  });
});

describe("buildSourceResolutionQuery", () => {
  it("requires a symbol and validates dates and currency like the server", () => {
    expect(buildSourceResolutionQuery(DEFAULT_SOURCE_RESOLUTION_FORM)).toEqual({ kind: "invalid", errors: ["Enter a symbol."] });
    const invalid = buildSourceResolutionQuery({ ...DEFAULT_SOURCE_RESOLUTION_FORM, symbol: "AAPL", from: "2021-01-02", to: "2021-01-01", currency: "US" });
    expect(invalid.kind).toBe("invalid");
    if (invalid.kind === "invalid") expect(invalid.errors).toEqual(["From must not be after To.", "Currency must be a three-letter ISO 4217 code."]);
  });

  it("omits blank optional values, upper-cases currency and de-duplicates pins in order", () => {
    const built = buildSourceResolutionQuery({ ...DEFAULT_SOURCE_RESOLUTION_FORM, symbol: " AAPL ", currency: "usd", use: "valuation", pinned: "eod-b, eod-a EOD-B" });
    expect(built).toEqual({ kind: "valid", query: { symbol: "AAPL", currency: "USD", use: "valuation", pin: ["eod-b", "eod-a"] } });
    expect(parsePinnedSources("  ")).toEqual([]);
  });

  it("encodes the resolve route with comma-separated pins", () => {
    expect(buildDeclarativeResolvePath({ symbol: "BRK.B", from: "2020-01-01", use: "research", pin: ["a", "b"] }))
      .toBe("/api/providers/declarative-connectors/resolve?symbol=BRK.B&from=2020-01-01&use=research&pin=a%2Cb");
  });
});

describe("buildSourceResolutionModel", () => {
  it("orders eligible sources by eligibleInOrder and assigns ranks from that order", () => {
    const model = buildSourceResolutionModel(decision());
    expect(model.status).toBe("resolved");
    expect(model.eligible.map((source) => [source.sourceId, source.rankText])).toEqual([["eod-b", "#1"], ["eod-a", "#2"]]);
    expect(model.headline).toBe("2 sources may serve AAPL");
  });

  it("separates blocking findings from non-blocking notes with operator labels", () => {
    const model = buildSourceResolutionModel(decision());
    const excluded = model.excluded[0];
    expect(excluded).toMatchObject({ sourceId: "fx-feed", eligible: false, rankText: "Excluded", severity: "blocked" });
    expect(excluded.blocking.map((finding) => [finding.code, finding.label])).toEqual([
      ["currency-mismatch", "Currency mismatch"],
      ["use-not-entitled", "Use not entitled"]
    ]);
    expect(excluded.notes.map((finding) => finding.code)).toEqual(["price-basis-undeclared"]);
    expect(model.eligible[1].notes[0].label).toBe("Instrument passed through");
  });

  it("maps instrument segments and unresolved ranges", () => {
    const instrument = buildSourceResolutionModel(decision()).eligible[0].instrument;
    expect(instrument).toMatchObject({ statusLabel: "Partially mapped", severity: "review" });
    expect(instrument?.segments.map((segment) => [segment.providerSymbol, segment.rangeText])).toEqual([["AAPL.US", "2020-03-01 to open end"]]);
    expect(instrument?.unresolved.map((gap) => gap.rangeText)).toEqual(["2020-01-01 to 2020-02-29"]);
  });

  it("presents unavailable as an explicit blocked state, keeping every exclusion reason", () => {
    const model = buildSourceResolutionModel(decision({
      status: "unavailable",
      eligibleInOrder: [],
      evaluations: [{ sourceId: "fx-feed", kind: "declarative", eligible: false, rank: null, instrument: null,
        findings: [{ code: "market-not-covered", detail: "Declares EU only.", blocking: true }] }]
    }));
    expect(model).toMatchObject({ status: "unavailable", severity: "blocked", headline: "Unavailable: no declarative source may serve AAPL" });
    expect(model.eligible).toEqual([]);
    expect(model.excluded[0].blocking[0].label).toBe("Market not covered");
    expect(model.detail).toMatch(/fail rather than fall back/);
  });

  it("never reports resolved when the server lists no eligible source", () => {
    const model = buildSourceResolutionModel(decision({ status: "resolved", eligibleInOrder: [], evaluations: [] }));
    expect(model.status).toBe("unavailable");
    expect(model.detail).toMatch(/No declarative connector instance is configured/);
  });

  it("echoes the evaluated requirement, tolerating numeric enum values", () => {
    const response = decision();
    response.decision.requirement = { ...response.decision.requirement, use: 1, pinnedSources: ["eod-b"] };
    const facts = Object.fromEntries(buildSourceResolutionModel(response).requirementFacts.map((fact) => [fact.label, fact.value]));
    expect(facts).toMatchObject({ Symbol: "AAPL", Sessions: "2020-01-01 to 2020-12-31", "Price basis": "Split adjusted", Use: "Backtest", "Pinned sources": "eod-b" });
  });

  it("falls back to the raw code for unknown findings", () => {
    expect(findingLabel("future-code")).toBe("future-code");
  });
});
