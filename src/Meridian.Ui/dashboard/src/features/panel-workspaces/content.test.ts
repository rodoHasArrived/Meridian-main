import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PANEL_WORKSPACE_CATALOG } from "./catalog";
import { LOADABLE_PANEL_TYPES, StaleIdentityError, flattenTerms, humanize, loadPanelContent } from "./content";
import type { ContextValues } from "./model";

const bond = { id: "11111111-1111-4111-8111-111111111111", label: "Contoso 2031", symbol: "OUTDATED" };
const account = { id: "22222222-2222-4222-8222-222222222222", label: "Main" };
const definition = {
  securityId: bond.id, displayName: "Contoso 2031", assetClass: "Bond", typeName: "Corporate bond", currency: "USD", status: "Active", version: 3,
  effectiveFrom: "2024-02-01T00:00:00Z", classification: { assetFamily: "Credit" }, commonTerms: { issuerName: "Contoso Ltd" },
  economicTerms: { schemaVersion: 1, couponRate: 4.5, schedule: [{}, {}], callable: false },
  identifiers: [{ kind: "Ticker", value: "OLD", isPrimary: true, validTo: "2024-12-31T00:00:00Z" }, { kind: "Ticker", value: "CTSO", isPrimary: true, validFrom: "2024-12-31T00:00:00Z" }]
};

let responses: [path: string, status: number, body: unknown][];
let requests: string[];

beforeEach(() => {
  responses = [];
  requests = [];
  vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input instanceof Request ? input.url : input);
    requests.push(url);
    const [, status, body] = responses.find(([path]) => url.includes(path)) ?? ["", 500, { error: "Not in this test." }];
    return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
  }));
});
afterEach(() => vi.unstubAllGlobals());

const load = (type: string, values: ContextValues) =>
  loadPanelContent(type, { values, query: "", today: "2026-01-15", signal: new AbortController().signal });

