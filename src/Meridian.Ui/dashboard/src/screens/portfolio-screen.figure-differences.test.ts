import { describe, expect, it } from "vitest";
import { buildPortfolioFigureDifferenceNote, buildPositionSourceDifferences } from "@/screens/portfolio-screen.figure-differences";
import type { FinancialRecordExplorerDto, MetricSnapshot, TradingPosition } from "@/types";

describe("buildPortfolioFigureDifferenceNote", () => {
  const headerProvenance = { source: "Portfolio workspace", asOf: "2026-06-30T18:05:00Z", scope: "All linked accounts" };
  const headerMetrics: MetricSnapshot[] = [
    { id: "portfolio-open-positions", label: "Open positions", value: "1", delta: "", tone: "default" },
    {
      id: "portfolio-total-exposure", label: "Total exposure", value: "$18,900.00", delta: "", tone: "default",
      financialValue: { exactValue: "18900.00", currency: "USD", availability: "Complete", basis: "GrossExposure" }
    },
    {
      id: "portfolio-unrealized-pnl", label: "Unrealized P&L", value: "+$90.00", delta: "", tone: "success",
      financialValue: { exactValue: "90", currency: "USD", availability: "Complete", basis: "UnrealizedPnl" }
    }
  ];

  function explorer(overrides: Partial<FinancialRecordExplorerDto> = {}): FinancialRecordExplorerDto {
    return {
      explorerId: "portfolio",
      title: "Portfolio Explorer",
      description: "Explore retained account and aggregate position records.",
      sourceState: "Demo portfolio data and Mean reversion evidence are ready for review.",
      isBlocked: false,
      blockedReason: "",
      scopeItems: [
        { label: "Source", value: "Demo portfolio data", tone: "Default" },
        { label: "Run", value: "Mean reversion", tone: "Info" },
        { label: "As of", value: "Jan 2, 2026, 14:00 UTC", tone: "Default" }
      ],
      savedViews: [],
      summaryItems: [
        { label: "Positions", value: "2", detail: "Retained position rows.", tone: "Success" },
        { label: "Market value", value: "$25,587", detail: "Aggregate market value.", tone: "Default" },
        { label: "Unrealized PnL", value: "+$1,239", detail: "Retained unrealized gain.", tone: "Success" }
      ],
      filters: [],
      columns: [],
      rows: [],
      selectedRecord: null,
      proofActions: [],
      recordGraph: { nodes: [], edges: [] },
      ...overrides
    };
  }

  it("names both populations and compares only whole counts, without reconciling display amounts", () => {
    expect(buildPortfolioFigureDifferenceNote({ headerMetrics, headerProvenance, explorer: explorer() })).toEqual({
      title: "Why these differ",
      summary: "Live holdings and Retained run records read different records, so their figures are not expected to match. Live holdings report gross exposure. Retained run records report market value.",
      unexplained: false,
      rows: [
        { key: "positions", label: "Open positions", first: "1", second: "2" }
      ],
      sources: [
        { name: "Live holdings", text: "Source: Portfolio workspace · As of Jun 30, 2026, 18:05 UTC · Scope: All linked accounts" },
        { name: "Retained run records", text: "Source: Retained run records (demo portfolio data) · As of Jan 2, 2026, 14:00 UTC · Scope: Mean reversion" }
      ]
    });
  });

  const hostScope = [
    { label: "Source", value: "Portfolio workspace", tone: "Default" },
    { label: "Run", value: "run-1", tone: "Info" }
  ] as FinancialRecordExplorerDto["scopeItems"];

  it("does not report the header's gross exposure against the explorer's net exposure as a conflict", () => {
    // Same records with a short position: gross and net legitimately differ.
    const note = buildPortfolioFigureDifferenceNote({
      headerMetrics,
      headerProvenance,
      explorer: explorer({
        scopeItems: hostScope,
        summaryItems: [
          { label: "Positions", value: "1", detail: "", tone: "Success" },
          { label: "Equity", value: "$375,000", detail: "", tone: "Default" },
          { label: "Net Exposure", value: "$12,400", detail: "", tone: "Default" }
        ]
      })
    });

    expect(note).toBeNull();
  });

  it("preserves gross and net bases alongside a count difference", () => {
    const note = buildPortfolioFigureDifferenceNote({
      headerMetrics,
      headerProvenance,
      explorer: explorer({
        scopeItems: hostScope,
        summaryItems: [
          { label: "Positions", value: "3", detail: "", tone: "Success" },
          { label: "Net Exposure", value: "$21,400", detail: "", tone: "Default" }
        ]
      })
    });

    expect(note?.summary).toContain("Live holdings report gross exposure. Retained run records report net exposure.");
    expect(note?.rows).toEqual([{ key: "positions", label: "Open positions", first: "1", second: "3" }]);
    expect(note?.sources[1]).toEqual({ name: "Retained run records", text: "Source: Retained run records · Scope: run-1" });
  });

  it("cannot establish a gross exposure or P&L discrepancy from retained display text", () => {
    const note = buildPortfolioFigureDifferenceNote({
      headerMetrics,
      headerProvenance,
      explorer: explorer({
        scopeItems: hostScope,
        summaryItems: [
          { label: "Positions", value: "1", detail: "", tone: "Success" },
          { label: "Gross Exposure", value: "$21,400", detail: "", tone: "Default" },
          { label: "Unrealized P&L", value: "-$12.5K", detail: "", tone: "Default" }
        ]
      })
    });

    expect(note).toBeNull();
  });

  it("withholds a discrepancy when the population is unavailable or ambiguous", () => {
    const unavailable = headerMetrics.map(metric => ({ ...metric, value: "Unavailable" }));
    expect(buildPortfolioFigureDifferenceNote({ headerMetrics: unavailable, headerProvenance, explorer: explorer() })).toBeNull();
    const ambiguous = explorer();
    ambiguous.summaryItems.push({ label: "Positions", value: "3", detail: "", tone: "Default" });
    expect(buildPortfolioFigureDifferenceNote({ headerMetrics, headerProvenance, explorer: ambiguous })).toBeNull();
  });

  it("stays silent when the figures agree, the explorer is blocked or it has not loaded", () => {
    const agreeing = explorer({
      summaryItems: [
        { label: "Positions", value: "1", detail: "", tone: "Success" },
        { label: "Market value", value: "$18,900.00", detail: "", tone: "Default" },
        { label: "Unrealized P&L", value: "+90", detail: "", tone: "Success" }
      ]
    });

    expect(buildPortfolioFigureDifferenceNote({ headerMetrics, headerProvenance, explorer: agreeing })).toBeNull();
    expect(buildPortfolioFigureDifferenceNote({ headerMetrics, headerProvenance, explorer: explorer({ isBlocked: true }) })).toBeNull();
    expect(buildPortfolioFigureDifferenceNote({ headerMetrics, headerProvenance, explorer: null })).toBeNull();
  });
});

