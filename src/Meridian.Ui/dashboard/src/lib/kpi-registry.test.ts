// @vitest-environment node
import { describe, expect, it } from "vitest";
import { KPI_DEFINITIONS, KPI_REGISTRY, kpiAttributes, parseKpiMoney, resolveKpi, workspaceKpiIds, type KpiReadModels } from "@/lib/kpi-registry";
import type { FinancialRecordExplorerDto, PortfolioWorkspaceResponse, TradingPosition } from "@/types";

function portfolio(positions: Partial<TradingPosition>[], metrics: PortfolioWorkspaceResponse["metrics"] = []): PortfolioWorkspaceResponse {
  return {
    positions: positions.map<TradingPosition>((position, index) => ({
      symbol: `SYMBOL-${index}`, side: "Long", quantity: "1", averagePrice: "1", markPrice: "1", dayPnl: "$0", unrealizedPnl: "$0", exposure: "$1", ...position
    })), metrics,
    brokerage: { account: "PAPER-1", provider: "Example", environment: "paper", connection: "Connected", lastHeartbeat: "now", orderIngress: "healthy", fillFeed: "healthy", notes: "" },
    risk: { state: "Healthy", summary: "Synthetic test portfolio", netExposure: "$0", grossExposure: "$0", var95: "$0", maxDrawdown: "0%", buyingPowerUsed: "0%", activeGuardrails: [] }, cashFlow: null, runs: []
  };
}

function amount(exactValue: string, currency: string | null = "USD", unrealized = false): PortfolioWorkspaceResponse["metrics"][number] {
  return {
    id: unrealized ? "portfolio-unrealized-pnl" : "portfolio-total-exposure",
    label: "Retained amount", value: "$1.25M", tone: "default", delta: "",
    financialValue: { exactValue, currency, availability: "Complete", basis: unrealized ? "MarkedPnl" : "GrossMarketValue" }
  };
}

function retained(overrides: Partial<FinancialRecordExplorerDto> = {}): FinancialRecordExplorerDto {
  return {
    explorerId: "portfolio", isBlocked: false, blockedReason: "", scopeItems: [{ label: "Run ID", value: "run-42", tone: "Default" }],
    summaryItems: [{ label: "Market value", value: "$25,587", detail: "Retained run", tone: "Default" }, { label: "Positions", value: "3", detail: "Retained records", tone: "Default" }], ...overrides
  } as FinancialRecordExplorerDto;
}

