import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { renderWithRouter, waitForAsyncEffects } from "@/test/render";
import { backToWorkList, expectNarrowWorkbenchViewport, inspectSelection, installViewportMatchMedia } from "@/test/narrow-workbench";
import { PortfolioScreen } from "@/screens/portfolio-screen";
import { integrityPortfolio } from "@/test/financial-integrity-fixtures";
import { PageTrustProvider, usePageTrustRegistry } from "@/lib/page-trust-context";
import { WorkspaceFigureContextProvider } from "@/lib/workspace-figure-context";
import { FundScopeNarrowingProvider, type FundScopeNarrowingContextValue } from "@/lib/operating-scope/fund-scope-context";
import { collectScopeStructureOptions, UNAVAILABLE_SCOPE_STRUCTURE } from "@/lib/operating-scope/structure-options";
import * as api from "@/lib/api";
import * as brokerageLinkApi from "@/lib/api/brokerage-link.api";
import type {
  BrokerageConnectionStatus,
  BrokerageHouseholdPortfolio,
  AccountingWorkspaceResponse,
  FinancialRecordExplorerDto,
  MultiAssetCoverageSummary,
  PortfolioWorkspaceResponse,
  StrategyWorkspaceResponse,
  TradingWorkspaceResponse
} from "@/types";

const trading: TradingWorkspaceResponse = {
  metrics: [],
  positions: [
    {
      symbol: "AAPL",
      side: "Long",
      quantity: "100",
      averagePrice: "188.10",
      markPrice: "189.00",
      dayPnl: "+$90",
      unrealizedPnl: "+$90",
      exposure: "$18,900"
    }
  ],
  openOrders: [],
  fills: [],
  risk: {
    state: "Healthy",
    summary: "",
    netExposure: "$18,900",
    grossExposure: "$18,900",
    var95: "$900",
    maxDrawdown: "0%",
    buyingPowerUsed: "10%",
    activeGuardrails: []
  },
  brokerage: {
    provider: "Alpaca",
    account: "PA-DEMO",
    environment: "paper",
    connection: "Connected",
    lastHeartbeat: "1s ago",
    orderIngress: "healthy",
    fillFeed: "healthy",
    notes: ""
  }
};

const strategy: StrategyWorkspaceResponse = {
  metrics: [],
  runs: [
    {
      id: "run-1",
      strategyName: "Mean Reversion",
      engine: "Native",
      mode: "paper",
      status: "Running",
      dataset: "US Equities",
      window: "90d",
      pnl: "+4.2%",
      totalReturnValue: { exactValue: "0.05", basis: "TotalReturn", availability: "Complete" },
      sharpe: "1.41",
      lastUpdated: "2m ago",
      notes: "",
      promotionState: "Promoted"
    }
  ]
};

const accounting: AccountingWorkspaceResponse = {
  metrics: [],
  reconciliationQueue: [],
  breakQueue: [],
  cashFlow: {
    totalCash: 120000,
    totalLedgerCash: 120500,
    netVariance: 500,
    totalFinancing: 0,
    runsWithCashSignals: 2,
    runsWithCashVariance: 1,
    tone: "warning",
    summary: "1 run needs variance review."
  },
  reporting: {
    profileCount: 0,
    recommendedProfiles: [],
    profiles: [],
    reportPackTargets: [],
    summary: ""
  }
};

const brokerageConnection: BrokerageConnectionStatus = {
  providerId: "alpaca",
  displayName: "Alpaca paper",
  state: "Connected",
  isConfigured: true,
  isConnected: true,
  authorizationUrl: null,
  connectedAt: "2026-05-07T11:50:00Z",
  expiresAt: null,
  lastError: null,
  warnings: [],
  scopes: ["trading:account", "brokerage-sync:read"],
  environment: "paper",
  externalAccountId: "PA123",
  verifiedAt: "2026-05-07T11:50:00Z",
  maskedKeyId: "********1234"
};

const brokeragePortfolio: BrokerageHouseholdPortfolio = {
  providerId: "alpaca",
  asOf: "2026-05-07T12:00:00Z",
  currencyTotals: [{ currency: "USD", cash: 150000, equity: 375000, accountCount: 2 }],
  warnings: [],
  accounts: [
    {
      fundAccountId: "fund-roth",
      providerId: "alpaca",
      externalAccountId: "alpaca-roth",
      displayName: "Alpaca Roth IRA",
      accountKind: "RothIra",
      health: "Healthy",
      cash: 50000,
      equity: 125000,
      buyingPower: 50000,
      currency: "USD",
      syncedAt: "2026-05-07T12:00:00Z",
      positionCount: 1,
      hasDuplicateLink: false,
      cashTransactionCount: 1,
      warnings: []
    },
    {
      fundAccountId: "fund-taxable",
      providerId: "alpaca",
      externalAccountId: "alpaca-taxable",
      displayName: "Alpaca Brokerage",
      accountKind: "TaxableBrokerage",
      health: "Healthy",
      cash: 100000,
      equity: 250000,
      buyingPower: 100000,
      currency: "USD",
      syncedAt: "2026-05-07T12:00:00Z",
      positionCount: 1,
      hasDuplicateLink: false,
      cashTransactionCount: 1,
      warnings: []
    }
  ],
  positions: [
    {
      fundAccountId: "fund-roth",
      providerId: "alpaca",
      externalAccountId: "alpaca-roth",
      accountKind: "RothIra",
      symbol: "AAPL",
      quantity: 10,
      averageEntryPrice: 150,
      marketPrice: 170,
      marketValue: 1700,
      unrealizedPnl: 200,
      assetClass: "equity",
      security: null,
      description: "Apple Inc.",
      positionId: "pos-aapl",
      currency: "USD"
    },
    {
      fundAccountId: "fund-taxable",
      providerId: "alpaca",
      externalAccountId: "alpaca-taxable",
      accountKind: "TaxableBrokerage",
      symbol: "MSFT",
      quantity: 5,
      averageEntryPrice: 300,
      marketPrice: 350,
      marketValue: 1750,
      unrealizedPnl: 250,
      assetClass: "equity",
      security: null,
      description: "Microsoft Corporation",
      positionId: "pos-msft",
      currency: "USD"
    }
  ]
};

const multiAssetCoverage: MultiAssetCoverageSummary = {
  fundAccountId: "all",
  entity: "portfolio",
  asOfUtc: "2026-06-02T00:00:00Z",
  metrics: [],
  assetClasses: [],
  drillThroughRoutes: {
    coverage: "/api/workstation/portfolio/multi-asset-coverage"
  }
};

const observedAtUtc = "2026-06-30T12:15:00Z";
const portfolio: PortfolioWorkspaceResponse = {
  metrics: [{
    id: "portfolio-total-exposure", label: "Total exposure", value: "$10.2K", delta: "", tone: "default",
    financialValue: { exactValue: "10200.00", currency: "USD", basis: "GrossExposure", availability: "Complete", observedAtUtc }
  }, {
    id: "portfolio-unrealized-pnl", label: "Unrealized P&L", value: "+$120", delta: "", tone: "success",
    financialValue: { exactValue: "120.00", currency: "USD", basis: "UnrealizedPnl", availability: "Complete", observedAtUtc }
  }, {
    id: "portfolio-cash", label: "Cash", value: "$0", delta: "", tone: "default",
    financialValue: { exactValue: "0.00", currency: "USD", basis: "Cash", availability: "Complete", observedAtUtc }
  }],
  positions: [
    {
      symbol: "NVDA",
      side: "Long",
      quantity: "12",
      averagePrice: "840.00",
      markPrice: "850.00",
      dayPnl: "+$120",
      unrealizedPnl: "+$120",
      exposure: "$10,200"
    }
  ],
  risk: {
    ...trading.risk,
    summary: "Portfolio endpoint risk posture.",
    buyingPowerUsed: "22%"
  },
  brokerage: {
    ...trading.brokerage,
    account: "PF-ENDPOINT"
  },
  runs: [
    {
      runId: "portfolio-run-1",
      strategyName: "Portfolio Endpoint Run",
      engine: "Native",
      mode: "paper",
      status: "Completed",
      pnl: "+2.1%",
      sharpe: "1.10",
      dataset: "Live portfolio",
      window: "30d",
      lastUpdated: "1m ago",
      notes: "Sourced from portfolio workspace.",
      promotionState: "Promoted"
    }
  ],
  cashFlow: {
    ...accounting.cashFlow,
    summary: "Portfolio endpoint cash posture."
  }
};

// The same payload with a mark the shared valuation policy accepts as current, for tests about
// when the payload loaded rather than about its marks.
const portfolioWithCurrentMarks: PortfolioWorkspaceResponse = {
  ...portfolio,
  positions: portfolio.positions.map((position) => ({
    ...position,
    markFreshness: { symbol: position.symbol, valuationDate: "2026-06-30", observedOn: "2026-06-30", ageDays: 0, policyVersion: "v1", status: "Current" }
  }))
};

function createPortfolioFinancialRecordExplorer(): FinancialRecordExplorerDto {
  const detail = {
    recordId: "portfolio:run-1:AAPL",
    recordType: "Portfolio position",
    title: "AAPL",
    subtitle: "Long - run-1",
    description: "Source-backed portfolio position retained for account and aggregate review.",
    tone: "Success" as const,
    fields: [
      { label: "Quantity", value: "100", detail: "Retained position quantity.", tone: "Default" as const },
      { label: "Unrealized PnL", value: "+$90", detail: "Source-backed unrealized P&L.", tone: "Success" as const }
    ],
    proofActions: [
      {
        actionId: "open-source",
        label: "Open source record",
        description: "Open retained source.",
        href: "/portfolio",
        isEnabled: true,
        disabledReason: "",
        tone: "Info" as const
      }
    ],
    usedIn: [
      { relationshipId: "portfolio-run", label: "Portfolio run", description: "Used by the selected portfolio run.", href: "/portfolio", tone: "Info" as const }
    ],
    impacts: [
      { relationshipId: "portfolio-equity", label: "Portfolio equity", description: "Contributes to aggregate equity.", href: "/portfolio", tone: "Success" as const }
    ],
    fullRecordHref: "/portfolio"
  };

  return {
    explorerId: "portfolio",
    title: "Portfolio Explorer",
    description: "Explore retained account and aggregate position records.",
    sourceState: "Source-backed portfolio projection from run run-1.",
    isBlocked: false,
    blockedReason: "",
    scopeItems: [
      { label: "Workstream", value: "Portfolio", tone: "Info" },
      { label: "Source", value: "Trading workspace", tone: "Default" }
    ],
    savedViews: [
      {
        viewId: "system-portfolio-default",
        label: "Open positions + run evidence",
        description: "Default portfolio explorer view.",
        isSystem: true,
        isActive: true,
        filters: [],
        searchText: ""
      }
    ],
    summaryItems: [
      { label: "Positions", value: "1", detail: "Retained position rows.", tone: "Success" },
      { label: "Equity", value: "$375,000", detail: "Source-backed total equity.", tone: "Default" }
    ],
    filters: [
      { filterId: "symbol", label: "Symbol", value: "AAPL", operator: "equals", tone: "Info" }
    ],
    columns: [
      { columnId: "symbol", header: "Symbol", cellKind: "text", width: 100, isRightAligned: false },
      { columnId: "quantity", header: "Quantity", cellKind: "number", width: 100, isRightAligned: true }
    ],
    rows: [
      {
        recordId: "portfolio:run-1:AAPL",
        recordType: "portfolio",
        label: "AAPL",
        source: "Portfolio",
        status: "Long",
        tone: "Success",
        cells: [
          { columnId: "symbol", displayValue: "AAPL", rawValue: "AAPL", tone: "Success", linkHref: "" },
          { columnId: "quantity", displayValue: "100", rawValue: "100", tone: "Default", linkHref: "" }
        ],
        detail
      }
    ],
    selectedRecord: detail,
    proofActions: [
      {
        actionId: "evidence",
        label: "Open evidence packet",
        description: "Open retained evidence packet.",
        href: "/reporting/evidence",
        isEnabled: true,
        disabledReason: "",
        tone: "Info"
      }
    ],
    recordGraph: {
      nodes: [
        { nodeId: "portfolio:run-1:AAPL", label: "AAPL", nodeType: "portfolio", tone: "Success", href: "/portfolio" }
      ],
      edges: []
    }
  };
}