describe("panel content", () => {
  it("covers every panel the registry offers the browser", () => {
    expect([...LOADABLE_PANEL_TYPES].sort()).toEqual(PANEL_WORKSPACE_CATALOG.panels.filter((panel) => panel.hosts.includes("browser")).map((panel) => panel.id).sort());
  });

  it("shows no terms, rather than current terms, for a date before any were recorded", async () => {
    responses = [["terms-as-of", 404, {}], ["economic-definition", 200, definition]];
    const content = await load("contract-terms", { instrument: bond, asOf: "2023-06-30" });
    expect(content.facts ?? []).toEqual([]);
    expect(content.notes.join(" ")).toContain("by then");
    expect(requests).toHaveLength(1);
    expect(decodeURIComponent(requests[0])).toContain("2023-06-30T23:59:59.999Z");
  });

  it("says when the host cannot answer for a date", async () => {
    responses = [["terms-as-of", 501, {}]];
    await expect(load("issuer-profile", { instrument: bond, asOf: "2023-06-30" })).rejects.toThrow("an as-of date cannot be applied");
  });

  it("reads prices for the record's current ticker, not a saved label, and stops at the as-of date", async () => {
    responses = [["economic-definition", 200, definition], ["/bars", 200, {
      symbol: "CTSO", bars: [{ start: "2025-06-30T00:00:00Z", open: 100, high: 103, low: 98, close: 102, volume: 1 }, { start: "2025-07-01T00:00:00Z", open: 900, high: 900, low: 1, close: 900, volume: 1 }], totalBars: 1, filesProcessed: 1, totalFiles: 1, isPartial: false, sources: ["Synthetic"]
    }]];
    const content = await load("price-history", { instrument: bond, asOf: "2025-06-30" });
    expect(requests.at(-1)).toContain("/CTSO/bars");
    expect(requests.at(-1)).toContain("to=2025-06-30");
    expect(content.facts).toContainEqual({ label: "Last bar", value: "2025-06-30" });
    expect(content.facts).toContainEqual({ label: "High", value: "103.00" });
  });

  it("reports a record that is gone as a stale identity", async () => {
    responses = [["economic-definition", 404, {}]];
    await expect(load("contract-terms", { instrument: bond })).rejects.toBeInstanceOf(StaleIdentityError);
  });

  it("leaves out balances recorded after the as-of date", async () => {
    const point = (asOfDate: string, recordedAtUtc: string, cashBalance: number) => ({ accountId: account.id, asOfDate, recordedAtUtc, cashBalance: String(cashBalance), securitiesMarketValue: null, currency: "USD", source: "Synthetic" });
    responses = [["balance-history", 200, {
      accountId: account.id, asOfUtc: "2026-01-15T00:00:00Z", isTruncated: false,
      points: [point("2025-06-29", "2025-06-30T01:00:00Z", 10.5), point("2025-06-30", "2025-07-02T01:00:00Z", 99)]
    }]];
    const content = await load("account-balances", { account, asOf: "2025-06-30" });
    expect(content.table?.rows).toHaveLength(1);
    expect(JSON.stringify(content.table?.rows[0].cells)).toContain("10.50");
  });

  it("uses the comparison source date instead of treating an empty comparison as an empty account", async () => {
    responses = [["portfolio/household", 200, {
      providerId: "all", asOf: "2026-01-15T00:00:00Z", currencyTotals: [], positions: [], warnings: [],
      accounts: [{ fundAccountId: account.id, providerId: "schwab", health: "Stale", syncedAt: "2026-01-14T00:00:00Z",
        comparisonAsOf: "2026-01-10T10:20:00Z", warnings: [] }]
    }]];
    const content = await load("account-positions", { account });
    expect(content.basis).toBe("Read-only comparison of 2026-01-10 10:20 UTC");
    expect(content.table?.empty).toBe("No positions available in this report.");
  });

  it("dates positions by the broker sync, not by when they were read", async () => {
    responses = [["portfolio/household", 200, {
      providerId: "all", asOf: "2026-01-15T00:00:00Z", currencyTotals: [], positions: [], warnings: [],
      accounts: [{ fundAccountId: account.id, providerId: "alpaca", health: "Stale", syncedAt: "2026-01-12T09:30:00Z", warnings: ["One order was skipped."] }]
    }]];
    const content = await load("account-positions", { account });
    expect(content.basis).toBe("Broker sync of 2026-01-12 09:30 UTC");
    expect(content.notes).toEqual(["The Alpaca sync is stale. These positions may be out of date.", "One order was skipped."]);
    expect(requests[0]).not.toContain("provider=");
  });

  it("uses the ticker that was in force on the last day shown", async () => {
    responses = [["economic-definition", 200, definition], ["/bars", 200, { symbol: "OLD", bars: [], totalBars: 0, filesProcessed: 0, totalFiles: 0, isPartial: false, sources: [] }]];
    await load("price-history", { instrument: bond, asOf: "2024-06-30" });
    expect(requests.at(-1)).toContain("/OLD/bars");
  });

  it("drops the oldest prices, never the latest, from a very long range", async () => {
    responses = [["economic-definition", 200, definition], ["/bars", 200, { symbol: "CTSO", bars: [], totalBars: 0, filesProcessed: 0, totalFiles: 0, isPartial: false, sources: [] }]];
    const content = await load("price-history", { instrument: bond, dateRange: { from: "1990-01-01", to: "2025-06-30" } });
    expect(requests.at(-1)).toContain("to=2025-06-30");
    expect(content.notes.join(" ")).toContain("are left out");
  });

  it("does not turn a refusal into an empty panel", async () => {
    responses = [["/api/risk/rules", 403, { error: "No." }]];
    await expect(load("risk-controls", {})).rejects.toMatchObject({ status: 403 });
  });

  it("names every recorded term and counts lists instead of dropping them", () => {
    expect(flattenTerms(definition.economicTerms)).toEqual([
      { label: "Coupon rate", value: "4.5" }, { label: "Schedule", value: "2 entries" }, { label: "Callable", value: "No" }
    ]);
    expect(humanize("ISINCode")).toBe("ISIN code");
  });
});