describe("KPI registry ownership and financial meaning", () => {
  it("resolves the same live count independently of the system overview's conflicting count", () => {
    const models = { portfolio: portfolio([{}, {}]), overview: { openPositions: 5 } } as KpiReadModels;
    expect(resolveKpi("portfolio.open-positions", models)).toMatchObject({ value: "2", status: "available" });
    expect(KPI_REGISTRY["portfolio.open-positions"].owner).toBe("portfolio");
  });

  it("does not fall back to Trading or overview when Portfolio fails", () => {
    const models = { portfolio: null, trading: { positions: [{}] }, overview: { openPositions: 5 } } as KpiReadModels;
    expect(resolveKpi("portfolio.open-positions", models)).toMatchObject({ value: "Unavailable", status: "unavailable" });
    expect(resolveKpi("portfolio.total-exposure", models).status).toBe("unavailable");
  });

  it("withholds an active-run count the host never reported but keeps a counted zero", () => {
    const resolve = (activeRuns: number | null) =>
      resolveKpi("system.active-runs", { overview: { activeRuns } } as KpiReadModels);
    expect(resolve(null)).toMatchObject({ value: "Unavailable", status: "unavailable", delta: "The host does not report this count" });
    expect(resolve(0)).toMatchObject({ value: "0", status: "available" });
  });

  it("distinguishes a verified empty live model from an unavailable book", () => {
    const empty = amount("0.00");
    empty.financialValue = { ...empty.financialValue!, coveredCount: 0, totalCount: 0 };
    const models = { portfolio: portfolio([], [empty]) };
    expect(resolveKpi("portfolio.open-positions", models).value).toBe("0");
    expect(resolveKpi("portfolio.total-exposure", models)).toMatchObject({ value: "No positions", status: "available" });
    expect(resolveKpi("portfolio.total-exposure", {})).toMatchObject({ value: "Unavailable", status: "unavailable" });
    const denied = portfolio([], [{ ...empty, id: "portfolio-open-positions", financialValue: { availability: "Unavailable", basis: "PositionCount" } }]);
    expect(resolveKpi("portfolio.open-positions", { portfolio: denied }).status).toBe("unavailable");
  });

  it("says No positions only for a confirmed empty book, never for an unknown count or for cash", () => {
    const zero = (id: string, basis: string, totalCount: number | undefined, currency: string | null = null) => ({
      id, label: "Amount", value: "0", delta: "", tone: "default" as const,
      financialValue: { exactValue: "0", currency, availability: "Complete" as const, basis, coveredCount: totalCount, totalCount }
    });
    const read = (id: "portfolio.total-exposure" | "portfolio.unrealized-pnl" | "portfolio.cash", metric: PortfolioWorkspaceResponse["metrics"][number]) =>
      resolveKpi(id, { portfolio: portfolio([], [metric]) }).value;
    expect(read("portfolio.total-exposure", zero("portfolio-total-exposure", "GrossMarketValue", 0))).toBe("No positions");
    expect(read("portfolio.unrealized-pnl", zero("portfolio-unrealized-pnl", "MarkedPnl", 0))).toBe("No positions");
    expect(read("portfolio.total-exposure", zero("portfolio-total-exposure", "GrossMarketValue", undefined))).toBe("0 · Currency unavailable");
    expect(read("portfolio.total-exposure", zero("portfolio-total-exposure", "GrossMarketValue", 2))).toBe("0 · Currency unavailable");
    expect(read("portfolio.cash", zero("portfolio-cash", "Cash", undefined))).toBe("0 · Currency unavailable");

    const net = (currency: string | null, exactValue = "0") => {
      const metric = zero("trading-net-pnl", "RealizedPlusUnrealizedPnl", 0, currency);
      metric.financialValue.exactValue = exactValue;
      return resolveKpi("trading.net-pnl", { trading: { metrics: [metric] } } as unknown as KpiReadModels).value;
    };
    expect(net(null)).toBe("No positions");
    expect(net("USD")).toBe("$0.00");
    expect(net("USD", "12.5")).toBe("+$12.50");
  });

  it("does not recalculate gross exposure from abbreviated values or a filtered table", () => {
    const models = { portfolio: portfolio([{ exposure: "$1.25M" }, { side: "Short", exposure: "-$25K" }], [amount("1275000.00")]) };
    const before = resolveKpi("portfolio.total-exposure", models);
    expect(before).toMatchObject({ value: "$1,275,000.00", currency: "USD" });
    expect(JSON.parse(before.canonicalValue).value).toBe("1275000.00");
    models.portfolio.positions.pop();
    expect(resolveKpi("portfolio.total-exposure", models)).toEqual(before);
  });

  it("retains exact large and fractional monetary inputs, including observations above Number.MAX_SAFE_INTEGER", () => {
    const models = { portfolio: portfolio([{}], [amount("9007199254740993.0003")]) };
    expect(resolveKpi("portfolio.total-exposure", models).value).toBe("$9,007,199,254,740,993.0003");
  });

  it("preserves signed unrealized P&L and normalizes negative zero", () => {
    const models = { portfolio: portfolio([{}], [amount("-10.20", "USD", true)]) };
    expect(resolveKpi("portfolio.unrealized-pnl", models)).toMatchObject({ value: "-$10.20", tone: "danger" });
    expect(resolveKpi("portfolio.unrealized-pnl", { portfolio: portfolio([{}], [amount("-0.00", "USD", true)]) }).value).toBe("$0.00");
  });

  it("retains source coverage and time for stale partial values and removes the amount outside its scope", () => {
    const metric = amount("90");
    metric.financialValue = { ...metric.financialValue!, availability: "Stale", coveredCount: 1, totalCount: 2, observedAtUtc: "2026-06-01T20:00:00Z" };
    const model = { portfolio: portfolio([{}, {}], [metric]) };
    expect(resolveKpi("portfolio.total-exposure", model)).toMatchObject({
      value: "$90.00", freshness: "stale", delta: "1 of 2 holdings valued · Stale · observed 2026-06-01T20:00:00Z"
    });
    const denied = resolveKpi("portfolio.total-exposure", model, { account: "other" });
    expect(denied.status).toBe("unavailable");
    expect(denied.financialValue).toBeNull();
    expect(JSON.parse(denied.canonicalValue).value).toBeNull();
  });

  it.each(["7159", "Unavailable", "$1,23", "$1.2.3", "NaN", "USD $20", "($-20)", "-USD -20"])("does not invent denomination or accept invalid amount %s", (value) => {
    expect(parseKpiMoney(value)).toBeNull();
  });

  it("rejects partial sums when one holding lacks a value or currency", () => {
    const result = resolveKpi("portfolio.total-exposure", { portfolio: portfolio([{ exposure: "$7,159" }, { exposure: "500" }]) });
    expect(result).toMatchObject({ value: "Unavailable", status: "unavailable", currency: null });
    expect(result.delta).toContain("Exact portfolio value unavailable");
  });

  it("refuses to infer an aggregate from currency labels, including a single legacy currency", () => {
    for (const second of ["EUR 100", "$100"]) {
      const model = portfolio([{ exposure: "$100" }, { exposure: second }]);
      expect(resolveKpi("portfolio.total-exposure", { portfolio: model }).status).toBe("unavailable");
    }
  });

  it("honors supplied currencies, flags missing currency and rejects ambiguous or mismatched metrics", () => {
    const cad = amount("125", "CAD");
    const read = (...metrics: PortfolioWorkspaceResponse["metrics"]) =>
      resolveKpi("portfolio.total-exposure", { portfolio: portfolio([{ exposure: "$0" }], metrics) });
    expect(read(cad)).toMatchObject({ value: "125.00 CAD", currency: "CAD" });
    expect(read(amount("10", null)).value).toBe("10 · Currency unavailable");
    expect(read(cad, amount("90")).status).toBe("unavailable");
    expect(read({ ...cad, financialValue: { ...cad.financialValue!, basis: "NetMarketValue" } }).status).toBe("unavailable");
  });

  it("never uses another monetary headline to fill absent portfolio cash", () => {
    const model = portfolio([], [{ id: "portfolio-value", label: "Portfolio value", value: "$300", delta: "", tone: "default" }]);
    expect(resolveKpi("portfolio.cash", { portfolio: model }).status).toBe("unavailable");
  });

  it("keeps retained market value separate from live exposure with the actual retained run", () => {
    const models = { portfolio: portfolio([{ exposure: "$37,699" }], [amount("37699")]), portfolioExplorer: retained() };
    expect(resolveKpi("portfolio.total-exposure", models).value).toBe("$37,699.00");
    const result = resolveKpi("portfolio.retained-market-value", models);
    expect(result).toMatchObject({ value: "$25,587", label: "Market value" });
    expect(JSON.parse(result.scope)).toMatchObject({ source: "retained-records", run: "run-42", account: null });
    expect(resolveKpi("portfolio.retained-records", models).value).toBe("3");
  });

  it("withholds blocked, absent or ambiguously supplied retained summaries", () => {
    expect(resolveKpi("portfolio.retained-market-value", { portfolioExplorer: retained({ isBlocked: true, blockedReason: "Not available" }) }).status).toBe("unavailable");
    expect(resolveKpi("portfolio.retained-market-value", { portfolioExplorer: retained({ summaryItems: [] }) }).status).toBe("unavailable");
    const model = retained();
    model.summaryItems.push(model.summaryItems[0]);
    expect(resolveKpi("portfolio.retained-market-value", { portfolioExplorer: model }).status).toBe("unavailable");
    expect(resolveKpi("portfolio.retained-market-value", { portfolioExplorer: retained({ scopeItems: [{ label: "Run", value: "run-1", tone: "Default" }, { label: "Run ID", value: "run-2", tone: "Default" }] }) }).status).toBe("unavailable");
  });

  it("cannot relabel aggregate holdings as filtered by an unapplied account or run", () => {
    const models = { portfolio: portfolio([{}]) };
    expect(JSON.parse(resolveKpi("portfolio.open-positions", models).scope)).toEqual({ account: "all", source: "live-holdings" });
    expect(resolveKpi("portfolio.open-positions", models, { account: "PAPER-2" }).status).toBe("unavailable");
    expect(resolveKpi("portfolio.open-positions", models, { run: "run-42" }).status).toBe("unavailable");
  });

  it("binds portfolio figures to the loaded account and masks its visible reference", () => {
    const account = "d60d538d-49bf-4412-b910-fc04a8794321";
    const models = { portfolio: { ...portfolio([{}], [amount("100")]), fundAccountId: account } };
    const exact = resolveKpi("portfolio.total-exposure", models, { account });
    expect(exact).toMatchObject({ value: "$100.00", population: "Live holdings · account …4321" });
    expect(resolveKpi("portfolio.cash", models).population).toBe(exact.population);
    expect(resolveKpi("portfolio.open-positions", models, { account: "all" }).status).toBe("unavailable");
  });

  it("uses the same exact Trading and Portfolio evidence even if the old display suggests USD", () => {
    const cash = { ...amount("1250000", "EUR"), id: "trading-cash" };
    cash.financialValue!.basis = "Cash";
    const model = { trading: { metrics: [cash] } } as KpiReadModels;
    expect(resolveKpi("trading.cash", model)).toMatchObject({ value: "1,250,000.00 EUR", currency: "EUR" });
    cash.financialValue!.currency = null;
    expect(resolveKpi("trading.cash", model)).toMatchObject({ value: "1,250,000 · Currency unavailable", currency: null });
    cash.financialValue!.basis = "BookValue";
    expect(resolveKpi("trading.cash", model).status).toBe("unavailable");
  });

  it("selects only registered IDs and never shows a legacy total-runs card the server does not send", () => {
    expect(workspaceKpiIds("strategy", [{ id: "runs" }, { id: "active-runs" }, { id: "queued" }, { id: "unknown" }])).toEqual(["strategy.active-runs", "strategy.queued"]);
    expect(workspaceKpiIds("data", [{ id: "providers" }, { id: "providers-healthy" }, { id: "kernel-critical-jumps" }])).toEqual(["data.providers-healthy", "data.kernel-critical-jumps"]);
  });

  it("retains compact replacement cost as a rounded USD display, not an exact decimal", () => {
    const models = { data: { metrics: [{ id: "data-replacement-cost", label: "Est. Replacement Cost", value: "$1.2M", delta: "42 GB local", tone: "success" }] } } as KpiReadModels;
    expect(resolveKpi("data.replacement-cost", models)).toMatchObject({ value: "$1.2M", currency: "USD", status: "available" });
    expect(JSON.parse(resolveKpi("data.replacement-cost", models).canonicalValue).value).toBe("$1.2M");
    expect(KPI_REGISTRY["data.replacement-cost"].currencyRule).toContain("rounded");
  });

  it("fails closed for malformed owner position lists", () => {
    const models = { portfolio: {} } as KpiReadModels;
    expect(resolveKpi("portfolio.open-positions", models).status).toBe("unavailable");
    expect(resolveKpi("portfolio.total-exposure", models).status).toBe("unavailable");
  });

  it("carries the producer's open-break history only when it ends on the count shown", () => {
    const history = [{ date: "2026-11-16", value: 3 }, { date: "2026-11-17", value: 2 }];
    const models = (openBreaks: number) => ({
      accounting: { workspace: { openBreaks }, breakQueue: [], metrics: [{ id: "open-breaks", value: String(openBreaks), label: "Open breaks", tone: "warning", delta: "", history, historyBasis: "Rebuilt from break times." }] }
    }) as unknown as KpiReadModels;
    expect(resolveKpi("accounting.open-breaks", models(2))).toMatchObject({ value: "2", history, historyBasis: "Rebuilt from break times." });
    // A count from a source the series does not end on gets no sparkline rather than a contradicting one.
    expect(resolveKpi("accounting.open-breaks", models(5)).history).toBeUndefined();
  });

  it("carries the timing-drift history with the producer's own figure", () => {
    const history = [{ date: "2026-11-15", value: null }, { date: "2026-11-16", value: 0 }, { date: "2026-11-17", value: 1 }];
    const models = {
      accounting: { metrics: [{ id: "timing-drift", value: "1", label: "Timing Drift", tone: "warning", delta: "0%", history, historyBasis: "Rebuilt from reconciliation history." }] }
    } as unknown as KpiReadModels;
    // The figure is the producer's metric itself, and the producer ends the series on that figure.
    expect(resolveKpi("accounting.timing-drift", models)).toMatchObject({ value: "1", history, historyBasis: "Rebuilt from reconciliation history." });
  });

  it("uses shared cross-screen definitions for providers, open orders and open breaks", () => {
    const models = {
      crossScreenCounts: { asOf: "2026-11-14T12:00:00Z", providers: { healthy: 3, total: 4, definition: "Healthy status" }, openOrders: { count: 7, definition: "Open order manager rows" }, openBreaks: { count: 2, definition: "Unresolved breaks" } },
      overview: { providersOnline: 9, providersTotal: 9 }, trading: { openOrders: [{ orderId: "order-1" }], fills: [] }, data: { providers: [{ status: "Healthy" }] },
      accounting: { workspace: { openBreaks: 10 }, breakQueue: [], metrics: [{ id: "breaks", value: "10", label: "Open breaks", tone: "warning", delta: "2 new since your last visit" }] }
    } as unknown as KpiReadModels;
    expect(resolveKpi("system.providers-online", models).value).toBe("3 of 4 providers");
    // Data shows the same shared figure as Today and Settings, with the same population.
    expect(resolveKpi("data.providers-healthy", models).value).toBe("3 of 4 providers");
    expect(resolveKpi("data.providers-healthy", models).population).toBe(resolveKpi("system.providers-online", models).population);
    // Without the shared count (no provider permission), the loaded rows are counted and say so.
    const withheld = { ...models, crossScreenCounts: { ...models.crossScreenCounts, providers: null } } as unknown as KpiReadModels;
    expect(resolveKpi("data.providers-healthy", withheld)).toMatchObject({ value: "1 of 1 provider", population: "Providers visible to you" });
    expect(resolveKpi("trading.open-orders", models).value).toBe("1");
    const missingOrders = { ...models.trading!, ordersAvailable: false, openOrders: [] };
    expect(resolveKpi("trading.open-orders", { trading: missingOrders }).status).toBe("unavailable");
    expect(resolveKpi("trading.open-orders", { ...models, trading: missingOrders }).value).toBe("7");
    expect(resolveKpi("trading.open-orders", { trading: { ...missingOrders, ordersAvailable: true } }).value).toBe("0");
    expect(resolveKpi("accounting.open-breaks", models)).toMatchObject({ value: "10", delta: "2 new since your last visit" });
  });

  it("preserves the owning metric's trust and number-passport fields", () => {
    const metric = { id: "trading-net-pnl", value: "$100", label: "Net P&L", tone: "success", delta: "+2%", baseline: "vs prior session", provenance: { source: "Trading workspace", asOf: "2026-11-14T12:00:00Z", scope: "Account A" }, freshness: "stale", comparisonPeriod: "prior session", basis: "net", asOf: "2026-11-14T12:00:00Z", source: "OMS", numberPassport: { schemaVersion: 1, subjectType: "portfolio", subjectId: "account-A", scope: null } } as const;
    const result = resolveKpi("trading.net-pnl", { trading: { metrics: [metric] } as unknown as KpiReadModels["trading"] });
    expect(result).toMatchObject({ baseline: metric.baseline, provenance: metric.provenance, freshness: "stale", comparisonPeriod: metric.comparisonPeriod, basis: metric.basis, asOf: metric.asOf, source: metric.source, numberPassport: metric.numberPassport });
  });

  it("publishes canonical observations from the exact rendered resolution", () => {
    const result = resolveKpi("portfolio.total-exposure", { portfolio: portfolio([{ exposure: "$37,699" }], [amount("37699")]) });
    expect(kpiAttributes(result)).toEqual({ "data-kpi-id": result.id, "data-kpi-scope": result.scope, "data-kpi-value": result.canonicalValue, "data-kpi-display": "$37,699.00", "data-kpi-population": "Live holdings · all accounts" });
    expect(Object.values(KPI_REGISTRY).every((definition) => definition.owner && definition.computation && definition.scopeDimensions.length && definition.currencyRule)).toBe(true);
    // Every registered figure states what it counts; none is left to the page.
    expect(Object.keys(KPI_DEFINITIONS).sort()).toEqual(Object.keys(KPI_REGISTRY).sort());
    expect(Object.values(KPI_DEFINITIONS).every((definition) => definition.population.trim().length > 0)).toBe(true);
  });
});