async function renderPortfolioScreen(...args: Parameters<typeof renderWithRouter>) {
  const result = renderWithRouter(...args);
  await waitForAsyncEffects();
  return result;
}

describe("PortfolioScreen", () => {
  // The test viewport is the constrained layout: the holdings workbench shows its queue or the
  // selected holding's detail, not both (see @/test/narrow-workbench).
  beforeEach(() => {
    expectNarrowWorkbenchViewport();
    installViewportMatchMedia();
    vi.spyOn(api, "getFinancialRecordExplorer").mockResolvedValue(createPortfolioFinancialRecordExplorer());
    vi.spyOn(api, "saveFinancialRecordExplorerView").mockImplementation((_explorerId, request) =>
      Promise.resolve({
        viewId: "operator-portfolio-test",
        label: request.label,
        description: request.description,
        isSystem: false,
        isActive: false,
        filters: request.filters,
        searchText: request.searchText
      })
    );
  });

  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it.each([
    ["/portfolio", "Holdings"],
    ["/portfolio/attribution", "Run attribution evidence"]
  ])("opens %s on its own view with the sidebar as the only sub-route navigation", async (route, heading) => {
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />, {
      initialEntries: [route]
    });

    expect(screen.queryByRole("tablist", { name: "Portfolio routes" })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { name: heading })).toBeInTheDocument();
    if (route === "/portfolio") {
      expect(screen.getByRole("treegrid", { name: /open positions/i })).toBeDefined();
      expect(screen.queryByText(/live brokerage portfolio/i)).toBeNull();
      expect(screen.queryByRole("treegrid", { name: /run-linked equity/i })).toBeNull();
    } else {
      expect(screen.getByRole("treegrid", { name: /run-linked equity/i })).toBeDefined();
      expect(screen.queryByRole("treegrid", { name: /open positions/i })).toBeNull();
    }
  });

  it("opens /portfolio/brokerage-sync on the live brokerage portfolio", async () => {
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />, {
      initialEntries: ["/portfolio/brokerage-sync"]
    });

    expect(screen.getAllByText(/live brokerage portfolio/i).length).toBeGreaterThan(0);
    expect(screen.queryByRole("treegrid", { name: /run-linked equity/i })).toBeNull();
  });

  describe("brokerage household fund narrowing", () => {
    // fund-roth sits in F-1, fund-taxable in F-2 (both under E-A).
    const structure = collectScopeStructureOptions({
      entities: [{ entityId: "E-A", name: "Entity A" }],
      funds: [{ fundId: "F-1", name: "Retirement Fund", entityIds: ["E-A"] }, { fundId: "F-2", name: "Taxable Fund", entityIds: ["E-A"] }],
      accounts: [
        { accountId: "fund-roth", displayName: "Roth", fundId: "F-1", entityId: "E-A" },
        { accountId: "fund-taxable", displayName: "Taxable", fundId: "F-2", entityId: "E-A" }
      ]
    });
    const renderNarrowed = (value: FundScopeNarrowingContextValue, route = "/portfolio/brokerage-sync") =>
      renderPortfolioScreen(
        <FundScopeNarrowingProvider value={value}>
          <PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)}
            trading={trading}
            strategy={strategy}
            accounting={accounting}
            brokerageConnection={brokerageConnection}
            brokeragePortfolio={brokeragePortfolio}
          />
        </FundScopeNarrowingProvider>,
        { initialEntries: [route] }
      );

    it("shows only the chosen fund's brokerage accounts and positions", async () => {
      await renderNarrowed({ structure, loading: false, entityId: null, fundId: "F-1", names: { fundId: "Retirement Fund" } });

      expect(screen.getByRole("status", { name: "Brokerage fund scope" })).toHaveTextContent(
        "Narrowed to fund Retirement Fund: showing 1 of 2 brokerage accounts."
      );
      const accounts = screen.getByRole("treegrid", { name: /alpaca paper brokerage accounts/i });
      expect(within(accounts).getByText("Alpaca Roth IRA")).toBeInTheDocument();
      expect(within(accounts).queryByText("Alpaca Brokerage")).toBeNull();
      const positions = screen.getByRole("treegrid", { name: /alpaca paper current positions/i });
      expect(within(positions).getByText("AAPL")).toBeInTheDocument();
      expect(within(positions).queryByText("MSFT")).toBeNull();
    });

    it("shows the whole household, with an honest note, when the organization graph is unavailable", async () => {
      await renderNarrowed({ structure: UNAVAILABLE_SCOPE_STRUCTURE, loading: false, entityId: null, fundId: "F-1", names: { fundId: "F-1" } });

      expect(screen.getByRole("status", { name: "Brokerage fund scope" })).toHaveTextContent(/^Not narrowed by entity or fund/);
      const accounts = screen.getByRole("treegrid", { name: /alpaca paper brokerage accounts/i });
      expect(within(accounts).getByText("Alpaca Roth IRA")).toBeInTheDocument();
      expect(within(accounts).getByText("Alpaca Brokerage")).toBeInTheDocument();
    });
  });

  it("does not compare holdings against a withheld Trading book", async () => {
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)}
      trading={{ ...trading, positionsAvailable: false }} strategy={strategy} accounting={accounting} />);
    const comparison = screen.getByText("Compare position sources").closest("details")!;
    expect(comparison).toHaveTextContent("Trading positions are unavailable for comparison.");
    expect(screen.queryByTestId("position-source-differences")).toBeNull();
  });

  it("renders live positions and opens retained records only on request", async () => {
    const user = userEvent.setup();
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />);
    expect(screen.getByRole("region", { name: /portfolio workbench context/i })).toBeDefined();
    expect(screen.queryByRole("heading", { name: "Portfolio Explorer" })).not.toBeInTheDocument();
    expect(screen.getByRole("combobox", { name: "Position source" })).toHaveValue("live");
    expect(screen.getByRole("treegrid", { name: /open positions/i })).toBeDefined();
    const aaplRow = screen.getByRole("row", { name: /inspect aapl long holding/i });
    expect(aaplRow).toHaveAttribute("aria-expanded", "true");
    await inspectSelection(user, aaplRow);
    expect(screen.getByRole("region", { name: /aapl holding detail/i })).toBeDefined();
    expect(screen.getByText(/\$18,900 exposure with \+\$90 unrealized p&l/i)).toBeDefined();
    await backToWorkList(user, aaplRow);
    await user.selectOptions(screen.getByRole("combobox", { name: "Position source" }), "retained");
    expect(screen.getByRole("heading", { name: "Portfolio Explorer" })).toBeInTheDocument();
    expect(screen.getByLabelText("Explorer scope")).toHaveTextContent("Trading workspace");
    expect(screen.getByLabelText("Portfolio Explorer proof actions")).toHaveTextContent("Open evidence packet");
    expect(screen.queryByRole("treegrid", { name: /open positions/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: /aapl holding detail/i })).not.toBeInTheDocument();
  });

  it("switches the primary figure and holding source together while comparison stays optional", async () => {
    const retained = createPortfolioFinancialRecordExplorer();
    retained.scopeItems.push({ label: "Run", value: "42", tone: "Info" });
    retained.summaryItems.push({ label: "Market value", value: "$25,587", detail: "Retained source total", tone: "Default" });
    vi.mocked(api.getFinancialRecordExplorer).mockResolvedValue(retained);
    const live: PortfolioWorkspaceResponse = {
      ...portfolioFromTrading(trading, strategy),
      metrics: [{
        id: "portfolio-total-exposure", label: "Total exposure", value: "$37.7K", delta: "", tone: "default",
        financialValue: { exactValue: "37699.00", currency: "USD", basis: "GrossExposure", availability: "Complete", observedAtUtc }
      }],
      positions: [
        { ...trading.positions[0], exposure: "$7,159" },
        { ...trading.positions[0], symbol: "MSFT", exposure: "$30,540" }
      ]
    };
    const { container } = await renderPortfolioScreen(<PortfolioScreen portfolio={live} trading={trading} strategy={strategy} accounting={accounting} />);
    const primary = screen.getByLabelText("Portfolio headline metrics");
    expect(primary.querySelector('[data-kpi-id="portfolio.total-exposure"]')).toHaveAttribute("data-kpi-display", "$37,699.00");
    expect(primary.querySelector('[data-kpi-id="portfolio.open-positions"]')).toHaveAttribute("data-kpi-display", "2");
    const comparison = screen.getByText("Compare position sources").closest("details")!;
    expect(comparison).not.toHaveAttribute("open");
    const user = userEvent.setup();
    await user.selectOptions(screen.getByRole("combobox", { name: "Position source" }), "retained");
    expect(screen.getByRole("combobox", { name: "Position source" })).toHaveDisplayValue("Run 42 records");
    const retainedPrimary = screen.getByLabelText("Portfolio headline metrics");
    expect(retainedPrimary.querySelector('[data-kpi-id="portfolio.retained-market-value"]')).toHaveAttribute("data-kpi-display", "$25,587");
    expect(retainedPrimary.querySelector('[data-kpi-id="portfolio.total-exposure"]')).toBeNull();
    expect(screen.queryByRole("region", { name: "AAPL holding detail" })).not.toBeInTheDocument();
    expect(screen.getByLabelText("Explorer scope")).toHaveTextContent("Run 42");
    await user.click(comparison.querySelector("summary")!);
    expect(comparison).toHaveAttribute("open");
    expect(screen.getByLabelText("Live holdings comparison")).toHaveTextContent("$37,699.00");
    expect(screen.getByLabelText("Retained records comparison")).toHaveTextContent("$25,587");
    await user.selectOptions(screen.getByRole("combobox", { name: "Position source" }), "live");
    const openPositions = screen.getByRole("treegrid", { name: "Open positions" });
    expect(within(openPositions).getByRole("columnheader", { name: "Exposure" })).toBeInTheDocument();
    await inspectSelection(user, openPositions);
    expect(screen.getByRole("region", { name: "AAPL holding detail" })).toHaveTextContent("$7,159");
    expect(container.querySelector('[data-kpi-id="portfolio.total-exposure"]')).toHaveAttribute("data-kpi-display", "$37,699.00");
  });

  it("keeps missing Portfolio holdings unavailable even when Trading has positions", async () => {
    const session = { ...trading, metrics: portfolio.metrics };
    await renderPortfolioScreen(<PortfolioScreen portfolio={null} trading={session} strategy={strategy} accounting={accounting} />);
    const headline = screen.getByLabelText("Portfolio headline metrics");
    expect(headline).toHaveTextContent("Portfolio figures unavailable");
    expect(headline).toHaveAttribute("role", "status");
    expect(headline.querySelector("[data-kpi-id]")).toBeNull();
    expect(headline).not.toHaveTextContent(/Trading workspace|1s ago|\$10,200/);
    expect(screen.getByText("Holdings unavailable")).toBeInTheDocument();
    expect(screen.queryByText("No open holdings")).not.toBeInTheDocument();
    expect(screen.queryByText("Showing 0 of 0 loaded positions")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Import a statement" })).not.toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Open positions" })).not.toBeInTheDocument();
    expect(screen.getAllByText("Portfolio workspace data unavailable.").length).toBeGreaterThan(0);
  });

  it("keeps an inaccessible position population distinct from a verified empty list", async () => {
    const denied: PortfolioWorkspaceResponse = {
      ...portfolio,
      positions: [],
      metrics: [{
        id: "portfolio-open-positions", label: "Open positions", value: "0", tone: "warning", delta: "",
        financialValue: { availability: "Unavailable", basis: "PositionCount", unavailableReason: "Read denied" }
      }]
    };
    await renderPortfolioScreen(<PortfolioScreen portfolio={denied} trading={trading} strategy={strategy} accounting={accounting} />);
    expect(screen.getByText("Holdings unavailable")).toBeInTheDocument();
    expect(screen.queryByText("No open holdings")).not.toBeInTheDocument();
    expect(screen.queryByText("Showing 0 of 0 loaded positions")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Import a statement" })).not.toBeInTheDocument();
  });

  it("distinguishes a failed first read from a stale valuation retained after a reload", async () => {
    await renderPortfolioScreen(
      <WorkspaceFigureContextProvider value={{ freshness: "fresh", dataLabel: null, staleSources: ["portfolio"], sourceLoadedAt: {} }}>
        <PortfolioScreen portfolio={null} trading={trading} strategy={strategy} accounting={accounting} />
      </WorkspaceFigureContextProvider>
    );
    expect(screen.getByLabelText("Portfolio headline metrics")).toHaveTextContent("Portfolio figures unavailable");
    const confidence = screen.getByLabelText("Portfolio data confidence");
    expect(confidence).toHaveTextContent("Freshness unknown");
    expect(confidence).not.toHaveTextContent(/Data stale|last loaded figures|evidence loaded/i);
  });

  it("uses the masked account supplied by Portfolio across the live view", async () => {
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={{ ...portfolio, fundAccountId: "paper-account-6421" }} trading={trading} strategy={strategy} accounting={accounting} />
    );
    const strip = screen.getByLabelText("Portfolio headline metrics");
    expect(strip.parentElement).toHaveTextContent("Scope: Account …6421");
    expect(strip.parentElement).not.toHaveTextContent(/All workspace positions|paper-account-6421/);
    expect(screen.getByRole("combobox", { name: "Position source" })).toHaveDisplayValue("Live holdings · account …6421");
    expect(screen.getByLabelText("Portfolio data confidence")).toHaveTextContent("Live holdings · account …6421");
    expect(screen.getByText("Compare position sources").closest("details")).not.toHaveTextContent("every account");
  });

  it("names the selected holding in one heading line and lists what its row does not show", async () => {
    const user = userEvent.setup();
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />);

    await inspectSelection(user, screen.getByRole("treegrid", { name: /open positions/i }));
    const pane = screen.getByRole("region", { name: /aapl holding detail/i });
    expect(within(pane).getByRole("heading", { level: 3, name: "Holding AAPL" })).toBeInTheDocument();
    expect(pane).toHaveAttribute("data-detail-pane", "true");
    // No separate "Detail" chip; the next action sits with the selection.
    expect(within(pane).queryByText("Detail")).not.toBeInTheDocument();
    expect(within(pane).getByRole("link", { name: "Open asset detail for AAPL" })).toBeInTheDocument();
    const facts = within(pane).getByLabelText("Holding details");
    expect(facts).toHaveTextContent("Quantity100");
    // Side and mark readiness are always-visible columns of the selected row.
    expect(within(facts).queryByText("Side")).not.toBeInTheDocument();
    expect(within(facts).queryByText("Mark readiness")).not.toBeInTheDocument();
    for (const value of within(facts).getAllByRole("definition")) {
      expect(value).toHaveClass("text-left");
    }
  });

  it("puts holdings before supporting records and lets the operator expand readiness", async () => {
    const user = userEvent.setup();
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />, {
      initialEntries: ["/portfolio"]
    });
    const holdings = screen.getByRole("treegrid", { name: /open positions/i });
    expect(screen.queryByRole("region", { name: "Portfolio Explorer" })).not.toBeInTheDocument();
    const comparison = screen.getByText("Compare position sources").closest("details")!;
    expect(comparison).not.toHaveAttribute("open");
    const handoff = screen.getByRole("region", { name: "Portfolio readiness review" });
    expect(holdings.compareDocumentPosition(handoff) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    const disclosure = handoff.querySelector("details")!;
    expect(disclosure).not.toHaveAttribute("open");
    expect(disclosure.querySelector("summary")).toHaveTextContent("Review blockers");
    await user.click(disclosure.querySelector("summary")!);
    expect(disclosure).toHaveAttribute("open");
    expect(within(handoff).getByRole("link", { name: "Open brokerage sync review from Portfolio readiness" })).toBeInTheDocument();
  });

  it("offers a way out of an empty holdings table instead of only stating it is empty", async () => {
    // /portfolio is where the recommended first goal lands, so a new operator with no data hits
    // this table before anything else. It used to be a bare statement of fact.
    const emptyTrading = { ...trading, positions: [] };
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolioFromTrading(emptyTrading, strategy)} trading={emptyTrading} strategy={strategy} accounting={accounting} />
    );

    expect(screen.getByText("No open holdings")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Import a statement" })).toBeInTheDocument();
  });

  it("preserves retained run identity while presenting fixture source metadata", async () => {
    const explorer = createPortfolioFinancialRecordExplorer();
    explorer.description = "Explore retained portfolio records from no-host development fixtures.";
    explorer.sourceState = "Development fixture portfolio projection from run portfolio-run-dev-1.";
    explorer.scopeItems = [
      { label: "Workstream", value: "Portfolio", tone: "Info" },
      { label: "Source", value: "Development fixture portfolio", tone: "Default" },
      { label: "Run", value: "portfolio-run-dev-1", tone: "Info" },
      { label: "As of", value: "2026-04-28T18:14:30Z", tone: "Default" }
    ];
    explorer.filters = [
      { filterId: "run", label: "Run", value: "portfolio-run-dev-1", operator: "equals", tone: "Info" },
      { filterId: "source", label: "Source", value: "development fixture", operator: "equals", tone: "Default" }
    ];
    explorer.recordGraph.nodes.unshift({
      nodeId: "portfolio-run-dev-1",
      label: "portfolio-run-dev-1",
      nodeType: "run",
      tone: "Info",
      href: "/api/workstation/portfolio"
    });
    vi.mocked(api.getFinancialRecordExplorer).mockResolvedValue(explorer);

    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />);

    await userEvent.setup().selectOptions(screen.getByRole("combobox", { name: "Position source" }), "retained");
    const scope = screen.getByLabelText("Explorer scope");
    expect(scope).toHaveTextContent("Demo portfolio data");
    expect(scope).toHaveTextContent("Retained run");
    expect(scope).not.toHaveTextContent("portfolio-run-dev-1");
    expect(scope).toHaveTextContent("Apr 28, 2026, 18:14 UTC");
    const filters = screen.getByLabelText("Applied explorer filters");
    expect(filters).toHaveTextContent("Demo portfolio data");
    expect(filters).toHaveTextContent("Retained run");
    expect(filters).not.toHaveTextContent("portfolio-run-dev-1");
    expect(screen.getByLabelText("Record graph")).toHaveTextContent("Retained run");
    expect(screen.getByLabelText("Record graph")).not.toHaveTextContent("portfolio-run-dev-1");
    const identity = screen.getByText("Retained source identity").closest("details")!;
    expect(identity).not.toHaveAttribute("open");
    expect(identity).toHaveTextContent("portfolio-run-dev-1");
    expect(screen.getByLabelText("Portfolio headline metrics").querySelector('[data-kpi-id="portfolio.retained-records"]')?.getAttribute("data-kpi-scope")).toContain('"run":"portfolio-run-dev-1"');
    expect(explorer.filters.find((filter) => filter.filterId === "run")?.value).toBe("portfolio-run-dev-1");
    expect(screen.queryByText(/development fixture/i)).not.toBeInTheDocument();
    expect(screen.queryByText("2026-04-28T18:14:30Z")).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open evidence packet" })).toHaveAttribute("href", "/reporting/evidence");
  });

  it("retains blocked record provenance when the live portfolio is unavailable", async () => {
    const retained = createPortfolioFinancialRecordExplorer();
    retained.isBlocked = true;
    retained.blockedReason = "Retained source incomplete";
    retained.sourceState = "Retained run 42 requires currency evidence";
    retained.scopeItems = [{ label: "Source", value: "Retained account snapshot", tone: "Warning" }, { label: "Run", value: "42", tone: "Info" }];
    vi.mocked(api.getFinancialRecordExplorer).mockResolvedValue(retained);
    await renderPortfolioScreen(<PortfolioScreen portfolio={null} trading={trading} strategy={strategy} accounting={accounting} />);
    await userEvent.setup().selectOptions(screen.getByRole("combobox", { name: "Position source" }), "retained");
    expect(screen.getByLabelText("Explorer scope")).toHaveTextContent("Retained account snapshot");
    expect(screen.getByLabelText("Portfolio data confidence")).toHaveTextContent("Retained source incomplete");
    expect(screen.getByRole("region", { name: "Portfolio Explorer" })).toHaveTextContent("Retained run 42 requires currency evidence");
    expect(screen.getByRole("region", { name: "Portfolio Explorer" })).not.toHaveTextContent("evidence are ready for review");
  });

  it("shows source, scope, freshness, and completeness in one operational summary", async () => {
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        refreshStatus={{
          operation: "portfolio refresh",
          phase: "succeeded",
          inFlight: false,
          version: 1,
          message: "Refresh complete.",
          error: null,
          startedAt: new Date().toISOString(),
          settledAt: new Date().toISOString(),
          lastSucceededAt: new Date().toISOString(),
          staleDiscardCount: 0,
          backoff: { attempt: 1, retryCount: 0, nextRetryDelayMs: null, maxRetries: 0 }
        }}
      />
    );

    const summary = screen.getByLabelText("Portfolio data confidence");
    expect(summary).toHaveTextContent("Portfolio workspace");
    expect(summary).toHaveTextContent("Freshness");
    expect(summary).toHaveTextContent("Holdings and run evidence loaded");
  });

  it("marks headline figures stale and states their source when the last refresh is past its budget", async () => {
    await renderPortfolioScreen(
      <PortfolioScreen
        portfolio={portfolio}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        refreshStatus={{
          operation: "portfolio refresh",
          phase: "succeeded",
          inFlight: false,
          version: 1,
          message: "Refresh complete.",
          error: null,
          startedAt: "2026-01-02T14:00:00Z",
          settledAt: "2026-01-02T14:00:00Z",
          lastSucceededAt: "2026-01-02T14:00:00Z",
          staleDiscardCount: 0,
          backoff: { attempt: 1, retryCount: 0, nextRetryDelayMs: null, maxRetries: 0 }
        }}
      />
    );

    const strip = screen.getByLabelText("Portfolio headline metrics");
    expect(within(strip).getByText("$10,200.00")).toHaveClass("text-muted-foreground");
    expect(within(strip).getByText("+$120.00")).not.toHaveClass("text-success");
    // The totals cover every workspace position, so that is the scope they state.
    expect(strip.parentElement).toHaveTextContent("Stale figures · Covers: Live holdings · all accounts");
    expect(strip.querySelector('[data-kpi-id="portfolio.total-exposure"]')).toHaveAttribute("title",
      expect.stringContaining("Source: Portfolio workspace · As of Jun 30, 2026, 12:15 UTC · Scope: All workspace positions"));
    expect(strip.parentElement).not.toHaveTextContent("Jan 2, 2026, 14:00 UTC");
  });

  it("keeps the original observation visible after a partial refresh", async () => {
    const now = new Date();
    const lastComplete = new Date(now.getTime() - 60_000).toISOString();
    await renderPortfolioScreen(
      <PortfolioScreen
        portfolio={portfolio}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        refreshStatus={{
          operation: "portfolio refresh",
          phase: "partial",
          inFlight: false,
          version: 2,
          message: "Portfolio workspace refresh failed",
          error: "Portfolio workspace refresh failed",
          startedAt: now.toISOString(),
          settledAt: now.toISOString(),
          lastSucceededAt: lastComplete,
          staleDiscardCount: 0,
          backoff: { attempt: 1, retryCount: 0, nextRetryDelayMs: null, maxRetries: 0 }
        }}
      />
    );

    const strip = screen.getByLabelText("Portfolio headline metrics");
    expect(within(strip).getByText("+$120.00")).not.toHaveClass("text-success");
    expect(strip.parentElement).toHaveTextContent("Stale figures · Covers: Live holdings · all accounts");
    expect(strip.querySelector('[data-kpi-id="portfolio.total-exposure"]')).toHaveTextContent(`Observed ${observedAtUtc}`);
    expect(screen.getByLabelText("Portfolio data confidence")).toHaveTextContent(
      "The latest refresh did not complete. Last loaded figures are shown."
    );
  });

  it("keeps valuations stale when the shell reports a failed Portfolio reload", async () => {
    const now = new Date().toISOString();
    await renderPortfolioScreen(
      <WorkspaceFigureContextProvider
        value={{ freshness: "fresh", dataLabel: null, staleSources: ["portfolio"], sourceLoadedAt: { portfolio: "2026-01-02T14:00:00Z" } }}
      >
        <PortfolioScreen
          portfolio={portfolio}
          trading={trading}
          strategy={strategy}
          accounting={accounting}
          refreshStatus={{
            operation: "portfolio refresh",
            phase: "succeeded",
            inFlight: false,
            version: 1,
            message: "Refresh complete.",
            error: null,
            startedAt: now,
            settledAt: now,
            lastSucceededAt: now,
            staleDiscardCount: 0,
            backoff: { attempt: 1, retryCount: 0, nextRetryDelayMs: null, maxRetries: 0 }
          }}
        />
      </WorkspaceFigureContextProvider>
    );

    const strip = screen.getByLabelText("Portfolio headline metrics");
    expect(within(strip).getByText("+$120.00")).not.toHaveClass("text-success");
    expect(strip.parentElement).toHaveTextContent("Stale figures · Covers: Live holdings · all accounts");
    expect(strip.querySelector('[data-kpi-id="portfolio.total-exposure"]')).toHaveAttribute("title",
      expect.stringContaining("Source: Portfolio workspace · As of Jun 30, 2026, 12:15 UTC · Scope: All workspace positions"));
    expect(strip.parentElement).not.toHaveTextContent("Jan 2, 2026, 14:00 UTC");
  });

  it("keeps the valuation date independent of the payload load and brokerage snapshot", async () => {
    const loadedAt = new Date().toISOString();
    await renderPortfolioScreen(
      <WorkspaceFigureContextProvider
        value={{ freshness: "fresh", dataLabel: null, staleSources: [], sourceLoadedAt: { portfolio: loadedAt } }}
      >
        <PortfolioScreen
          portfolio={portfolioWithCurrentMarks}
          trading={trading}
          strategy={strategy}
          accounting={accounting}
          brokeragePortfolio={{ ...brokeragePortfolio, asOf: "2026-01-02T14:00:00Z" }}
        />
      </WorkspaceFigureContextProvider>
    );

    const strip = screen.getByLabelText("Portfolio headline metrics");
    expect(within(strip).getByText("+$120.00")).toHaveClass("text-success");
    expect(strip.querySelector('[data-kpi-id="portfolio.unrealized-pnl"]')).toHaveAttribute("title",
      expect.stringContaining("Source: Portfolio workspace · As of Jun 30, 2026, 12:15 UTC · Scope: All workspace positions"));
    expect(strip.parentElement).not.toHaveTextContent("Jan 2, 2026, 14:00 UTC");
    expect(strip.parentElement).not.toHaveTextContent("Stale figures");
  });

  it("does not keep the totals stale for an earlier failed poll once the payload has reloaded", async () => {
    // The Portfolio poll failed and its lifecycle is still `partial`; a shell refresh has since
    // reloaded the Portfolio payload, which is the authoritative evidence.
    const now = new Date();
    const reloadedAt = now.toISOString();
    await renderPortfolioScreen(
      <WorkspaceFigureContextProvider
        value={{ freshness: "fresh", dataLabel: null, staleSources: [], sourceLoadedAt: { portfolio: reloadedAt } }}
      >
        <PortfolioScreen
          portfolio={portfolioWithCurrentMarks}
          trading={trading}
          strategy={strategy}
          accounting={accounting}
          refreshStatus={{
            operation: "portfolio refresh",
            phase: "partial",
            inFlight: false,
            version: 2,
            message: "Portfolio workspace refresh failed.",
            error: "Portfolio workspace refresh failed.",
            startedAt: new Date(now.getTime() - 30_000).toISOString(),
            settledAt: new Date(now.getTime() - 30_000).toISOString(),
            lastSucceededAt: new Date(now.getTime() - 90_000).toISOString(),
            staleDiscardCount: 0,
            backoff: { attempt: 1, retryCount: 0, nextRetryDelayMs: null, maxRetries: 0 }
          }}
        />
      </WorkspaceFigureContextProvider>
    );

    const strip = screen.getByLabelText("Portfolio headline metrics");
    expect(within(strip).getByText("+$120.00")).toHaveClass("text-success");
    expect(strip.parentElement).toHaveTextContent("As of Jun 30, 2026, 12:15 UTC");
    expect(strip.parentElement).not.toHaveTextContent("Stale figures");
  });

  it("shows valuation totals as unverified when a position's mark needs review, even on a fresh load", async () => {
    // The payload loaded just now, but its only position has no accepted mark assessment: the
    // holdings table warns about it, so the totals built from it must not look current.
    const loadedAt = new Date().toISOString();
    await renderPortfolioScreen(
      <WorkspaceFigureContextProvider
        value={{ freshness: "fresh", dataLabel: null, staleSources: [], sourceLoadedAt: { portfolio: loadedAt } }}
      >
        <PortfolioScreen portfolio={portfolio} trading={trading} strategy={strategy} accounting={accounting} />
      </WorkspaceFigureContextProvider>
    );

    const strip = screen.getByLabelText("Portfolio headline metrics");
    expect(within(strip).getByText("$10,200.00")).toHaveClass("text-muted-foreground");
    expect(within(strip).getByText("+$120.00")).not.toHaveClass("text-success");
    expect(within(strip).getAllByText("1 of 1 mark needs review")).toHaveLength(2);
    expect(strip.parentElement).toHaveTextContent("Unverified figures");
  });

  it("preserves stale partial coverage and each amount's observation after a successful refresh", async () => {
    const partial = integrityPortfolio(true);
    const exposure = partial.metrics[0].financialValue!;
    exposure.availability = "Stale";
    exposure.observedAtUtc = "2026-11-27T14:00:00Z";
    await renderPortfolioScreen(
      <WorkspaceFigureContextProvider value={{
        freshness: "fresh", dataLabel: "simulated data", staleSources: [], sourceLoadedAt: { portfolio: new Date().toISOString() }
      }}>
        <PortfolioScreen portfolio={partial} trading={trading} strategy={strategy} accounting={accounting} />
      </WorkspaceFigureContextProvider>
    );

    const strip = screen.getByLabelText("Portfolio headline metrics");
    const total = strip.querySelector('[data-kpi-id="portfolio.total-exposure"]');
    expect(total).toHaveAttribute("data-kpi-display", "$1,275,000.00");
    expect(total).toHaveAttribute("data-freshness", "stale");
    expect(total).toHaveAttribute("title", expect.stringContaining("Portfolio workspace (simulated data) · As of Nov 27, 2026, 14:00 UTC"));
    expect(total).toHaveTextContent("2 of 3 holdings valued · Stale · observed 2026-11-27T14:00:00Z");
    expect(total).toHaveTextContent("1 of 3 marks needs review");
    const caption = within(strip).getByText(/2 of 3 holdings valued · Stale/);
    expect(caption).toBeVisible();
    expect(caption).toHaveClass("whitespace-normal", "break-words");
    const pnl = strip.querySelector('[data-kpi-id="portfolio.unrealized-pnl"]');
    expect(pnl).toHaveAttribute("data-kpi-display", "-$12,500.75");
    expect(pnl).toHaveAttribute("title", expect.stringContaining("As of Nov 30, 2026, 21:00 UTC"));
    expect(pnl).not.toHaveTextContent("2 of 3 holdings valued");
    expect(strip.querySelector('[data-kpi-id="portfolio.cash"]')).toHaveAttribute("data-kpi-display", "$0.00");
    expect(screen.getByLabelText("Portfolio data confidence")).toHaveTextContent("Data stale");
  });

  it("does not fill a missing valuation time with a refresh, snapshot or heartbeat", async () => {
    const missing = integrityPortfolio();
    missing.metrics[0].financialValue!.observedAtUtc = null;
    await renderPortfolioScreen(
      <WorkspaceFigureContextProvider value={{
        freshness: "fresh", dataLabel: null, staleSources: [], sourceLoadedAt: { portfolio: new Date().toISOString() }
      }}>
        <PortfolioScreen portfolio={missing} trading={trading} strategy={strategy} accounting={accounting} brokeragePortfolio={brokeragePortfolio} />
      </WorkspaceFigureContextProvider>
    );

    const total = screen.getByLabelText("Portfolio headline metrics").querySelector('[data-kpi-id="portfolio.total-exposure"]');
    expect(total).toHaveAttribute("data-freshness", "unverified");
    expect(total).not.toHaveAttribute("title", expect.stringMatching(/As of|1s ago/));
    expect(screen.getByLabelText("Portfolio data confidence")).toHaveTextContent("Freshness unknown");
    expect(screen.getByLabelText("Portfolio data confidence")).not.toHaveTextContent(/brokerage portfolio snapshot|heartbeat/i);
  });

  it("keeps fresh headline figures in their P&L tone", async () => {
    // The confidence row is hidden when clear. Read the same freshness sent to the status bar.
    function ObserveFreshness({ children }: { children: React.ReactNode }) {
      const { registry, pageFreshness } = usePageTrustRegistry();
      return <PageTrustProvider registry={registry}>
        <output data-testid="portfolio-freshness">{pageFreshness?.value}</output>
        {children}
      </PageTrustProvider>;
    }
    const now = new Date().toISOString();
    await renderPortfolioScreen(
      <ObserveFreshness><PortfolioScreen
        portfolio={portfolioWithCurrentMarks}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        refreshStatus={{
          operation: "portfolio refresh",
          phase: "succeeded",
          inFlight: false,
          version: 1,
          message: "Refresh complete.",
          error: null,
          startedAt: now,
          settledAt: now,
          lastSucceededAt: now,
          staleDiscardCount: 0,
          backoff: { attempt: 1, retryCount: 0, nextRetryDelayMs: null, maxRetries: 0 }
        }}
      /></ObserveFreshness>
    );

    const strip = screen.getByLabelText("Portfolio headline metrics");
    expect(within(strip).getByText("+$120.00")).toHaveClass("text-success");
    expect(strip.parentElement).not.toHaveTextContent("Stale figures");
    const confidence = screen.getByTestId("portfolio-freshness");
    expect(confidence).toHaveTextContent("Observed Jun 30, 2026, 12:15 UTC");
    expect(confidence).not.toHaveTextContent("Last refresh");
  });

  it("explains why the header strip and the explorer report different figures", async () => {
    const explorer = createPortfolioFinancialRecordExplorer();
    explorer.scopeItems = [
      { label: "Source", value: "Portfolio workspace", tone: "Default" },
      { label: "Run", value: "run-1", tone: "Info" },
      { label: "As of", value: "2026-04-28T18:14:30Z", tone: "Default" }
    ];
    explorer.summaryItems = [
      { label: "Positions", value: "2", detail: "Retained position rows.", tone: "Success" },
      { label: "Market value", value: "$25,587", detail: "Aggregate market value.", tone: "Default" },
      { label: "Unrealized PnL", value: "+$1,239", detail: "Retained unrealized gain.", tone: "Success" }
    ];
    vi.spyOn(api, "getFinancialRecordExplorer").mockResolvedValue(explorer);

    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolio} trading={trading} strategy={strategy} accounting={accounting} />,
      { initialEntries: ["/portfolio/attribution"] }
    );

    const comparison = screen.getByText("Compare position sources").closest("details")!;
    expect(comparison).not.toHaveAttribute("open");
    await userEvent.setup().click(screen.getByText("Compare position sources"));
    expect(comparison).toHaveAttribute("open");
    const note = within(comparison).getByRole("note", { name: "Why these differ" });
    expect(note).toHaveTextContent("Live holdings and Retained run records read different records, so their figures are not expected to match.");
    const figures = within(note).getByRole("table", { name: "Figures that differ" });
    expect(note).toHaveTextContent("Live holdings report gross exposure. Retained run records report market value.");
    expect(within(figures).queryByRole("row", { name: /Total exposure|Unrealized P&L/ })).not.toBeInTheDocument();
    expect(figures).not.toHaveTextContent("$");
    expect(within(figures).getByRole("row", { name: "Open positions 1 2" })).toBeInTheDocument();
    expect(note).toHaveTextContent("Source: Portfolio workspace");
    expect(note).toHaveTextContent("Source: Retained run records · As of Apr 28, 2026, 18:14 UTC · Scope:");
    // The explorer's own summary uses the one P&L spelling too.
    expect(within(screen.getByLabelText("Explorer summary")).getByText("Unrealized P&L")).toBeInTheDocument();
  });

  it("shows no difference note when the explorer agrees with the header strip", async () => {
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolio} trading={trading} strategy={strategy} accounting={accounting} />,
      { initialEntries: ["/portfolio/attribution"] }
    );

    expect(screen.queryByRole("note", { name: "Why these differ" })).not.toBeInTheDocument();
  });

  it("identifies the brokerage snapshot separately on the brokerage route while Portfolio freshness is unknown", async () => {
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        brokeragePortfolio={brokeragePortfolio}
        refreshStatus={{
          operation: "portfolio refresh",
          phase: "idle",
          inFlight: false,
          version: 0,
          message: "Not refreshed yet.",
          error: null,
          startedAt: null,
          settledAt: null,
          lastSucceededAt: null,
          staleDiscardCount: 0,
          backoff: { attempt: 0, retryCount: 0, nextRetryDelayMs: null, maxRetries: 0 }
        }}
      />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );

    const summary = screen.getByLabelText("Portfolio data confidence");
    expect(summary).toHaveTextContent("Freshness unknown");
    expect(summary).toHaveTextContent("Latest brokerage portfolio snapshot");
    expect(summary).not.toHaveTextContent("No data");
  });

  it("renders positions and runs from the Portfolio workspace payload when available", async () => {
    const { unmount } = await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolio} trading={trading} strategy={strategy} accounting={accounting} />
    );

    const positionsTable = screen.getByRole("treegrid", { name: /open positions/i });
    expect(within(positionsTable).getByText("NVDA")).toBeDefined();
    expect(within(positionsTable).queryByText("AAPL")).toBeNull();
    expect(screen.getAllByText("Portfolio workspace").length).toBeGreaterThanOrEqual(1);
    expect(screen.getByText(/portfolio endpoint cash posture/i)).toBeDefined();
    unmount();

    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolio} trading={trading} strategy={strategy} accounting={accounting} />,
      { initialEntries: ["/portfolio/attribution"] }
    );
    expect(screen.getByRole("row", { name: /inspect portfolio endpoint run run evidence/i })).toBeDefined();
  });

  it("renders a broad Portfolio readiness handoff with direct next routes", async () => {
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />, {
      initialEntries: ["/portfolio"]
    });

    const handoff = screen.getByRole("region", { name: "Portfolio readiness review" });
    expect(within(handoff).getByText("Portfolio acceptance review")).toBeInTheDocument();
    const actions = within(handoff).getByLabelText("Portfolio readiness next actions");
    const brokerageSyncLink = within(actions).getByRole("link", { name: "Open brokerage sync review from Portfolio readiness" });
    expect(brokerageSyncLink).toHaveAttribute("href", "/portfolio/brokerage-sync");
    expect(brokerageSyncLink).toHaveAttribute("aria-describedby", "portfolio-readiness-brokerage-sync-detail");
    expect(within(handoff).getByRole("link", { name: "Open Trading readiness from Portfolio readiness" })).toHaveAttribute(
      "href",
      "/trading/readiness"
    );
    expect(within(handoff).getByRole("link", { name: "Open Mean Reversion evidence from Portfolio readiness" })).toHaveAttribute(
      "href",
      "/reporting/evidence?subjectKind=strategy-run&subjectId=run-1"
    );
  });

  it("renders run-linked equity table with strategy data", async () => {
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />, {
      initialEntries: ["/portfolio/attribution"]
    });
    const table = screen.getByRole("treegrid", { name: /run-linked equity/i });
    expect(within(table).getByRole("columnheader", { name: /total return/i })).toBeInTheDocument();
    const row = within(table).getByRole("row", { name: /inspect mean reversion run evidence/i });
    expect(row).toHaveAttribute("aria-expanded", "true");
    expect(row).toHaveAccessibleName(/P&L Not available, total return \+5\.00%, Sharpe Not available/);
    expect(within(row).getByText("+5.00%")).toBeVisible();
    expect(within(row).getAllByText("Not available")).toHaveLength(2);
    const detail = screen.getByRole("region", { name: /mean reversion run detail/i });
    expect(detail).toHaveTextContent("Running paper run. P&L Not available, total return +5.00%, Sharpe Not available.");
    expect(detail).not.toHaveTextContent(/4\.2%|1\.41/);
  });

  it("shows empty text when trading is null", async () => {
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(null, strategy)} trading={null} strategy={strategy} accounting={accounting} />);
    expect(screen.getAllByText(/portfolio workspace data unavailable/i)).toHaveLength(2);
    expect(screen.getAllByText(/no holding selected/i).length).toBeGreaterThanOrEqual(1);
  });

  it("shows empty text when strategy is null", async () => {
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, null)} trading={trading} strategy={null} accounting={accounting} />, {
      initialEntries: ["/portfolio/attribution"]
    });
    expect(screen.getByText(/No runs available in the Portfolio workspace/i)).toBeDefined();
  });

  it("shows cash-flow posture when accounting data is available", async () => {
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />);
    expect(screen.getByText(/1 run needs variance review/i)).toBeDefined();
  });

  it("keeps the headline totals scoped to the workspace when one brokerage account is selected", async () => {
    const user = userEvent.setup();
    await renderPortfolioScreen(
      <PortfolioScreen
        portfolio={portfolio}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        brokerageConnection={brokerageConnection}
        brokeragePortfolio={brokeragePortfolio}
      />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );

    const strip = screen.getByLabelText("Portfolio headline metrics");
    const exposureBefore = within(strip).getByText("$10,200.00");
    expect(strip.parentElement).toHaveTextContent("Scope: All workspace positions");

    // Selecting an account filters the brokerage table only; the totals and their scope stay put.
    await user.click(screen.getByRole("button", { name: /show alpaca paper roth ira account/i }));

    expect(within(strip).getByText("$10,200.00")).toBe(exposureBefore);
    expect(strip.parentElement).toHaveTextContent("Scope: All workspace positions");
    expect(strip.parentElement).not.toHaveTextContent(/Scope: .*Roth IRA/i);
  });

  it("withholds only the affected household currency while retaining individual duplicate link evidence", async () => {
    const first = {
      ...brokeragePortfolio.accounts[0], environment: "paper", hasDuplicateLink: true, warnings: ["Possible duplicate brokerage link."],
      cashValue: { availability: "Complete" as const, currency: "USD", exactValue: "50000.0001" }
    };
    const snapshot: BrokerageHouseholdPortfolio = {
      ...brokeragePortfolio,
      accounts: [
        first, { ...first, fundAccountId: "other-link", displayName: "Second mapping" },
        { ...brokeragePortfolio.accounts[1], currency: "EUR", hasDuplicateLink: false }
      ],
      // Even contradictory totals from a server cannot override a duplicate flag.
      currencyTotals: [
        { currency: "USD", accountCount: 2, cash: 100000, equity: 250000,
          cashValue: { currency: "USD", availability: "Complete", exactValue: "100000.0002" } },
        { currency: "EUR", accountCount: 1, cash: 100000, equity: 250000 }
      ]
    };
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolio} trading={trading} strategy={strategy} accounting={accounting}
        brokerageConnection={brokerageConnection} brokeragePortfolio={snapshot} />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );
    const trust = screen.getByRole("region", { name: /alpaca paper brokerage sync snapshot/i });
    expect(trust).toHaveTextContent("USD withheld (possible duplicate link)");
    expect(trust).toHaveTextContent("100,000 EUR");
    expect(trust).not.toHaveTextContent(/100,000\.0002|\$250,000/);
    await userEvent.click(screen.getByRole("button", { name: /show alpaca paper roth ira account · paper · alpaca roth ira/i }));
    const detail = screen.getByRole("region", { name: /roth ira brokerage account detail/i });
    expect(detail).toHaveTextContent("Possible duplicate brokerage link.");
    expect(detail).toHaveTextContent("Environmentpaper");
    expect(detail).toHaveTextContent("$50,000.0001");
    expect(screen.getByRole("button", { name: "Review sync and cash flow" })).toBeEnabled();
  });

  it("identifies paper and live evidence separately and preserves the server's reason for withholding totals", async () => {
    const withheld = {
      availability: "Unavailable" as const, currency: "USD",
      unavailableReason: "Brokerage balances from different environments cannot be combined."
    };
    const snapshot: BrokerageHouseholdPortfolio = {
      ...brokeragePortfolio,
      accounts: [{ ...brokeragePortfolio.accounts[0], environment: "paper" }, { ...brokeragePortfolio.accounts[1], environment: "live" }],
      currencyTotals: [{ currency: "USD", accountCount: 2, cash: null, equity: null, cashValue: withheld, equityValue: withheld }]
    };
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolio} trading={trading} strategy={strategy} accounting={accounting}
        brokerageConnection={brokerageConnection} brokeragePortfolio={snapshot} />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );
    expect(screen.getByRole("region", { name: /alpaca brokerage sync snapshot/i })).toHaveTextContent(withheld.unavailableReason);
    expect(screen.getByRole("row", { name: /alpaca roth ira · paper/i })).toBeVisible();
    expect(screen.getByRole("row", { name: /alpaca brokerage · live/i })).toBeVisible();
  });

  it("preserves exact brokerage amounts and units in the table, accessible names, titles and inspector", async () => {
    const snapshot: BrokerageHouseholdPortfolio = {
      ...brokeragePortfolio,
      accounts: [{
        ...brokeragePortfolio.accounts[0], currency: "EUR", cashValue: { availability: "Complete", exactValue: "-12500.75", currency: "EUR" }
      }],
      currencyTotals: [{ currency: "EUR", accountCount: 1, equity: 125000, cash: -12500.75,
        cashValue: { availability: "Complete", exactValue: "-12500.75", currency: "EUR" } }],
      positions: [{
        ...brokeragePortfolio.positions[0], quantityUnit: "shares",
        quantityValue: { availability: "Complete", exactValue: "10.125000000001" }
      }, {
        ...brokeragePortfolio.positions[0], symbol: "CALL", positionId: "option-1", assetClass: "Option", currency: "EUR",
        quantityUnit: "contracts", quantityValue: { availability: "Complete", exactValue: "2" },
        marketValueAmount: { availability: "Complete", exactValue: "9007199254740993.01", currency: "EUR" },
        unrealizedPnlValue: { availability: "Complete", exactValue: "-0.000125", currency: "EUR" }
      }]
    };
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy}
        accounting={accounting} brokerageConnection={brokerageConnection} brokeragePortfolio={snapshot} />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );

    const account = screen.getByRole("row", { name: /filter brokerage positions.*-12,500\.75 EUR/i });
    expect(within(account).getByTitle("-12,500.75 EUR")).toHaveTextContent("-12,500.75 EUR");
    expect(screen.getByRole("row", { name: /inspect aapl.*10\.125000000001 shares/i })).toBeInTheDocument();
    const option = screen.getByRole("row", { name: /inspect call.*2 contracts.*9,007,199,254,740,993\.01 EUR/i });
    expect(within(option).getByTitle("2 contracts")).toHaveTextContent("2 contracts");
    expect(within(option).getByRole("button", { name: /unrealized P&L -0\.000125 EUR/ })).toBeInTheDocument();
    await userEvent.click(option);
    const detail = screen.getByRole("region", { name: /call brokerage position detail/i });
    expect(detail).toHaveTextContent("2 contracts");
    expect(detail).toHaveTextContent("-0.000125 EUR");
  });

  it("renders Alpaca account and selectable current positions when brokerage sync data is available", async () => {
    const user = userEvent.setup();
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        brokerageConnection={brokerageConnection}
        brokeragePortfolio={brokeragePortfolio}
      />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );

    expect(screen.getAllByText(/live brokerage portfolio/i).length).toBeGreaterThan(0);
    const trustSnapshot = screen.getByRole("region", { name: /alpaca paper brokerage sync snapshot/i });
    expect(within(trustSnapshot).getByText(/household synced/i)).toBeInTheDocument();
    expect(within(trustSnapshot).getAllByText("May 7, 2026, 12:00 UTC").length).toBeGreaterThan(0);
    expect(within(trustSnapshot).getAllByText("$375,000").length).toBeGreaterThan(0);
    expect(within(trustSnapshot).getByText("2 accounts")).toBeInTheDocument();
    expect(within(trustSnapshot).getByText("2 positions")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /show alpaca paper roth ira account/i })).toBeDefined();
    expect(screen.getByRole("treegrid", { name: /alpaca paper brokerage accounts/i })).toBeDefined();
    expect(screen.getByRole("region", { name: /all brokerage accounts detail/i })).toBeDefined();
    expect(screen.getByRole("button", { name: "Check broker access" })).toBeVisible();
    expect(screen.queryByRole("button", { name: "Review sync and cash flow" })).toBeNull();
    expect(screen.getByRole("treegrid", { name: /alpaca paper current positions/i })).toBeDefined();
    expect(screen.getAllByText(/alpaca roth ira/i).length).toBeGreaterThan(0);
    expect(screen.getAllByText("AAPL").length).toBeGreaterThan(0);

    await user.click(screen.getByRole("row", { name: /inspect aapl roth ira live position/i }));
    const defaultDetail = screen.getByRole("region", { name: /aapl brokerage position detail/i });
    expect(screen.queryByRole("region", { name: /all brokerage accounts detail/i })).not.toBeInTheDocument();
    expect(within(defaultDetail).getAllByText(/security master missing/i).length).toBeGreaterThan(0);
    const positionIdentity = within(defaultDetail).getByText("Technical details").closest("details");
    expect(positionIdentity).not.toBeNull();
    const positionId = within(positionIdentity!).getByText("pos-aapl");
    expect(positionIdentity).not.toHaveAttribute("open");
    expect(positionId).not.toBeVisible();
    await user.click(within(positionIdentity!).getByText("Technical details"));
    expect(positionIdentity).toHaveAttribute("open");
    expect(positionId).toBeVisible();

    const msftRow = screen.getByRole("row", { name: /inspect msft brokerage live position/i });
    expect(msftRow).toHaveAttribute("aria-controls", "portfolio-brokerage-active-detail");
    expect(msftRow).toHaveAttribute("aria-expanded", "false");
    expect(msftRow).toHaveClass("bg-warning/5");
    await user.click(msftRow);

    const updatedDetail = screen.getByRole("region", { name: /msft brokerage position detail/i });
    expect(within(updatedDetail).getByText(/alpaca paper \/ alpaca brokerage \/ equity/i)).toBeInTheDocument();
    // The pane lists what the selected row does not show: no repeated market value or P&L.
    const updatedFacts = within(updatedDetail).getByLabelText("Brokerage position details");
    expect(updatedFacts).toHaveTextContent("Average entry");
    expect(updatedFacts).not.toHaveTextContent("Market value");
    expect(updatedFacts).not.toHaveTextContent("Unrealized P&L");
    expect(msftRow).toHaveAttribute("aria-selected", "true");
    expect(msftRow).toHaveAttribute("aria-expanded", "true");
  });

  it("loads the linked brokerage account and opens the requested position", async () => {
    const loadPortfolio = vi.spyOn(api, "getBrokerageHouseholdPortfolio").mockResolvedValue({
      ...brokeragePortfolio,
      accounts: brokeragePortfolio.accounts.filter((account) => account.fundAccountId === "fund-taxable"),
      positions: brokeragePortfolio.positions.filter((position) => position.fundAccountId === "fund-taxable")
    });
    await renderPortfolioScreen(<PortfolioScreen trading={trading} strategy={strategy} accounting={accounting}
      brokerageConnection={brokerageConnection} brokeragePortfolio={brokeragePortfolio} />, {
      initialEntries: ["/portfolio/brokerage-sync?positionProvider=alpaca&fundAccountId=fund-taxable&brokeragePosition=fund-taxable-MSFT-pos-msft"]
    });

    expect(await screen.findByRole("region", { name: /msft brokerage position detail/i })).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: /aapl brokerage position detail/i })).not.toBeInTheDocument();
    expect(loadPortfolio).toHaveBeenCalledWith("alpaca", {
      fundAccountId: "fund-taxable", signal: expect.any(AbortSignal), allowDevelopmentFallback: false
    });
  });

  it("keeps the sync result on screen while the linked account reloads", async () => {
    let finishReload: (value: BrokerageHouseholdPortfolio) => void = () => {};
    const loadPortfolio = vi.spyOn(api, "getBrokerageHouseholdPortfolio").mockResolvedValueOnce(brokeragePortfolio)
      .mockReturnValueOnce(new Promise((resolve) => { finishReload = resolve; }));
    vi.spyOn(brokerageLinkApi, "runBrokerageSync").mockResolvedValue({
      fundAccountId: "fund-taxable", providerId: "ibkr", externalAccountId: "U-1", health: "Failed", isLinked: true, isStale: true,
      lastAttemptedSyncAt: "2026-12-24T10:00:00Z", lastSuccessfulSyncAt: null, lastError: "Synthetic broker failure.", positionCount: 0,
      openOrderCount: 0, fillCount: 0, cashTransactionCount: 0, securityMissingCount: 0, warnings: [], portfolioReceived: false, activityReceived: false
    });
    await renderPortfolioScreen(<PortfolioScreen trading={trading} strategy={strategy} accounting={accounting}
      brokerageConnection={brokerageConnection} brokeragePortfolio={brokeragePortfolio} />, {
      initialEntries: ["/portfolio/brokerage-sync?positionProvider=ibkr&fundAccountId=fund-taxable"]
    });

    await userEvent.click(await screen.findByRole("button", { name: /^Sync now:/ }));
    await waitForAsyncEffects();

    expect(loadPortfolio).toHaveBeenCalledTimes(2);
    expect(screen.getByRole("group", { name: "Sync result" })).toHaveTextContent("Synthetic broker failure.");
    finishReload(brokeragePortfolio);
    await waitForAsyncEffects();
    expect(screen.getByRole("group", { name: "Sync result" })).toHaveTextContent("Synthetic broker failure.");
  });

  it("keeps the raw multi-asset coverage endpoint behind technical disclosure", async () => {
    const user = userEvent.setup();
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        multiAssetCoverage={multiAssetCoverage}
      />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );

    const coverageDetails = screen.getByText("Coverage source details").closest("details");
    expect(coverageDetails).not.toBeNull();
    const endpointLink = within(coverageDetails!).getByRole("link", { hidden: true });
    expect(coverageDetails).not.toHaveAttribute("open");
    expect(endpointLink).not.toBeVisible();
    await user.click(within(coverageDetails!).getByText("Coverage source details"));
    expect(coverageDetails).toHaveAttribute("open");
    expect(endpointLink).toBeVisible();
    expect(endpointLink).toHaveTextContent("GET /api/workstation/portfolio/multi-asset-coverage");
    expect(endpointLink).toHaveAttribute("href", "/api/workstation/portfolio/multi-asset-coverage");
  });

  it("selects live brokerage positions from the row with keyboard activation", async () => {
    const user = userEvent.setup();
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        brokerageConnection={brokerageConnection}
        brokeragePortfolio={brokeragePortfolio}
      />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );

    const msftRow = screen.getByRole("row", { name: /inspect msft brokerage live position/i });
    msftRow.focus();
    expect(msftRow).toHaveFocus();

    await user.keyboard("{Enter}");

    expect(msftRow).toHaveAttribute("aria-selected", "true");
    expect(msftRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: /msft brokerage position detail/i })).toBeInTheDocument();
  });

  it("offers a provider setup handoff when brokerage portfolio sync is unavailable", async () => {
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />, {
      initialEntries: ["/portfolio/brokerage-sync"]
    });

    const trustSnapshot = screen.getByRole("region", { name: /alpaca paper brokerage sync snapshot/i });
    expect(within(trustSnapshot).getByText(/provider setup needed/i)).toBeInTheDocument();
    expect(within(trustSnapshot).getByText(/no alpaca paper household snapshot has loaded yet/i)).toBeInTheDocument();

    const handoff = screen.getByRole("link", {
      name: /open alpaca paper provider setup from portfolio brokerage panel/i
    });
    expect(handoff).toHaveAttribute("href", "/settings#alpaca-provider-setup");
    expect(screen.getByText(/verify alpaca paper credentials before accepting brokerage portfolio state/i)).toBeInTheDocument();
  });

  it("renders portfolio and account sync warnings in the live brokerage panel", async () => {
    const warningPortfolio: BrokerageHouseholdPortfolio = {
      ...brokeragePortfolio,
      warnings: ["Portfolio sync is stale."],
      accounts: [
        { ...brokeragePortfolio.accounts[0], warnings: ["Roth IRA account sync stale."] },
        brokeragePortfolio.accounts[1]
      ]
    };

    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        brokerageConnection={brokerageConnection}
        brokeragePortfolio={warningPortfolio}
      />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );

    const warningSummary = screen.getByRole("status", { name: "2 brokerage warnings" });
    const trustSnapshot = screen.getByRole("region", { name: /alpaca paper brokerage sync snapshot/i });
    const accountDetail = screen.getByRole("region", { name: /all brokerage accounts detail/i });
    expect(within(trustSnapshot).getByText(/review sync/i)).toBeInTheDocument();
    expect(within(trustSnapshot).getByText("2 issues")).toBeInTheDocument();
    expect(within(warningSummary).getByText("Portfolio sync is stale.")).toBeInTheDocument();
    expect(within(warningSummary).getByText("Roth IRA account sync stale.")).toBeInTheDocument();
    expect(within(accountDetail).getByText(/positions table is showing all alpaca paper brokerage accounts/i)).toBeInTheDocument();
    expect(within(accountDetail).getAllByText("2 warnings").length).toBeGreaterThan(0);
    expect(screen.getByRole("row", { name: /filter brokerage positions to roth ira account/i })).toHaveClass("bg-warning/5");
  });

  it("renders the brokerage account filter as a keyboard-operable button group", async () => {
    const user = userEvent.setup();
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        brokerageConnection={brokerageConnection}
        brokeragePortfolio={brokeragePortfolio}
      />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );

    expect(screen.queryByRole("tablist", { name: /alpaca paper account filter/i })).toBeNull();
    const filter = screen.getByRole("group", { name: /alpaca paper account filter/i });
    const allButton = within(filter).getByRole("button", { name: /show all alpaca paper accounts/i });
    const rothButton = within(filter).getByRole("button", { name: /show alpaca paper roth ira account/i });
    const brokerageButton = within(filter).getByRole("button", { name: /show alpaca paper brokerage account/i });

    allButton.focus();
    expect(allButton).toHaveFocus();
    expect(allButton).toHaveAttribute("aria-pressed", "true");
    expect(allButton).toHaveAttribute("tabindex", "0");
    expect(rothButton).toHaveAttribute("tabindex", "-1");

    await user.keyboard("{ArrowRight}");
    expect(rothButton).toHaveFocus();
    expect(rothButton).toHaveAttribute("aria-pressed", "true");
    expect(allButton).toHaveAttribute("tabindex", "-1");
    expect(rothButton).toHaveAttribute("tabindex", "0");
    const rothRow = screen.getByRole("row", { name: /filter brokerage positions to roth ira account/i });
    expect(rothRow).toHaveAttribute("aria-selected", "true");
    expect(rothRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: /roth ira brokerage account detail/i })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Review sync and cash flow" })).toHaveTextContent("Alpaca Roth IRA");
    let brokerageTable = screen.getByRole("treegrid", { name: /alpaca paper current positions/i });
    expect(within(brokerageTable).getByText("AAPL")).toBeDefined();
    expect(within(brokerageTable).queryByText("MSFT")).toBeNull();

    rothButton.focus();
    await user.keyboard("{End}");
    expect(brokerageButton).toHaveFocus();
    expect(brokerageButton).toHaveAttribute("aria-pressed", "true");
    expect(rothButton).toHaveAttribute("tabindex", "-1");
    expect(brokerageButton).toHaveAttribute("tabindex", "0");
    brokerageTable = screen.getByRole("treegrid", { name: /alpaca paper current positions/i });
    expect(within(brokerageTable).getByText("MSFT")).toBeDefined();
    expect(within(brokerageTable).queryByText("AAPL")).toBeNull();
  });

  it("filters brokerage positions from the account table row with keyboard activation", async () => {
    const user = userEvent.setup();
    await renderPortfolioScreen(
      <PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)}
        trading={trading}
        strategy={strategy}
        accounting={accounting}
        brokerageConnection={brokerageConnection}
        brokeragePortfolio={brokeragePortfolio}
      />,
      { initialEntries: ["/portfolio/brokerage-sync"] }
    );

    const taxableRow = screen.getByRole("row", { name: /filter brokerage positions to brokerage account/i });
    taxableRow.focus();
    expect(taxableRow).toHaveFocus();

    await user.keyboard(" ");

    expect(taxableRow).toHaveAttribute("aria-selected", "true");
    expect(taxableRow).toHaveAttribute("aria-controls", "portfolio-brokerage-active-detail");
    expect(taxableRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("button", { name: /show alpaca paper brokerage account/i })).toHaveAttribute("aria-pressed", "true");
    const accountDetail = screen.getByRole("region", { name: /brokerage brokerage account detail/i });
    expect(within(accountDetail).getByText(/alpaca paper \/ alpaca brokerage/i)).toBeInTheDocument();
    const brokerageTable = screen.getByRole("treegrid", { name: /alpaca paper current positions/i });
    expect(within(brokerageTable).getByText("MSFT")).toBeDefined();
    expect(within(brokerageTable).queryByText("AAPL")).toBeNull();
  });

  it("renders a dedicated brokerage-sync workflow panel on the route", async () => {
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />, {
      initialEntries: ["/portfolio/brokerage-sync"]
    });

    const panel = screen.getByRole("region", { name: /brokerage sync task/i });
    expect(within(panel).getByRole("heading", { name: /brokerage sync review/i })).toBeDefined();
    expect(within(panel).getAllByText(/brokerage synced/i).length).toBeGreaterThan(0);
    expect(within(panel).getByText(/alpaca \/ paper account pa-demo/i)).toBeDefined();
    expect(within(panel).getByRole("link", { name: /open trading readiness from brokerage sync review/i })).toHaveAttribute(
      "href",
      "/trading/readiness"
    );
    expect(within(panel).getByRole("link", { name: /open trading cockpit from brokerage sync review/i })).toHaveAttribute(
      "href",
      "/trading"
    );
    expect(within(panel).getByRole("link", { name: /get \/api\/portfolio\/aggregate/i })).toBeDefined();
    expect(within(panel).getByRole("link", { name: /get \/api\/workstation\/trading\/readiness/i })).toBeDefined();
  });

  it("updates the holding detail panel from the selectable row", async () => {
    const user = userEvent.setup();
    const tradingWithTwoPositions: TradingWorkspaceResponse = {
      ...trading,
      positions: [
        trading.positions[0],
        {
          symbol: "MSFT",
          side: "Short",
          quantity: "25",
          averagePrice: "412.10",
          markPrice: "410.00",
          dayPnl: "+$52.50",
          unrealizedPnl: "+$52.50",
          exposure: "$10,250"
        }
      ]
    };

    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(tradingWithTwoPositions, strategy)} trading={tradingWithTwoPositions} strategy={strategy} accounting={accounting} />);

    const msftRow = screen.getByRole("row", { name: /inspect msft short holding/i });
    expect(msftRow).toHaveAttribute("aria-controls", "portfolio-position-detail");
    expect(msftRow).toHaveAttribute("aria-expanded", "false");
    await user.click(msftRow);

    expect(msftRow).toHaveAttribute("aria-selected", "true");
    expect(msftRow).toHaveAttribute("aria-expanded", "true");
    await inspectSelection(user, msftRow);
    expect(screen.getByRole("region", { name: /msft holding detail/i })).toBeDefined();
    expect(screen.getByText(/\$10,250 exposure with \+\$52.50 unrealized p&l/i)).toBeDefined();
    expect(screen.getByRole("link", { name: "Open asset detail for MSFT" })).toHaveAttribute(
      "href",
      "/portfolio/asset-detail?symbol=MSFT&source=portfolio"
    );
    await user.click(screen.getByText("Fixed-income actions"));
    expect(screen.getByRole("link", { name: "Open bond analytics for MSFT" })).toHaveAttribute(
      "href", "/portfolio/asset-detail?symbol=MSFT&source=portfolio&bondAction=analytics"
    );
    expect(screen.getByRole("link", { name: "Open convention migration for MSFT" })).toHaveAttribute(
      "href", "/portfolio/asset-detail?symbol=MSFT&source=portfolio&bondAction=migration"
    );
  });

  it("opens bond workflows from the selected brokerage holding's retained Security Master identity", async () => {
    const user = userEvent.setup();
    const bondPortfolio: BrokerageHouseholdPortfolio = {
      ...brokeragePortfolio,
      positions: [{ ...brokeragePortfolio.positions[0], symbol: "US-SYNTHETIC", assetClass: "bond", security: {
        securityId: "bond-held", displayName: "Synthetic Treasury", assetClass: "Bond", currency: "USD", status: "Active", primaryIdentifier: "US-SYNTHETIC", subType: "Treasury"
      } }]
    };
    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} brokeragePortfolio={bondPortfolio} />, { initialEntries: ["/portfolio/brokerage-sync"] });
    await user.click(screen.getByRole("row", { name: /inspect US-SYNTHETIC roth ira live position/i }));

    expect(screen.getByRole("link", { name: "Bond analytics" })).toHaveAttribute("href", "/accounting/security-master?securityId=bond-held&tab=evidence&bondAction=analytics");
    expect(screen.getByRole("link", { name: "Convention migration" })).toHaveAttribute("href", "/accounting/security-master?securityId=bond-held&tab=evidence&bondAction=migration");
  });

  it("updates the run evidence detail panel from the selectable row", async () => {
    const user = userEvent.setup();
    const researchWithTwoRuns: StrategyWorkspaceResponse = {
      ...strategy,
      runs: [
        strategy.runs[0],
        {
          id: "run-2",
          strategyName: "Volatility Carry",
          engine: "QuantConnect",
          mode: "backtest",
          status: "Needs Review",
          dataset: "US Options",
          window: "180d",
          pnl: "-1.2%",
          sharpe: "0.82",
          lastUpdated: "5m ago",
          notes: "Drawdown review required.",
          promotionState: null
        }
      ]
    };

    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, researchWithTwoRuns)} trading={trading} strategy={researchWithTwoRuns} accounting={accounting} />, {
      initialEntries: ["/portfolio/attribution"]
    });

    const comparison = screen.getByLabelText("Portfolio run comparison summary");
    expect(comparison).toHaveTextContent("2 strategy runs compared across 2 modes and 2 engines.");
    expect(comparison).toHaveTextContent("Best P&L");
    expect(comparison).toHaveTextContent("Weakest P&L");
    expect(comparison).toHaveTextContent("No comparable P&L values.");
    expect(comparison).toHaveTextContent("Ranking requires a shared currency and performance period.");
    expect(comparison).not.toHaveTextContent(/\+4\.2%|-1\.2%/);
    expect(comparison).toHaveTextContent("backtest, paper; Native, QuantConnect.");

    const volatilityRow = screen.getByRole("row", { name: /inspect volatility carry run evidence/i });
    expect(volatilityRow).toHaveAttribute("aria-controls", "portfolio-run-detail");
    expect(volatilityRow).toHaveAttribute("aria-expanded", "false");
    await user.click(volatilityRow);

    expect(volatilityRow).toHaveAttribute("aria-selected", "true");
    expect(volatilityRow).toHaveAttribute("aria-expanded", "true");
    const detail = screen.getByRole("region", { name: /volatility carry run detail/i });
    expect(detail).toBeDefined();
    expect(screen.getByText(/drawdown review required/i)).toBeDefined();
    expect(within(detail).getAllByText("Needs Review").length).toBeGreaterThan(0);
    expect(within(detail).getByRole("heading", { name: "Strategy run Volatility Carry" })).toBeInTheDocument();
    const runReference = within(detail).getByText("run-2");
    expect(runReference).not.toBeVisible();
    const technicalDetails = within(detail).getByText("Technical details").closest("details");
    expect(technicalDetails).not.toHaveAttribute("open");
    await user.click(within(detail).getByText("Technical details"));
    expect(technicalDetails).toHaveAttribute("open");
    expect(runReference).toBeVisible();
    expect(within(detail).getByRole("button", { name: "Copy Run ID" })).toBeInTheDocument();
    expect(within(detail).getByRole("link", { name: "Open Volatility Carry evidence packet" }))
      .toHaveAttribute("href", "/reporting/evidence?subjectKind=strategy-run&subjectId=run-2");
  });

  it("loads shared selected-run portfolio drill-in evidence on demand", async () => {
    vi.spyOn(api, "getRunAttribution").mockResolvedValue({
      runId: "run-1",
      mode: "Paper",
      totalRealizedPnl: 120,
      totalUnrealizedPnl: 80,
      totalCommissions: 5,
      bySymbol: []
    });
    vi.spyOn(api, "getRunEquityCurve").mockResolvedValue({
      runId: "run-1",
      initialEquity: 100000,
      finalEquity: 101250,
      maxDrawdown: 1250,
      maxDrawdownPercent: 0.0125,
      maxDrawdownRecoveryDays: 3,
      sharpeRatio: 1.41,
      sortinoRatio: 1.8,
      points: [
        { date: "2026-05-01", totalEquity: 100000, cash: 50000, dailyReturn: 0, drawdownFromPeak: 0, drawdownFromPeakPercent: 0 }
      ]
    });
    vi.spyOn(api, "getRunCashFlows").mockResolvedValue({
      runId: "run-1",
      asOf: "2026-05-07T12:00:00Z",
      currency: "USD",
      totalEntries: 2,
      totalInflows: 1500,
      totalOutflows: 300,
      netCashFlow: 1200,
      entries: [],
      ladder: {
        asOf: "2026-05-07T12:00:00Z",
        currency: "USD",
        bucketDays: 7,
        totalProjectedInflows: 1500,
        totalProjectedOutflows: 300,
        netPosition: 1200,
        buckets: []
      }
    });
    vi.spyOn(api, "getRunFills").mockResolvedValue({
      runId: "run-1",
      mode: "Paper",
      totalFills: 2,
      totalCommissions: 5,
      fills: [],
      fillRowsRetained: true,
      retainedFillCount: 2
    });
    const user = userEvent.setup();

    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />, {
      initialEntries: ["/portfolio/attribution"]
    });

    await user.click(screen.getByRole("button", { name: "Load portfolio drill-in evidence for Mean Reversion" }));

    const drillIn = await screen.findByLabelText("Selected run portfolio drill-in evidence");
    expect(drillIn).toHaveTextContent("4/4 drill-in evidence slices loaded for Mean Reversion.");
    expect(screen.queryByLabelText("Figure comparison note")).not.toBeInTheDocument();
    expect(drillIn).toHaveTextContent("Realized +120; unrealized +80");
    expect(drillIn).toHaveTextContent("1.25%");
    expect(drillIn).toHaveTextContent("+1,200");
    expect(api.getRunAttribution).toHaveBeenCalledWith("run-1", expect.any(AbortSignal));
    expect(api.getRunEquityCurve).toHaveBeenCalledWith("run-1", expect.any(AbortSignal));
    expect(api.getRunCashFlows).toHaveBeenCalledWith("run-1", expect.any(AbortSignal));
    expect(api.getRunFills).toHaveBeenCalledWith("run-1", undefined, expect.any(AbortSignal));
  });

  it("tells the operator a research run's fill rows were not retained", async () => {
    vi.spyOn(api, "getRunAttribution").mockResolvedValue({
      runId: "run-1",
      mode: "Paper",
      totalRealizedPnl: 120,
      totalUnrealizedPnl: 80,
      totalCommissions: 5,
      bySymbol: []
    });
    vi.spyOn(api, "getRunEquityCurve").mockResolvedValue({
      runId: "run-1",
      initialEquity: 100000,
      finalEquity: 101250,
      maxDrawdown: 1250,
      maxDrawdownPercent: 0.0125,
      maxDrawdownRecoveryDays: 3,
      sharpeRatio: 1.41,
      sortinoRatio: 1.8,
      points: [
        { date: "2026-05-01", totalEquity: 100000, cash: 50000, dailyReturn: 0, drawdownFromPeak: 0, drawdownFromPeakPercent: 0 }
      ]
    });
    vi.spyOn(api, "getRunCashFlows").mockResolvedValue({
      runId: "run-1",
      asOf: "2026-05-07T12:00:00Z",
      currency: "USD",
      totalEntries: 2,
      totalInflows: 1500,
      totalOutflows: 300,
      netCashFlow: 1200,
      entries: [],
      ladder: {
        asOf: "2026-05-07T12:00:00Z",
        currency: "USD",
        bucketDays: 7,
        totalProjectedInflows: 1500,
        totalProjectedOutflows: 300,
        netPosition: 1200,
        buckets: []
      }
    });
    vi.spyOn(api, "getRunFills").mockResolvedValue({
      runId: "run-1",
      mode: "Backtest",
      totalFills: 1200,
      totalCommissions: 480,
      fills: [],
      fillRowsRetained: false,
      retainedFillCount: 1200
    });
    const user = userEvent.setup();

    await renderPortfolioScreen(<PortfolioScreen portfolio={portfolioFromTrading(trading, strategy)} trading={trading} strategy={strategy} accounting={accounting} />, {
      initialEntries: ["/portfolio/attribution"]
    });

    await user.click(screen.getByRole("button", { name: "Load portfolio drill-in evidence for Mean Reversion" }));

    const drillIn = await screen.findByLabelText("Selected run portfolio drill-in evidence");
    const tradeEvidence = await within(drillIn).findByLabelText("Recent trade evidence");
    expect(tradeEvidence).toHaveTextContent("Fill rows not retained for this research run (1200 fills).");
    expect(drillIn).toHaveTextContent("Run-level commissions 480.");
  });

  it.each([
    { sharpeMethodology: null, expectedSharpe: "Not available" },
    { sharpeMethodology: "Annualized daily excess returns", expectedSharpe: "1.41" }
  ])("charts retained daily returns and shows Sharpe $expectedSharpe for the reported method", async ({ sharpeMethodology, expectedSharpe }) => {
    vi.spyOn(api, "getRunAttribution").mockResolvedValue({
      runId: "run-1",
      mode: "Paper",
      totalRealizedPnl: 120,
      totalUnrealizedPnl: 80,
      totalCommissions: 5,
      bySymbol: []
    });
    vi.spyOn(api, "getRunEquityCurve").mockResolvedValue({
      runId: "run-1",
      initialEquity: 100000,
      finalEquity: 101900,
      maxDrawdown: 800,
      maxDrawdownPercent: 0.008,
      maxDrawdownRecoveryDays: 2,
      sharpeRatio: 1.41,
      sharpeMethodology,
      sortinoRatio: 1.8,
      points: [
        { date: "2026-05-01", totalEquity: 100000, cash: 50000, dailyReturn: 0, drawdownFromPeak: 0, drawdownFromPeakPercent: 0 },
        { date: "2026-05-02", totalEquity: 101200, cash: 50000, dailyReturn: 0.012, drawdownFromPeak: 0, drawdownFromPeakPercent: 0 },
        { date: "2026-05-03", totalEquity: 100390, cash: 50000, dailyReturn: -0.008, drawdownFromPeak: 810, drawdownFromPeakPercent: 0.008 },
        { date: "2026-05-04", totalEquity: 102398, cash: 50000, dailyReturn: 0.02, drawdownFromPeak: 0, drawdownFromPeakPercent: 0 },
        { date: "2026-05-05", totalEquity: 101886, cash: 50000, dailyReturn: -0.005, drawdownFromPeak: 512, drawdownFromPeakPercent: 0.005 }
      ]
    });
    vi.spyOn(api, "getRunCashFlows").mockResolvedValue({
      runId: "run-1",
      asOf: "2026-05-07T12:00:00Z",
      currency: "USD",
      totalEntries: 0,
      totalInflows: 0,
      totalOutflows: 0,
      netCashFlow: 0,
      entries: [],
      ladder: {
        asOf: "2026-05-07T12:00:00Z",
        currency: "USD",
        bucketDays: 7,
        totalProjectedInflows: 0,
        totalProjectedOutflows: 0,
        netPosition: 0,
        buckets: []
      }
    });
    vi.spyOn(api, "getRunFills").mockResolvedValue({
      runId: "run-1",
      mode: "Paper",
      totalFills: 0,
      totalCommissions: 0,
      fills: [],
      fillRowsRetained: true,
      retainedFillCount: 0
    });
    const user = userEvent.setup();

    const live = { ...portfolioWithCurrentMarks, runs: portfolioFromTrading(trading, strategy).runs };
    await renderPortfolioScreen(<PortfolioScreen portfolio={live} trading={trading} strategy={strategy} accounting={accounting} />, {
      initialEntries: ["/portfolio/attribution"]
    });

    await user.click(screen.getByRole("button", { name: "Load portfolio drill-in evidence for Mean Reversion" }));

    // Equity/drawdown curve renders for a multi-point profile.
    const equityChart = await screen.findByRole("img", { name: "Equity and drawdown curve for Mean Reversion" });
    const drillIn = screen.getByLabelText("Selected run portfolio drill-in evidence");
    const sharpeReadout = within(drillIn).getByText("Sharpe").parentElement!;
    expect(within(sharpeReadout).getByText(expectedSharpe)).toBeVisible();
    if (sharpeMethodology) expect(drillIn).toHaveTextContent(sharpeMethodology);
    const comparison = screen.getByLabelText("Figure comparison note");
    expect(comparison).toHaveTextContent("10200.00 USD");
    expect(comparison).toHaveTextContent(observedAtUtc);
    expect(comparison).toHaveTextContent("comparison context is incomplete");
    expect(equityChart).toHaveAccessibleDescription(/5 points from 2026-05-01 to 2026-05-05\. Final equity 101,900, maximum drawdown -0\.80%\./);
    // The same points are available to assistive technology as a hidden table, and the
    // crosshair slider is exposed beside (not inside) the image.
    const equityTable = screen.getByRole("table", { name: "Equity and drawdown by date for Mean Reversion" });
    expect(within(equityTable).getByRole("row", { name: "2026-05-03 100,390 -0.80%" })).toBeDefined();
    expect(equityChart.contains(within(screen.getByRole("region", { name: "Run equity and drawdown inspector" })).getByRole("slider"))).toBe(false);

    // The daily-return distribution reuses the same fetched points — no extra request — and
    // surfaces the signed histogram with mean, best, worst, and positive-day readouts. Scope the
    // readout assertions to the distribution card so a matching value elsewhere (e.g. the equity
    // card's max-drawdown readout) cannot satisfy them.
    const distribution = await screen.findByRole("img", { name: "Daily return distribution for Mean Reversion" });
    expect(distribution).toHaveAccessibleDescription(/daily returns\. Mean \+0\.38%, best \+2\.00%, worst -0\.80%/);
    // The card is the nearest ancestor that carries the card title; chart markup depth may change.
    let distributionCard = distribution.parentElement!;
    while (!within(distributionCard).queryByText("Daily return distribution")) distributionCard = distributionCard.parentElement!;
    expect(within(distributionCard).getByText("Daily return distribution")).toBeDefined();
    expect(within(distributionCard).getByText("+0.38%")).toBeDefined();
    expect(within(distributionCard).getByText("+2.00%", { selector: "dd" })).toBeDefined();
    expect(within(distributionCard).getByText("-0.80%", { selector: "dd" })).toBeDefined();
    // The bars are readable without the picture.
    const buckets = within(distributionCard).getByRole("table", { name: "Daily return distribution for Mean Reversion data" });
    expect(within(buckets).getAllByRole("row").slice(1).reduce((days, row) => days + Number(within(row).getAllByRole("cell").at(-1)!.textContent), 0)).toBe(5);
  });
});

function portfolioFromTrading(value: TradingWorkspaceResponse, strategyWorkspace: StrategyWorkspaceResponse | null): PortfolioWorkspaceResponse;
function portfolioFromTrading(value: null, strategyWorkspace: StrategyWorkspaceResponse | null): null;
function portfolioFromTrading(value: TradingWorkspaceResponse | null, strategyWorkspace: StrategyWorkspaceResponse | null): PortfolioWorkspaceResponse | null {
  return value ? { metrics: [], positions: value.positions, risk: value.risk, brokerage: value.brokerage, runs: (strategyWorkspace?.runs ?? []).map(({ id, ...run }) => ({ ...run, runId: id, promotionState: run.promotionState ?? null })), cashFlow: null } : null;
}