describe("buildPositionSourceDifferences", () => {
  const sessionLabel = "Paper session (Alpaca …4567)";
  const holding = (quantity: string, averagePriceExact: string, overrides: Partial<TradingPosition> = {}) => ({
    symbol: "AAPL", quantity: "rounded", averagePrice: "$142.20", currency: "USD", averagePriceExact,
    quantityValue: { exactValue: quantity, basis: "SignedQuantity", availability: "Complete" as const },
    ...overrides
  });

  it("names both sources and shows the signed quantity and exact quote behind identical rounded text", () => {
    expect(buildPositionSourceDifferences({
      holdings: [holding("-10.125", "9007199254740993.00001")],
      session: [holding("10.125", "9007199254740993.00002", { symbol: "aapl" })],
      sessionLabel
    })).toEqual([
      "AAPL signed quantity · Live holdings -10.125 · Paper session (Alpaca …4567) 10.125",
      "AAPL average price · Live holdings $9,007,199,254,740,993.00001 · Paper session (Alpaca …4567) $9,007,199,254,740,993.00002"
    ]);
  });

  it("ignores trailing zeros, negative zero and disagreement in rounded text", () => {
    expect(buildPositionSourceDifferences({
      holdings: [holding("10", "-0.00")],
      session: [holding("10.00", "0", { quantity: "9", averagePrice: "—" })],
      sessionLabel
    })).toEqual([]);
  });

  it("does not infer a discrepancy from missing evidence, partial quantities or different currencies", () => {
    const live = holding("1", "2");
    for (const selected of [
      { symbol: "AAPL", quantity: "3", averagePrice: "4" },
      holding("3", "4", { quantityValue: null, currency: "EUR" }),
      holding("3", "4", { quantityValue: {
        exactValue: "3", basis: "SignedQuantity", availability: "Partial", coveredCount: 1, totalCount: 2
      }, currency: null }),
      holding("3", "$4", { quantityValue: { exactValue: "3e2", basis: "SignedQuantity", availability: "Complete" } })
    ]) {
      expect(buildPositionSourceDifferences({ holdings: [live], session: [selected], sessionLabel })).toEqual([]);
    }
  });

  it("withholds comparisons across ambiguous symbols, position identities and multipliers", () => {
    const live = holding("1", "2", { positionKey: "equity" });
    const other = holding("3", "4");
    for (const session of [
      [live, other], [{ ...other, positionKey: "option" }],
      [holding("3", "4", { contractMultiplierValue: { exactValue: "100", basis: "ContractMultiplier", availability: "Complete" } })]
    ]) {
      expect(buildPositionSourceDifferences({ holdings: [live], session, sessionLabel })).toEqual([]);
    }
    expect(buildPositionSourceDifferences({ holdings: [live, other], session: [other], sessionLabel })).toEqual([]);
  });

  it("says nothing when either source is empty", () => {
    expect(buildPositionSourceDifferences({ holdings: [], session: [holding("1", "1")], sessionLabel })).toEqual([]);
    expect(buildPositionSourceDifferences({ holdings: [holding("1", "1")], session: null, sessionLabel })).toEqual([]);
  });
});
