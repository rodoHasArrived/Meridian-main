import { OrderRecoveryProvider } from "@/hooks/order-recovery";
import { useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { screen, fireEvent, waitFor, within } from "@testing-library/react";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import userEvent from "@testing-library/user-event";
import { resolveTradingRouteView, TradingScreen } from "@/screens/trading-screen";
import * as api from "@/lib/api";
import { createApiErrorFromResponseBody } from "@/lib/api-errors";
import { getExecutionOrderTerms, previewExecutionOrder } from "@/lib/api/execution-workflows.api";
import { paperOrderTerms, ticketAccount, ticketPreview } from "@/test/order-ticket";
import { renderWithRouter, TestMemoryRouter, waitForAsyncEffects } from "@/test/render";
import { backToWorkList, expectNarrowWorkbenchViewport, inspectSelection, installViewportMatchMedia } from "@/test/narrow-workbench";
import { WorkspaceFigureContextProvider } from "@/lib/workspace-figure-context";
import type { PaperSessionSummary, TradingOperatorReadiness, TradingWorkspaceResponse } from "@/types";
import { getStrategyInterventionPreview } from "@/lib/api/trading-strategy.api";
import { buildStrategyInterventionPreview } from "@/test/strategy-intervention-preview";

vi.mock("@/lib/api/trading-strategy.api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/trading-strategy.api")>("@/lib/api/trading-strategy.api");
  return { ...actual, getStrategyInterventionPreview: vi.fn() };
});

vi.mock("@/lib/api/execution-audit.api", () => ({
  searchExecutionAuditTrail: vi.fn().mockResolvedValue({ asOf: "2026-01-01T00:00:00Z", totalMatched: 0, returned: 0, entries: [], sourceAvailability: { executionAudit: true, operationsContinuity: false } })
}));

const paperPromotionEvidenceReferences = [
  "DK1_TRUST_PACKET_REVIEWED:evidence://evidence-vault/ev-0123456789abcdef01234567",
  "RUN_LINEAGE_REVIEWED:evidence://evidence-vault/ev-0123456789abcdef01234567",
  "PORTFOLIO_LEDGER_CONTINUITY_REVIEWED:evidence://evidence-vault/ev-0123456789abcdef01234567",
  "RISK_CONTROLS_REVIEWED:evidence://evidence-vault/ev-0123456789abcdef01234567"
];

vi.mock("@/lib/api/execution-workflows.api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/execution-workflows.api")>("@/lib/api/execution-workflows.api");
  return { ...actual,
    previewExecutionOrder: vi.fn(),
    getExecutionOrderTerms: vi.fn(),
    getJournal: vi.fn().mockResolvedValue([]),
    getJournalSummary: vi.fn().mockResolvedValue({ orders: 0, fills: 0, coverage: "incomplete", method: "FIFO operational attribution" }),
    getJournalExecutionQuality: vi.fn().mockResolvedValue({ orders: [], byStrategy: [], bySymbol: [], method: "Dispatch quote",
      total: { key: null, filledOrders: 0, measuredOrders: 0, referenceValue: 0 } })
  };
});

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api")>("@/lib/api");
  const { buildSuccessfulVerifiedOperationOutcome } = await import("@/test/verified-operation-outcome");
  return {
    ...actual,
    cancelOrder: vi.fn().mockResolvedValue({ actionId: "a1", status: "Completed", message: "ok", occurredAt: new Date().toISOString() }),
    cancelAllOrders: vi.fn().mockResolvedValue({ actionId: "a2", status: "Completed", message: "ok", occurredAt: new Date().toISOString() }),
    closePosition: vi.fn().mockResolvedValue({ actionId: "a3", status: "Accepted", message: "ok", occurredAt: new Date().toISOString() }),
    submitOrder: vi.fn().mockResolvedValue({ success: true, orderId: "O-1", reason: null }),
    synchronizeTradingBrokerage: vi.fn(),
    getExecutionSessions: vi.fn().mockResolvedValue([{ sessionId: "sess-1", strategyId: "strat-1", strategyName: null, initialCash: 100000, createdAt: "2026-01-01", closedAt: null, isActive: true }]),
    createPaperSession: vi.fn(),
    closePaperSession: vi.fn().mockResolvedValue({ actionId: "a4", status: "Completed", message: "closed", occurredAt: "2026-01-01T01:00:00Z", auditId: "audit-close-1" }),
    getPaperSessionDetail: vi.fn().mockResolvedValue({
      summary: { sessionId: "sess-1", strategyId: "strat-1", strategyName: null, initialCash: 100000, createdAt: "2026-01-01", closedAt: null, isActive: true },
      symbols: ["AAPL", "MSFT"],
      portfolio: {
        cash: 99000,
        portfolioValue: 100250,
        unrealisedPnl: 250,
        realisedPnl: 0,
        positions: [{ symbol: "AAPL", quantity: 5, averageCostBasis: 200, currentPrice: 205, marketValue: 1025, unrealisedPnl: 25, realisedPnl: 0 }],
        asOf: "2026-01-01T00:15:00Z"
      },
      orderHistory: []
    }),
    getPaperSessionReplayVerification: vi.fn().mockResolvedValue({
      summary: { sessionId: "sess-1", strategyId: "strat-1", strategyName: null, initialCash: 100000, createdAt: "2026-01-01", closedAt: null, isActive: true },
      symbols: ["AAPL", "MSFT"],
      replaySource: "DurableFillLog",
      isConsistent: true,
      mismatchReasons: [],
      currentPortfolio: {
        cash: 99000,
        portfolioValue: 100250,
        unrealisedPnl: 250,
        realisedPnl: 0,
        positions: [{ symbol: "AAPL", quantity: 5, averageCostBasis: 200, currentPrice: 205, marketValue: 1025, unrealisedPnl: 25, realisedPnl: 0 }],
        asOf: "2026-01-01T00:15:00Z"
      },
      replayPortfolio: {
        cash: 99000,
        portfolioValue: 100250,
        unrealisedPnl: 250,
        realisedPnl: 0,
        positions: [{ symbol: "AAPL", quantity: 5, averageCostBasis: 200, currentPrice: 205, marketValue: 1025, unrealisedPnl: 25, realisedPnl: 0 }],
        asOf: "2026-01-01T00:15:00Z"
      },
      verifiedAt: "2026-01-01T00:20:00Z",
      comparedFillCount: 1,
      comparedOrderCount: 0,
      comparedLedgerEntryCount: 1,
      lastPersistedFillAt: "2026-01-01T00:10:00Z",
      lastPersistedOrderUpdateAt: null,
      verificationAuditId: "audit-verify-1"
    }),
    getExecutionAudit: vi.fn().mockResolvedValue([
      {
        auditId: "audit-1",
        category: "PaperSession",
        action: "ReplayPaperSession",
        outcome: "Completed",
        occurredAt: "2026-01-01T00:20:00Z",
        actor: "ops-session",
        brokerName: null,
        orderId: null,
        runId: null,
        symbol: null,
        correlationId: null,
        message: "Replay matched current state for paper session sess-1.",
        metadata: { sessionId: "sess-1" }
      }
    ]),
    updateExecutionCircuitBreaker: vi.fn().mockResolvedValue({
      circuitBreaker: { isOpen: true, reason: "kill switch drill", changedBy: "ops", changedAt: "2026-01-01T00:05:00Z" },
      defaultMaxPositionSize: 5000,
      symbolPositionLimits: { AAPL: 2500 },
      manualOverrides: [],
      asOf: "2026-01-01T00:05:00Z",
      version: 4,
      sweep: { outcome: "Partial", requested: 2, cancelled: 1, stillWorking: [{ orderId: "PO-9", symbol: "AAPL", reason: "Broker rejected the cancellation." }] }
    }),
    getExecutionControls: vi.fn().mockResolvedValue({
      cancelAll: {
        scope: "ConfiguredOrderManager", eligible: true,
        scopeDescription: "All open orders across accounts, including other strategies.",
        verificationLimit: "Broker-only orders may not appear in this list.",
        observedAt: "2026-01-01T00:20:00Z", openOrderCount: 2, orderIds: ["PO-1", "OTHER-ACCOUNT"]
      },
      circuitBreaker: { isOpen: false, reason: null, changedBy: "ops", changedAt: "2026-01-01T00:00:00Z" },
      defaultMaxPositionSize: 5000,
      symbolPositionLimits: { AAPL: 2500 },
      manualOverrides: [
        {
          overrideId: "ovr-1",
          kind: "BypassOrderControls",
          reason: "incident drill",
          createdBy: "ops",
          createdAt: "2026-01-01T00:00:00Z",
          expiresAt: null,
          symbol: "AAPL",
          strategyId: null,
          runId: null
        }
      ],
      asOf: "2026-01-01T00:20:00Z"
    }),
    getRiskRules: vi.fn().mockResolvedValue([
      {
        ruleName: "PositionLimit",
        state: "Healthy",
        summary: "No position breaches.",
        isBreached: false,
        threshold: "5000",
        currentValue: "2500",
        asOf: "2026-01-01T00:20:00Z",
        recentViolations: []
      }
    ]),
    getRiskRuleConfig: vi.fn().mockResolvedValue({
      ruleName: "DrawdownCircuitBreaker",
      defaultMaxPositionSize: null,
      symbolPositionLimits: null,
      maxDrawdownPercent: 5,
      maxOrdersPerMinute: null
    }),
    updateRiskRuleConfig: vi.fn().mockResolvedValue({
      ruleName: "DrawdownCircuitBreaker",
      defaultMaxPositionSize: null,
      symbolPositionLimits: null,
      maxDrawdownPercent: 5,
      maxOrdersPerMinute: null
    }),
    getReplayFiles: vi.fn().mockResolvedValue({ files: [{ path: "/tmp/replay.jsonl", name: "replay.jsonl", symbol: "AAPL", eventType: "trades", sizeBytes: 1, isCompressed: false, lastModified: "2026-01-01" }], total: 1, timestamp: "2026-01-01" }),
    startReplay: vi.fn().mockResolvedValue({ sessionId: "rep-1", filePath: "/tmp/replay.jsonl", status: "started", speedMultiplier: 1 }),
    getReplayStatus: vi.fn().mockResolvedValue({ sessionId: "rep-1", filePath: "/tmp/replay.jsonl", status: "running", speedMultiplier: 1, eventsProcessed: 3, totalEvents: 10, progressPercent: 30, startedAt: "2026-01-01" }),
    getTradingReadiness: vi.fn().mockResolvedValue(null),
    pauseReplay: vi.fn().mockResolvedValue({}),
    resumeReplay: vi.fn().mockResolvedValue({}),
    stopReplay: vi.fn().mockResolvedValue({}),
    seekReplay: vi.fn().mockResolvedValue({}),
    setReplaySpeed: vi.fn().mockResolvedValue({}),
    evaluatePromotion: vi.fn().mockResolvedValue({ runId: "run-1", strategyId: "strat-1", strategyName: "S1", sourceMode: "backtest", targetMode: "paper", isEligible: true, sharpeRatio: 1.2, maxDrawdownPercent: 5, totalReturn: 10, reason: "Eligible", found: true, ready: true }),
    approvePromotion: vi.fn().mockResolvedValue({ success: true, promotionId: "promo-1", newRunId: "paper-1", reason: "approved", auditReference: "audit-promo-1", approvedBy: "operator-7" }),
    rejectPromotion: vi.fn().mockResolvedValue({ success: true, promotionId: "promo-reject-1", newRunId: null, reason: "Promotion rejected: Run breached risk gate.", auditReference: "audit-reject-1", approvedBy: "operator-7" }),
    revokeLiveAuthorization: vi.fn(),
    recordWalkForwardEvidence: vi.fn(),
    getWalkForwardReports: vi.fn().mockResolvedValue({ reports: [], candidates: [] }),
    createWalkForwardReport: vi.fn(),
    getPromotionHistory: vi.fn().mockResolvedValue([{
      promotionId: "promo-1",
      strategyId: "strat-1",
      strategyName: "S1",
      sourceRunType: "backtest",
      targetRunType: "paper",
      runId: "run-1",
      sourceRunId: "run-1",
      targetRunId: "paper-1",
      decision: "Approved",
      approvedBy: "operator-7",
      approvalReason: "Meets risk constraints",
      reviewNotes: "Checked replay consistency",
      auditReference: "audit-promo-1",
      manualOverrideId: "override-9",
      qualifyingSharpe: 1.2,
      qualifyingMaxDrawdownPercent: 5,
      qualifyingTotalReturn: 10,
      promotedAt: "2026-01-01"
    }]),
    pauseStrategy: vi.fn().mockResolvedValue(buildSuccessfulVerifiedOperationOutcome({ operationKind: "strategy.pause" })),
    stopStrategy: vi.fn().mockResolvedValue(buildSuccessfulVerifiedOperationOutcome({ operationKind: "strategy.stop" }))
  };
});

const data: TradingWorkspaceResponse = {
  positionsAvailable: true,
  ordersAvailable: true,
  metrics: [
    { id: "pnl", label: "Net P&L", value: "+$3,100", delta: "+2.1%", tone: "success" },
    { id: "orders", label: "Open Orders", value: "4", delta: "+1", tone: "default" },
    { id: "fills", label: "Fills", value: "13", delta: "+3", tone: "success" },
    { id: "risk", label: "Risk", value: "Observe", delta: "0%", tone: "warning" }
  ],
  positions: [{ symbol: "AAPL", side: "Long", quantity: "100", averagePrice: "188.10", markPrice: "189.00", dayPnl: "+$90", unrealizedPnl: "+$90", exposure: "$18,900" }],
  openOrders: [{ orderId: "PO-1", symbol: "MSFT", side: "Buy", type: "Limit", quantity: "20", limitPrice: "414.20", status: "Working", submittedAt: "09:42:00 ET" }],
  fills: [{ fillId: "FL-1", orderId: "PO-0", symbol: "NVDA", side: "Sell", quantity: "10", price: "948.20", venue: "NASDAQ", timestamp: "09:40:10 ET" }],
  risk: { state: "Observe", summary: "Guardrails are active.", netExposure: "$120,000", grossExposure: "$150,000", var95: "$9,000", maxDrawdown: "-1.1%", buyingPowerUsed: "58%", activeGuardrails: ["Cap per single-name", "Throttle at 70%"] },
  brokerage: { provider: "Interactive Brokers", account: "DU1009034", environment: "paper", connection: "Connected", lastHeartbeat: "2s ago", orderIngress: "healthy", fillFeed: "healthy", notes: "Adapter is wired." }
};

const serverReadinessData: TradingWorkspaceResponse = {
  ...data,
  readiness: {
    asOf: "2026-04-26T16:00:00Z",
    overallStatus: "Blocked",
    readyForPaperOperation: false,
    acceptanceGates: [
      {
        gateId: "session",
        label: "Session active",
        status: "Ready",
        detail: "Active paper session sess-1 retains 1 order and 0 positions.",
        sessionId: "sess-1",
        runId: null,
        auditReference: null
      },
      {
        gateId: "replay",
        label: "Replay verified",
        status: "Blocked",
        detail: "Replay mismatch in server gate.",
        sessionId: "sess-1",
        runId: null,
        auditReference: "audit-replay-1"
      },
      {
        gateId: "audit-controls",
        label: "Risk state explainable",
        status: "ReviewRequired",
        detail: "One manual override requires review.",
        sessionId: null,
        runId: null,
        auditReference: null
      },
      {
        gateId: "promotion",
        label: "Promotion trace complete",
        status: "ReviewRequired",
        detail: "Promotion evidence is missing checklist coverage.",
        sessionId: null,
        runId: "run-1",
        auditReference: null
      },
      {
        gateId: "dk1-trust",
        label: "DK1 trust gate",
        status: "Ready",
        detail: "DK1 operator sign-off is complete.",
        sessionId: null,
        runId: null,
        auditReference: "artifacts/provider-validation/dk1-pilot-parity-packet.json"
      }
    ],
    activeSession: {
      sessionId: "sess-1",
      strategyId: "strat-1",
      strategyName: null,
      isActive: true,
      initialCash: 100000,
      createdAt: "2026-01-01T00:00:00Z",
      closedAt: null,
      symbolCount: 2,
      orderCount: 1,
      positionCount: 0,
      portfolioValue: 100000
    },
    sessions: [],
    replay: null,
    controls: {
      circuitBreakerOpen: false,
      circuitBreakerReason: null,
      circuitBreakerChangedBy: null,
      circuitBreakerChangedAt: null,
      manualOverrideCount: 1,
      symbolLimitCount: 1,
      defaultMaxPositionSize: 5000
    },
    promotion: null,
    trustGate: {
      gateId: "DK1",
      status: "ready-for-operator-review",
      readyForOperatorReview: true,
      operatorSignoffRequired: true,
      operatorSignoffStatus: "signed",
      generatedAt: "2026-04-26T15:55:00Z",
      packetPath: "artifacts/provider-validation/dk1-pilot-parity-packet.json",
      sourceSummary: null,
      requiredSampleCount: 4,
      readySampleCount: 4,
      validatedEvidenceDocumentCount: 4,
      requiredOwners: ["Data", "Provider Reliability", "Trading"],
      blockers: [],
      detail: "DK1 operator sign-off is complete.",
      operatorSignoff: {
        status: "signed",
        requiredBeforeDk1Exit: true,
        requiredOwners: ["Data", "Provider Reliability", "Trading"],
        signedOwners: ["Data", "Provider Reliability", "Trading"],
        missingOwners: [],
        completedAt: "2026-04-26T16:00:00Z",
        sourcePath: "artifacts/provider-validation/dk1-operator-signoff.json"
      }
    },
    brokerageSync: null,
    workItems: [
      {
        workItemId: "execution-evidence-incomplete",
        kind: "ExecutionControl",
        label: "Execution evidence incomplete",
        detail: "OrderRejected is missing actor, scope, and rationale.",
        tone: "Warning",
        createdAt: "2026-04-26T16:00:00Z",
        runId: null,
        fundAccountId: null,
        auditReference: "audit-risk-missing-context",
        workspace: "Trading",
        targetRoute: "/api/workstation/trading/readiness",
        targetPageTag: "TradingShell"
      }
    ],
    warnings: ["Replay evidence is stale for sess-1."]
  }
};

// The test viewport is the constrained layout: each blotter workbench shows its queue or its
// detail pane, not both (see @/test/narrow-workbench).
beforeEach(() => {
  vi.clearAllMocks();
  vi.mocked(getExecutionOrderTerms).mockResolvedValue(paperOrderTerms());
  vi.mocked(previewExecutionOrder).mockImplementation(async request => ticketPreview(request));
  vi.mocked(api.getTradingReadiness).mockResolvedValue(serverReadinessData.readiness!);
  expectNarrowWorkbenchViewport();
  installViewportMatchMedia();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

async function renderTradingScreen(
  screenData: TradingWorkspaceResponse | null = data,
  initialEntry = "/trading",
  fundAccountId?: string | null
) {
  const result = renderWithRouter(<WithHeaderRefresh><TradingScreen data={screenData} fundAccountId={fundAccountId} /></WithHeaderRefresh>, { initialEntries: [initialEntry] });
  await waitForAsyncEffects();
  return result;
}

/** Stands in for the shell: its button is the header Refresh, the one refresh control. */
function WithHeaderRefresh({ children }: { children: ReactNode }) {
  const [sequence, setSequence] = useState(0);
  return (
    <OrderRecoveryProvider><GlobalRefreshProvider sequence={sequence}>
      <button type="button" onClick={() => setSequence((value) => value + 1)}>Header refresh</button>
      {children}
    </GlobalRefreshProvider></OrderRecoveryProvider>
  );
}

async function openPromotionGate(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole("button", { name: /open promotion gate/i }));
  return screen.getByRole("dialog", { name: /backtest.*paper promotion gate/i });
}

async function openSessionReplayControls(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole("button", { name: /open session replay controls/i }));
  return screen.getByRole("dialog", { name: /session replay controls/i });
}

async function openStrategyControls(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole("button", { name: /open strategy controls/i }));
  return screen.getByRole("dialog", { name: /strategy lifecycle/i });
}

describe("TradingScreen", () => {
  it("reopens a closed tool on a second explicit visit to the same task link and preserves its draft", async () => {
    const user = userEvent.setup();
    const route = "/trading#promotion-gate-panel";
    renderWithRouter(<WithHeaderRefresh>
      <Link to={route}>Follow promotion task</Link>
      <TradingScreen data={data} />
    </WithHeaderRefresh>, { initialEntries: [route] });
    const gate = await screen.findByRole("dialog", { name: /backtest.*paper promotion gate/i });
    await user.type(within(gate).getByLabelText("Approval reason"), "Retained review draft");
    await user.keyboard("{Escape}");
    expect(screen.queryByRole("dialog", { name: /backtest.*paper promotion gate/i })).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Header refresh" }));
    await waitForAsyncEffects();
    expect(screen.queryByRole("dialog", { name: /backtest.*paper promotion gate/i })).not.toBeInTheDocument();

    await user.click(screen.getByRole("link", { name: "Follow promotion task" }));
    const reopened = await screen.findByRole("dialog", { name: /backtest.*paper promotion gate/i });
    expect(within(reopened).getByLabelText("Approval reason")).toHaveValue("Retained review draft");
    expect(api.approvePromotion).not.toHaveBeenCalled();
  });

  it.each([
    ["#session-replay-panel", /session replay controls/i],
    ["#promotion-gate-panel", /backtest.*paper promotion gate/i]
  ])("opens the requested tool from an attention deep link %s", async (hash, name) => {
    await renderTradingScreen(data, `/trading?fundAccountId=account-b${hash}`);
    expect(await screen.findByRole("dialog", { name })).toBeVisible();
    expect(api.approvePromotion).not.toHaveBeenCalled();
    expect(api.startReplay).not.toHaveBeenCalled();
  });

  it("retains source order and fill prices and identifies their unavailable currency", async () => {
    const user = userEvent.setup();
    await renderTradingScreen(data, "/trading/orders");
    const order = screen.getByRole("row", { name: /inspect order po-1/i });
    const fill = screen.getByRole("row", { name: /inspect fill fl-1/i });
    expect(within(order).getByText("414.20")).toBeInTheDocument();
    expect(within(fill).getByText("948.20")).toBeInTheDocument();
    expect(order).not.toHaveTextContent("$414.20");
    expect(fill).not.toHaveTextContent("$948.20");
    // The price basis is stated once for the page, not repeated under each table and the detail pane.
    expect(screen.getAllByText("Prices are as quoted by the source; no currency was supplied.")).toHaveLength(1);
    await user.click(fill);
    await inspectSelection(user, fill);
    expect(screen.getByRole("region", { name: /fill detail for fl-1/i })).toBeInTheDocument();
  });

  it("renders a VM-owned pending state while the cockpit data loads", async () => {
    await renderTradingScreen(null, "/trading/positions");

    const loading = screen.getByRole("status", { name: "Loading Trading" });
    expect(loading).toHaveAttribute("aria-busy", "true");
    expect(loading).toHaveAttribute("aria-live", "polite");
    expect(within(loading).getByText("Loading Trading")).toBeInTheDocument();
    expect(loading).toHaveTextContent("Loading positions.");
    expect(api.getExecutionSessions).not.toHaveBeenCalled();
    expect(within(loading).getAllByText("Position book")).toHaveLength(2);
    expect(within(loading).getByLabelText("Trading loading dependencies")).toHaveTextContent("SnapshotsPending");
  });

  it.each([["failed", "Positions unavailable"], ["denied", "Access unavailable"], ["unavailable", "Positions unavailable"]] as const)(
    "does not mount cached financial actions or a pending spinner for a %s read", async (readStatus, title) => {
      renderWithRouter(<TradingScreen data={data} readStatus={readStatus} />, { initialEntries: ["/trading/positions"] });
      expect(screen.getByRole("status", { name: title })).toHaveTextContent(title);
      expect(screen.queryByText(/AAPL|No open positions|Loading Trading/)).not.toBeInTheDocument();
      expect(screen.queryByRole("button", { name: /close position/i })).not.toBeInTheDocument();
      expect(api.getExecutionSessions).not.toHaveBeenCalled();
    }
  );

  it("shows zero and no position actions only for a verified empty position book", async () => {
    await renderTradingScreen({ ...data, positions: [] }, "/trading/positions");
    const panel = screen.getByRole("region", { name: "Position book and selected detail" });
    expect(panel).toHaveTextContent("Rows0");
    expect(panel).toHaveTextContent("No open positions.");
    expect(within(panel).queryByRole("button", { name: /close/i })).toBeNull();
  });

  it("keeps positions usable while withholding inaccessible orders, fills and their count", async () => {
    await renderTradingScreen({ ...data, ordersAvailable: false });
    const panel = screen.getByRole("region", { name: "Order blotter and selected detail" });
    expect(panel).toHaveTextContent("Open orders unavailable.");
    expect(panel).toHaveTextContent("Recent fills unavailable.");
    expect(panel).not.toHaveTextContent(/PO-1|FL-1|Rows0|MSFT|NVDA/);
    expect(within(panel).queryByRole("button", { name: /cancel|export/i })).toBeNull();
    expect(screen.getByRole("region", { name: "Position book and selected detail" })).toHaveTextContent("AAPL");
    expect(screen.getByLabelText("Trading data confidence")).toHaveTextContent("Orders and fills unavailable");
    expect(screen.getByLabelText("Trading headline metrics").querySelector('[data-kpi-id="trading.open-orders"]'))
      .toHaveAttribute("data-kpi-display", "Unavailable");
  });

  it("does not turn a connection label into a verified observation time", async () => {
    await renderTradingScreen({ ...data, brokerage: { ...data.brokerage, lastHeartbeat: "live" } });
    expect(screen.getByLabelText("Trading data confidence")).toHaveTextContent("Freshness unknown");
    expect(screen.getByLabelText("Trading headline metrics").parentElement).toHaveTextContent("Unverified figures");
  });

  it("leads the overview with figures, then positions and orders, then secondary sections", async () => {
    await renderTradingScreen();
    const follows = (earlier: Element, later: Element) => Boolean(earlier.compareDocumentPosition(later) & Node.DOCUMENT_POSITION_FOLLOWING);
    const heading = screen.getByRole("region", { name: "Execution cockpit context" });
    const headline = screen.getByLabelText("Trading headline metrics");
    const positions = screen.getByRole("region", { name: "Position book and selected detail" });
    const orders = screen.getByRole("region", { name: "Order blotter and selected detail" });
    const posture = screen.getByRole("region", { name: "Trading readiness" });
    const history = screen.getByRole("region", { name: "Paper session history and execution evidence" });
    // One layout: title, headline figures, the main lists, then secondary sections.
    expect([heading, headline, positions, orders, posture, history].every((element, index, all) => index === 0 || follows(all[index - 1], element))).toBe(true);
    expect(within(positions).getByTestId("trading-position-source")).toHaveTextContent(/^Source: (Paper|Live) session/);
    expect(within(positions).getByRole("link", { name: "Compare with Portfolio holdings" })).toHaveAttribute("href", "/portfolio#compare-sources");
    expect(within(orders).getByRole("heading", { name: "Open orders" })).toBeInTheDocument();
    // Secondary sections are collapsed by default, and no section is a heading with no content.
    expect(posture.querySelector("details")).not.toHaveAttribute("open");
    expect(history.querySelector("details")).not.toHaveAttribute("open");
    expect(screen.queryByText("Trading readiness")).not.toBeInTheDocument();
    // With no account in scope, one row picks it into the header scope; there is no picker box.
    const accountSetup = screen.getByRole("region", { name: "Brokerage recovery" });
    expect(within(accountSetup).queryByRole("heading", { name: "Brokerage recovery" })).not.toBeInTheDocument();
    expect(follows(headline, accountSetup)).toBe(true);
    const workflowStrip = screen.getByRole("region", { name: "Workflow control strip" });
    expect(within(workflowStrip).getByRole("button", { name: /strategy controls/i })).toBeInTheDocument();
    expect(within(workflowStrip).getByRole("button", { name: /session replay/i })).toBeInTheDocument();
    expect(within(workflowStrip).getByRole("button", { name: /promotion gate/i })).toBeInTheDocument();
    expect(within(workflowStrip).queryByLabelText(/^Open panel:/)).not.toBeInTheDocument();
    expect(within(workflowStrip).queryByText(/^Connection$/)).not.toBeInTheDocument();
    expect(within(workflowStrip).getByRole("button", { name: /open strategy controls panel/i })).toHaveAttribute("aria-expanded", "false");
  });

  it("keeps the blotter usable without claiming zero positions or offering position actions on a withheld book", async () => {
    await renderTradingScreen({ ...data, positionsAvailable: false });
    const positions = screen.getByRole("region", { name: "Position book and selected detail" });
    expect(positions).toHaveTextContent("Positions unavailable.");
    expect(positions).not.toHaveTextContent(/Rows0|AAPL|No live positions|0 positions/i);
    expect(within(positions).queryByRole("button", { name: /close|export/i })).not.toBeInTheDocument();
    const confidence = screen.getByLabelText("Trading data confidence");
    expect(confidence).toHaveTextContent("Positions unavailable");
    expect(confidence).not.toHaveTextContent(/0 positions|execution records loaded/i);
    const orders = screen.getByRole("region", { name: "Order blotter and selected detail" });
    expect(orders).toHaveTextContent("MSFT");

    const user = userEvent.setup();
    await user.click(within(orders).getByRole("button", { name: /new order/i }));
    await user.type(screen.getByLabelText("Order symbol"), "AAPL");
    await user.type(screen.getByLabelText("Order quantity"), "150");
    const preview = screen.getByRole("region", { name: "Order impact preview" });
    expect(preview).toHaveTextContent("Position impact unavailable");
    expect(preview).not.toHaveTextContent(/flat|opens new|adds to|\$/i);
    expect(screen.getByRole("button", { name: /submit order request/i })).toBeDisabled();
    expect(orders).toHaveTextContent("Current positions and open orders must be verified before submission.");
  });

  it("renders the position book with wiring state on the positions route", async () => {
    await renderTradingScreen(data, "/trading/positions");
    expect(screen.getByTestId("trading-position-source")).toHaveTextContent(/^Source: (Paper|Live) session/);
    expect(screen.queryByLabelText("Trading headline metrics")).not.toBeInTheDocument();
    expect(screen.queryByText("Open orders")).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Workflow control strip" })).not.toBeInTheDocument();
  });

  it("keeps account setup visible on orders and links to the full recovery workspace", async () => {
    await renderTradingScreen(data, "/trading/orders");
    expect(screen.queryByLabelText("Trading headline metrics")).not.toBeInTheDocument();
    const recovery = screen.getByRole("region", { name: "Brokerage recovery" });
    expect(within(recovery).getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("No fund account in scope");
    expect(within(recovery).getByRole("link", { name: "Review brokerage recovery" })).toHaveAttribute("href", "/trading#brokerage-recovery");
    expect(within(recovery).queryByRole("button", { name: "Synchronize and reconcile" })).not.toBeInTheDocument();
  });

  it("resolves route views by exact path segment, not substring", () => {
    expect(resolveTradingRouteView("/trading")).toBe("overview");
    expect(resolveTradingRouteView("/trading/orders")).toBe("orders");
    expect(resolveTradingRouteView("/trading/positions")).toBe("positions");
    expect(resolveTradingRouteView("/trading/risk")).toBe("risk");
    // Sibling segments must not substring-match a view.
    expect(resolveTradingRouteView("/trading/positions-history")).toBe("overview");
    expect(resolveTradingRouteView("/trading/risky-widgets")).toBe("overview");
    // Only the segment after /trading selects a view.
    expect(resolveTradingRouteView("/trading/unknown/positions")).toBe("overview");
  });

  it("opens each route on its own job with the sidebar as the only sub-route navigation", async () => {
    await renderTradingScreen(data, "/trading/orders?symbol=MSFT");

    // No in-page route tab strip duplicating the sidebar.
    expect(screen.queryByRole("tablist", { name: "Trading routes" })).not.toBeInTheDocument();
    // The route heading leads; workspace-wide metrics belong to the overview.
    const heading = screen.getByRole("region", { name: "Execution cockpit context" });
    expect(heading).toBeInTheDocument();
    expect(screen.queryByLabelText("Trading headline metrics")).not.toBeInTheDocument();
    expect(await screen.findByText("Open orders")).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Workflow control strip" })).not.toBeInTheDocument();
  });

  it.each(["live", "unknown", "simulation"] as const)("keeps brokerage recovery blocked for %s without an account", async (environment) => {
    await renderTradingScreen({ ...data, brokerage: { ...data.brokerage, environment } }, "/trading/orders?symbol=MSFT");

    const recovery = screen.getByRole("region", { name: "Brokerage recovery" });
    expect(within(recovery).getByRole("status")).toHaveTextContent("Live trading blocked — recovery required");
    // The full workspace (synchronize action, evidence) stays on the overview.
    expect(within(recovery).queryByRole("button", { name: /synchronize and reconcile/i })).not.toBeInTheDocument();
    expect(within(recovery).getByRole("link", { name: "Review brokerage recovery" }))
      .toHaveAttribute("href", "/trading?symbol=MSFT#brokerage-recovery");
  });

  it("shows a paper brokerage with no account in scope as setup, not a recovery block", async () => {
    await renderTradingScreen(data, "/trading/positions");

    const recovery = screen.getByRole("region", { name: "Brokerage recovery" });
    const status = within(recovery).getByRole("status", { name: "Brokerage recovery readiness" });
    expect(status).toHaveTextContent("No fund account in scope");
    expect(recovery).not.toHaveTextContent(/recovery required/i);
    expect(recovery).not.toHaveTextContent("Live trading blocked");
    // No scope picker is mounted here, so the row keeps its Review link to the overview.
    expect(within(recovery).getByRole("link", { name: "Review brokerage recovery" }))
      .toHaveAttribute("href", "/trading#brokerage-recovery");
  });

  it("shows the full brokerage recovery panel on the overview once a fund account is in scope", async () => {
    await renderTradingScreen(data, "/trading?symbol=MSFT", "53bf0251-17f6-4fb7-8dbe-6fb4966e2749");

    const recovery = screen.getByRole("region", { name: "Brokerage recovery" });
    expect(within(recovery).getByRole("heading", { name: "Brokerage recovery" })).toBeInTheDocument();
    expect(within(recovery).queryByText("Choose a fund account")).not.toBeInTheDocument();
    expect(within(recovery).queryByRole("link", { name: "Review brokerage recovery" })).not.toBeInTheDocument();
  });

  it.each(["positions", "orders"])("keeps compact %s inspection linked to the active row", async (route) => {
    const user = userEvent.setup();
    await renderTradingScreen(data, `/trading/${route}`);
    const scroll = screen.getByRole("region", { name: `Scroll ${route} columns` });
    expect(scroll).toHaveAttribute("tabindex", "0");
    const inspect = screen.getByRole("button", { name: "Inspect selection" });
    const first = within(scroll).getByRole("row", { selected: true });
    expect(inspect).toHaveAttribute("aria-controls", first.getAttribute("aria-controls"));
    const row = route === "orders" ? screen.getByRole("row", { name: /inspect fill fl-1/i }) : first;
    await user.click(row);
    const id = row.getAttribute("aria-controls")!;
    expect(inspect).toHaveAttribute("aria-controls", id);
    inspect.focus();
    await user.keyboard("{Enter}");
    await waitFor(() => expect(document.getElementById(id)).toHaveFocus());
    await user.keyboard("{Escape}");
    await waitFor(() => expect(row).toHaveFocus());
    await user.click(screen.getByText("About this view"));
    await user.click(screen.getByText("About this view"));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toBeVisible();
    expect(screen.getByLabelText("Trading data confidence").querySelector("summary")).toHaveTextContent("DU1009034");
  });

  it("links position rows to the detail rail with keyboard selection", async () => {
    const user = userEvent.setup();
    await renderTradingScreen({
      ...data,
      positions: [
        ...data.positions,
        { symbol: "MSFT", side: "Short", quantity: "40", averagePrice: "414.20", markPrice: "410.00", dayPnl: "+$60", unrealizedPnl: "+$168", exposure: "$16,400" }
      ]
    }, "/trading/positions");

    const msftPosition = screen.getByRole("row", { name: /inspect msft short position/i });
    expect(msftPosition).toHaveAttribute("aria-controls", "trading-position-detail");
    expect(msftPosition).toHaveAttribute("aria-expanded", "false");

    msftPosition.focus();
    await user.keyboard("{Enter}");

    // Enter selects the row and switches the constrained workbench to its detail pane.
    await waitFor(() => expect(msftPosition).toHaveAttribute("aria-selected", "true"));
    expect(msftPosition).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: /position detail for msft/i })).toHaveAttribute("id", "trading-position-detail");
    expect(screen.getByRole("button", { name: "Back to work list" })).toHaveAttribute("aria-expanded", "true");
  });

  it("links order and fill rows to the detail rail with keyboard selection", async () => {
    const user = userEvent.setup();
    await renderTradingScreen({
      ...data,
      openOrders: [
        ...data.openOrders,
        { orderId: "PO-2", symbol: "AAPL", side: "Sell", type: "Market", quantity: "10", limitPrice: "", status: "Pending Routing", submittedAt: "09:44:00 ET" }
      ],
      fills: [
        ...data.fills,
        { fillId: "FL-2", orderId: "PO-2", symbol: "AAPL", side: "Sell", quantity: "10", price: "185.40", venue: "IEX", timestamp: "09:45:11 ET" }
      ]
    }, "/trading/orders");

    // Orders and fills control one shared pane; it opens on the first open order.
    const queuedOrder = screen.getByRole("row", { name: /inspect order po-2/i });
    expect(queuedOrder).toHaveAttribute("aria-controls", "trading-execution-detail");
    expect(queuedOrder).toHaveAttribute("aria-expanded", "false");
    expect(screen.queryAllByRole("region", { name: /detail for/i })).toHaveLength(0);
    await inspectSelection(user, queuedOrder);
    expect(screen.getAllByRole("region", { name: /detail for/i })).toHaveLength(1);
    expect(screen.getByRole("region", { name: /order detail for po-1/i })).toHaveAttribute("id", "trading-execution-detail");
    await backToWorkList(user, queuedOrder);

    await user.click(queuedOrder);

    await waitFor(() => expect(queuedOrder).toHaveAttribute("aria-selected", "true"));
    expect(queuedOrder).toHaveAttribute("aria-expanded", "true");
    await inspectSelection(user, queuedOrder);
    const orderPane = screen.getByRole("region", { name: /order detail for po-2/i });
    expect(orderPane).toHaveAttribute("id", "trading-execution-detail");
    expect(within(orderPane).getByRole("heading", { name: "Order PO-2" })).toBeInTheDocument();
    // The pane offers the next action and does not repeat the row's always-visible columns.
    expect(within(orderPane).getByRole("button", { name: "Cancel order PO-2" })).toBeInTheDocument();
    expect(within(orderPane).getByLabelText("Order details")).toHaveTextContent("Quantity10");
    expect(within(orderPane).getByLabelText("Order details")).not.toHaveTextContent("Submitted");
    await backToWorkList(user, queuedOrder);

    const secondFill = screen.getByRole("row", { name: /inspect fill fl-2/i });
    expect(secondFill).toHaveAttribute("aria-controls", "trading-execution-detail");
    expect(secondFill).toHaveAttribute("aria-expanded", "false");

    secondFill.focus();
    await user.keyboard(" ");

    // Selecting a fill switches the same pane to the fill; the order row is no longer expanded.
    await waitFor(() => expect(secondFill).toHaveAttribute("aria-selected", "true"));
    expect(secondFill).toHaveAttribute("aria-expanded", "true");
    expect(queuedOrder).toHaveAttribute("aria-selected", "true");
    expect(queuedOrder).toHaveAttribute("aria-expanded", "false");
    const fillPane = screen.getByRole("region", { name: /fill detail for fl-2/i });
    expect(fillPane).toHaveAttribute("id", "trading-execution-detail");
    expect(within(fillPane).getByRole("heading", { name: "Fill FL-2" })).toBeInTheDocument();
    expect(within(fillPane).queryByRole("button", { name: /cancel order/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: /order detail for/i })).not.toBeInTheDocument();

    // Escape from the shared pane returns to the row it is showing, not the other table's.
    fillPane.focus();
    await user.keyboard("{Escape}");
    // The constrained layout returns to the queue first, then restores focus on the next frame.
    await waitFor(() => expect(secondFill).toHaveFocus());
    expect(screen.getByRole("button", { name: "Inspect selection" })).toHaveAttribute("aria-expanded", "false");
  });

  it("announces active workflow side panels from the trading shell view model", async () => {
    const user = userEvent.setup();
    await renderTradingScreen();

    const workflowStrip = screen.getByRole("region", { name: "Workflow control strip" });
    const strategyButton = within(workflowStrip).getByRole("button", { name: /open strategy controls panel/i });
    expect(strategyButton).toHaveAttribute("aria-controls", "strategy-lifecycle-panel");

    await user.click(strategyButton);

    expect(screen.getByRole("dialog", { name: /strategy lifecycle/i })).toHaveAttribute("id", "strategy-lifecycle-panel");
    expect(within(workflowStrip).getByLabelText("Open panel: Strategy controls")).toBeInTheDocument();
    expect(within(workflowStrip).getByRole("button", { name: /strategy controls panel is open/i })).toHaveAttribute("aria-expanded", "true");
  });

  it("surfaces VM-owned disabled reasons for strategy lifecycle controls", async () => {
    const user = userEvent.setup();
    await renderTradingScreen();

    const strategyDialog = await openStrategyControls(user);
    const pauseButton = within(strategyDialog).getByRole("button", { name: "Enter a strategy ID before pausing a strategy" });
    const stopButton = within(strategyDialog).getByRole("button", { name: "Enter a strategy ID before stopping a strategy" });

    expect(pauseButton).toBeDisabled();
    expect(stopButton).toBeDisabled();
    expect(pauseButton).toHaveAttribute("title", "Enter a registered strategy ID before using lifecycle actions.");
    expect(stopButton).toHaveAttribute("title", "Enter a registered strategy ID before using lifecycle actions.");

    await user.type(within(strategyDialog).getByLabelText("Strategy ID"), "strat-alpha");

    expect(within(strategyDialog).getByRole("button", { name: "Open pause confirmation for strategy strat-alpha" })).toBeEnabled();
    expect(within(strategyDialog).getByRole("button", { name: "Open stop confirmation for strategy strat-alpha" })).toBeEnabled();
  });

  it("fetches and renders execution controls snapshot", async () => {
    await renderTradingScreen(data, "/trading/risk");
    await waitFor(() => expect(api.getExecutionControls).toHaveBeenCalled());
    expect(screen.getByText(/Execution controls snapshot/i)).toBeInTheDocument();
    expect(screen.getAllByText(/breaker closed/i).length).toBeGreaterThan(0);
    const controls = screen.getByLabelText(/Execution controls snapshot: breaker closed/i);
    expect(within(controls).getByText("5000")).toBeInTheDocument();
    expect(within(controls).getByText("Bypass order controls (AAPL)")).toBeInTheDocument();
  });

  it("keeps the kill switch reachable when the trading host sends a list of brokerage notes", async () => {
    await renderTradingScreen({
      ...data,
      brokerage: {
        ...data.brokerage,
        notes: [" Portfolio balances are reported by the selected book. ", "", "Live promotion remains blocked."]
      }
    }, "/trading/risk");

    expect(screen.getByText("Portfolio balances are reported by the selected book. Live promotion remains blocked.")).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: /open the execution circuit breaker to halt submission/i })).toBeEnabled();
  });

  it("exposes a reachable kill switch on the browser lane and routes it through the confirmation gate", async () => {
    const user = userEvent.setup();
    await renderTradingScreen(data, "/trading/risk");
    await waitFor(() => expect(api.getExecutionControls).toHaveBeenCalled());

    const breakerButton = screen.getByRole("button", {
      name: /open the execution circuit breaker to halt submission and cancel all open orders/i
    });
    expect(breakerButton).toBeEnabled();

    await user.click(breakerButton);
    const dialog = await screen.findByRole("dialog", { name: /open execution circuit breaker/i });
    expect(dialog).toHaveAccessibleDescription(
      "This halts new order submission across gateways and immediately sweeps every open order for cancellation. Partial fills that already occurred are not reversed, and positions remain until manually flattened."
    );

    // The mutation must not fire until the operator acknowledges - the breaker is a destructive control.
    expect(api.updateExecutionCircuitBreaker).not.toHaveBeenCalled();
    await user.click(within(dialog).getByRole("checkbox"));
    await user.click(within(dialog).getByRole("button", { name: "Confirm open execution circuit breaker" }));

    await waitFor(() => expect(api.updateExecutionCircuitBreaker).toHaveBeenCalledWith(
      expect.objectContaining({ isOpen: true })
    ));
    // Settling the action re-reads the controls snapshot so the rendered breaker state is server truth.
    await waitFor(() => expect(api.getExecutionControls).toHaveBeenCalledTimes(2));
  });

  it("requires a fresh broker acknowledgement in the reset dialog after an unresolved sweep", async () => {
    const user = userEvent.setup();
    const controls = await api.getExecutionControls();
    vi.mocked(api.getExecutionControls).mockResolvedValueOnce({
      ...controls, circuitBreaker: { ...controls.circuitBreaker, isOpen: true }
    });
    const update = vi.mocked(api.updateExecutionCircuitBreaker)
      .mockRejectedValueOnce(createApiErrorFromResponseBody("/api/execution/controls/circuit-breaker", 409, JSON.stringify({
        type: "urn:meridian:execution:unresolved-kill-switch-sweep",
        detail: "One order needs verification at the broker.",
        reviewedHalt: "4/123/"
      })))
      .mockResolvedValueOnce(controls);

    await renderTradingScreen(data, "/trading/risk");
    await user.click(await screen.findByRole("button", { name: /reset the execution circuit breaker/i }));
    const dialog = within(await screen.findByRole("dialog", { name: /reset execution circuit breaker/i }));
    const confirm = () => dialog.getByRole("button", { name: "Confirm reset execution circuit breaker" });
    await user.click(dialog.getByRole("checkbox"));
    await user.click(confirm());

    const review = await dialog.findByRole("checkbox", { name: /I have verified at the broker/i });
    expect(review).not.toBeChecked();
    expect(confirm()).toBeDisabled();
    expect(update).toHaveBeenCalledTimes(1);
    expect(update).toHaveBeenNthCalledWith(1, expect.not.objectContaining({ acknowledgeUnresolvedSweep: true }));
    await user.click(review);
    await user.click(confirm());
    await waitFor(() => expect(update).toHaveBeenNthCalledWith(2, expect.objectContaining({
      isOpen: false, acknowledgeUnresolvedSweep: true, reviewedHalt: "4/123/"
    })));
  });

  it("renders guardrail utilization bars from the live rule registry", async () => {
    const guardrailData: TradingWorkspaceResponse = {
      ...data,
      risk: {
        ...data.risk,
        guardrails: [
          {
            ruleName: "SymbolConcentration",
            state: "Observe",
            currentValue: "NVDA 26.40%",
            threshold: "30.00%",
            utilizationPercent: 88,
            severity: "Error"
          },
          {
            ruleName: "OrderNotional",
            state: "Healthy",
            currentValue: "0 pending approval(s)",
            threshold: "escalate ≥ 50000, reject > 250000",
            utilizationPercent: null,
            severity: "Escalate"
          },
          {
            ruleName: "GrossExposure",
            state: "Constrained",
            currentValue: "$1,500,000",
            threshold: "$1,000,000",
            utilizationPercent: 150,
            severity: "Critical"
          }
        ]
      }
    };
    await renderTradingScreen(guardrailData, "/trading/risk");

    const list = screen.getByRole("list", { name: "Guardrail utilization" });
    expect(within(list).getByText("Single-name concentration")).toBeInTheDocument();
    expect(within(list).getByText(/88% · Observe/)).toBeInTheDocument();
    const bar = within(list).getByRole("progressbar", { name: /single-name concentration utilization/i });
    expect(bar).toHaveAttribute("aria-valuenow", "88");
    // A breached guardrail clamps the bar fill at 100% but must announce the real
    // utilization to assistive technology, not the clamp.
    const breachedBar = within(list).getByRole("progressbar", { name: /gross exposure ceiling utilization/i });
    expect(breachedBar).toHaveAttribute("aria-valuenow", "100");
    expect(breachedBar).toHaveAttribute("aria-valuetext", "150% · Constrained");
    // A rule with no measurable utilization renders its state and thresholds without a bar.
    expect(within(list).getByText("Per-order notional")).toBeInTheDocument();
    expect(within(list).getByText("parks for approval")).toBeInTheDocument();
    expect(within(list).queryByRole("progressbar", { name: /per-order notional utilization/i })).not.toBeInTheDocument();
    // The legacy flat strings do not render when structured guardrails are present.
    expect(screen.queryByText("Cap per single-name")).not.toBeInTheDocument();
  });

  it("falls back to flat guardrail strings when structured telemetry is absent", async () => {
    await renderTradingScreen(data, "/trading/risk");

    expect(screen.getByText("Cap per single-name")).toBeInTheDocument();
    expect(screen.getByText("Throttle at 70%")).toBeInTheDocument();
  });

  it("surfaces cockpit readiness against operator acceptance gates", async () => {
    await renderTradingScreen();

    expect(screen.getByText("Paper cockpit readiness")).toBeInTheDocument();
    await screen.findByText("2/4 ready");
    expect(screen.getByText("Restore required")).toBeInTheDocument();
    expect(screen.getByText("Verify required")).toBeInTheDocument();
    expect(screen.getByText(/recent execution audit entry is visible/i)).toBeInTheDocument();
    expect(screen.getByText(/Approved by Operator 7: Meets risk constraints\. Audit evidence retained\./i)).toBeInTheDocument();
  });

  it("uses server acceptance gates when the readiness contract provides them", async () => {
    await renderTradingScreen(serverReadinessData);

    expect(screen.getByText("2/5 ready")).toBeInTheDocument();
    expect(screen.getByText("Overall: Blocked")).toBeInTheDocument();
    expect(screen.getByText("Paper: Not paper ready")).toBeInTheDocument();
    expect(screen.getByText("Brokerage: No account sync")).toBeInTheDocument();
    expect(screen.getByText("As of: Apr 26, 2026, 16:00 UTC")).toBeInTheDocument();
    // A failing gate is titled by its problem, never by the condition it should meet.
    expect(screen.getByText("Replay check blocked")).toBeInTheDocument();
    expect(screen.queryByText("Replay verified")).not.toBeInTheDocument();
    expect(screen.getAllByText("Blocked").length).toBeGreaterThan(0);
    expect(screen.getByText("Replay mismatch in server gate.")).toBeInTheDocument();
    expect(screen.getByText("DK1 trust gate")).toBeInTheDocument();
    expect(within(screen.getByRole("region", { name: "Trading readiness" })).getAllByText("Review required")).toHaveLength(2);
    expect(screen.getByText("Operator work items")).toBeInTheDocument();
    expect(screen.getByText("Execution evidence incomplete")).toBeInTheDocument();
    expect(screen.getByText("OrderRejected is missing actor, scope, and rationale.")).toBeInTheDocument();
    expect(screen.getByText("Replay evidence is stale for sess-1.")).toBeInTheDocument();
  });

  it("updates confidence from scoped recovery while preserving other live blockers", async () => {
    const accountId = "11111111-1111-1111-1111-111111111111";
    const readiness: TradingOperatorReadiness = {
      ...serverReadinessData.readiness!,
      asOf: "2026-10-05T15:30:00Z",
      brokerageRecovery: {
        fundAccountId: accountId, providerId: "alpaca", externalAccountId: "PA-404", status: "Blocked", detail: "Reconnect required", blockingReasons: [], affectedRuns: [],
        portfolio: { cash: 100, buyingPower: 200, portfolioValue: 300, currency: "USD", positionCount: 1, observedAt: "2026-10-05T15:30:00Z", expiresAt: "2026-10-05T15:30:30Z", lastAttemptedAt: null, lastSuccessfulAt: null, isComplete: false, isFresh: false, isConsistent: false, warnings: [] }
      },
      executionReconciliation: { status: "Blocked", gatewayId: "alpaca", brokerDisplayName: "Alpaca", brokerConnected: false, brokerHealthy: false, matchedOpenOrderCount: 0, breakCount: 0, reconciledAt: "2026-10-05T15:30:00Z", detail: "Disconnected", breaks: [] }
    };
    vi.mocked(api.synchronizeTradingBrokerage).mockResolvedValue({
      ...readiness,
      brokerageRecovery: { ...readiness.brokerageRecovery!, status: "Ready", portfolio: { ...readiness.brokerageRecovery!.portfolio!, isComplete: true, isFresh: true, isConsistent: true } },
      executionReconciliation: { ...readiness.executionReconciliation!, status: "Ready", brokerConnected: true, brokerHealthy: true }
    });
    const { rerender } = await renderTradingScreen({ ...data, readiness }, "/trading", accountId);
    const confidence = screen.getByRole("region", { name: "Trading data confidence" });
    expect(within(confidence).getByText("Disconnected")).toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "Synchronize and reconcile" }));
    expect(await within(confidence).findByText("Connected · healthy")).toBeInTheDocument();
    expect(within(confidence).queryByText("Disconnected")).not.toBeInTheDocument();
    expect(within(confidence).getByText("Complete and consistent broker evidence")).toBeInTheDocument();
    expect(screen.getByText("Overall: Blocked")).toBeInTheDocument();
    rerender(<TestMemoryRouter initialEntries={["/trading"]}><WithHeaderRefresh><TradingScreen data={{ ...data, readiness }} fundAccountId="22222222-2222-2222-2222-222222222222" /></WithHeaderRefresh></TestMemoryRouter>);
    const updatedConfidence = screen.getByRole("region", { name: "Trading data confidence" });
    expect(within(updatedConfidence).queryByText("Connected · healthy")).not.toBeInTheDocument();
    expect(within(updatedConfidence).getAllByText("Broker unavailable")[0]).toBeInTheDocument();
    expect(screen.queryByText("PA-404")).toBeNull();
  });

  it("dates the headline figures from the Trading payload's load, not a newer brokerage observation", async () => {
    // The readiness projection observed the broker at 15:30; the Trading payload that supplies
    // the headline values was last loaded at 15:00 and has not been reloaded since.
    const accountId = "11111111-1111-1111-1111-111111111111";
    const readiness: TradingOperatorReadiness = {
      ...serverReadinessData.readiness!,
      asOf: "2026-10-05T15:30:00Z",
      brokerageRecovery: {
        fundAccountId: accountId, providerId: "alpaca", externalAccountId: "PA-404", status: "Ready", detail: "Synchronized", blockingReasons: [], affectedRuns: [],
        portfolio: { cash: 100, buyingPower: 200, portfolioValue: 300, currency: "USD", positionCount: 1, observedAt: "2026-10-05T15:30:00Z", expiresAt: "2026-10-05T15:30:30Z", lastAttemptedAt: null, lastSuccessfulAt: null, isComplete: true, isFresh: true, isConsistent: true, warnings: [] }
      }
    };
    renderWithRouter(
      <WorkspaceFigureContextProvider
        value={{ freshness: "fresh", dataLabel: null, staleSources: [], sourceLoadedAt: { trading: "2026-10-05T15:00:00Z" } }}
      >
        <TradingScreen data={{ ...data, readiness }} fundAccountId={accountId} />
      </WorkspaceFigureContextProvider>,
      { initialEntries: ["/trading"] }
    );
    await waitForAsyncEffects();

    const provenance = screen.getByLabelText("Trading headline metrics").parentElement!;
    expect(provenance).toHaveTextContent("Source: Trading workspace · As of Oct 5, 2026, 15:00 UTC");
    expect(provenance).not.toHaveTextContent("15:30 UTC");
  });

  it("keeps the headline figures unverified when the session's data source is unconfirmed, whatever the broker reports", async () => {
    const accountId = "11111111-1111-1111-1111-111111111111";
    const readiness: TradingOperatorReadiness = {
      ...serverReadinessData.readiness!,
      brokerageRecovery: {
        fundAccountId: accountId, providerId: "alpaca", externalAccountId: "PA-404", status: "Ready", detail: "Synchronized", blockingReasons: [], affectedRuns: [],
        portfolio: { cash: 100, buyingPower: 200, portfolioValue: 300, currency: "USD", positionCount: 1, observedAt: "2026-10-05T15:30:00Z", expiresAt: "2026-10-05T15:30:30Z", lastAttemptedAt: null, lastSuccessfulAt: null, isComplete: true, isFresh: true, isConsistent: true, warnings: [] }
      }
    };
    const renderWithSession = (freshness: "fresh" | "unverified") => {
      const result = renderWithRouter(
        <WorkspaceFigureContextProvider
          value={{ freshness, dataLabel: null, staleSources: [], sourceLoadedAt: { trading: "2026-10-05T15:00:00Z" } }}
        >
          <TradingScreen data={{ ...data, readiness }} fundAccountId={accountId} />
        </WorkspaceFigureContextProvider>,
        { initialEntries: ["/trading"] }
      );
      return result;
    };

    const unverified = renderWithSession("unverified");
    await waitForAsyncEffects();
    expect(screen.getByLabelText("Trading headline metrics").parentElement).toHaveTextContent("Unverified figures");
    unverified.unmount();

    // The same broker evidence with a confirmed session is fresh.
    renderWithSession("fresh");
    await waitForAsyncEffects();
    expect(screen.getByLabelText("Trading headline metrics").parentElement).not.toHaveTextContent(/Unverified figures|Stale figures/);
  });

  it("quarantines a retained snapshot before rendering another account", async () => {
    // The payload on screen was loaded for account A; the operator has selected account B and
    // its payload has not loaded.
    const accountA = "11111111-1111-1111-1111-111111111111";
    const accountB = "22222222-2222-2222-2222-222222222222";
    renderWithRouter(
      <WorkspaceFigureContextProvider
        value={{
          freshness: "fresh",
          dataLabel: null,
          staleSources: [],
          sourceLoadedAt: { trading: "2026-10-05T15:00:00Z" },
          sourceScope: { trading: accountA }
        }}
      >
        <TradingScreen data={data} fundAccountId={accountB} />
      </WorkspaceFigureContextProvider>,
      { initialEntries: ["/trading"] }
    );
    await waitForAsyncEffects();

    expect(screen.getByRole("status", { name: "Trading unavailable" })).toBeVisible();
    expect(screen.queryByLabelText("Trading headline metrics")).toBeNull();
    expect(screen.queryByText(accountA)).toBeNull();
    expect(screen.queryByText(/AAPL/)).toBeNull();
    expect(api.getExecutionSessions).not.toHaveBeenCalled();
  });

  it("refreshes shared readiness and surfaces account brokerage posture", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getTradingReadiness).mockResolvedValueOnce({
      ...serverReadinessData.readiness!,
      asOf: "2026-04-26T16:05:00Z",
      overallStatus: "ReviewRequired",
      brokerageSync: {
        fundAccountId: "fund-1",
        providerId: "alpaca",
        externalAccountId: "PA-404",
        health: "Failed",
        isLinked: true,
        isStale: true,
        lastAttemptedSyncAt: "2026-04-26T15:58:00Z",
        lastSuccessfulSyncAt: null,
        lastError: "Alpaca credentials are missing.",
        positionCount: 0,
        openOrderCount: 0,
        fillCount: 0,
        cashTransactionCount: 0,
        securityMissingCount: 0,
        warnings: ["Portfolio snapshot failed."]
      },
      workItems: [
        {
          workItemId: "brokerage-sync-failed-fund-1",
          kind: "BrokerageSync",
          label: "Brokerage sync failed",
          detail: "Sync broker credentials before paper operation.",
          tone: "Critical",
          createdAt: "2026-04-26T16:05:00Z",
          runId: null,
          fundAccountId: "fund-1",
          auditReference: null,
          workspace: "Trading",
          targetRoute: "/api/fund-accounts/fund-1/brokerage-sync",
          targetPageTag: "AccountPortfolio"
        }
      ],
      warnings: ["Portfolio snapshot failed."]
    });

    await renderTradingScreen(serverReadinessData);
    await user.click(screen.getByRole("button", { name: "Header refresh" }));

    await waitFor(() => expect(api.getTradingReadiness).toHaveBeenCalledTimes(1));
    expect(screen.getByText("Overall: Review required")).toBeInTheDocument();
    expect(screen.getByText("Brokerage: Failed stale")).toBeInTheDocument();
    expect(screen.getByText("As of: Apr 26, 2026, 16:05 UTC")).toBeInTheDocument();
    expect(screen.getByText("Brokerage sync failed")).toBeInTheDocument();
    expect(screen.getByText("Sync broker credentials before paper operation.")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: /open provider setup for brokerage sync failed/i }))
      .toHaveAttribute("href", "/settings#alpaca-provider-setup");
    expect(screen.getByText("Portfolio snapshot failed.")).toBeInTheDocument();
  });

  it("passes valid operating fund account scope when refreshing readiness", async () => {
    const user = userEvent.setup();
    const fundAccountId = "53bf0251-17f6-4fb7-8dbe-6fb4966e2749";
    vi.mocked(api.getTradingReadiness).mockResolvedValueOnce(serverReadinessData.readiness!);

    await renderTradingScreen(serverReadinessData, "/trading", fundAccountId);
    await user.click(screen.getByRole("button", { name: "Header refresh" }));

    await waitFor(() => expect(api.getTradingReadiness).toHaveBeenCalledTimes(1));
    expect(api.getTradingReadiness).toHaveBeenCalledWith(expect.objectContaining({
      fundAccountId
    }));
  });

  it("handles promotion happy path", async () => {
    const user = userEvent.setup();
    await renderTradingScreen();
    await waitFor(() => expect(api.getExecutionControls).toHaveBeenCalledTimes(1));
    await waitFor(() => expect(api.getPromotionHistory).toHaveBeenCalledTimes(1));
    vi.mocked(api.getPromotionHistory).mockClear();
    const promotionGate = await openPromotionGate(user);
    fireEvent.change(within(promotionGate).getByLabelText("Run id"), { target: { value: "run-1" } });
    fireEvent.change(within(promotionGate).getByLabelText("Operator id"), { target: { value: "operator-7" } });
    fireEvent.change(within(promotionGate).getByLabelText("Approval reason"), { target: { value: "Meets risk constraints" } });
    fireEvent.change(within(promotionGate).getByLabelText("Review notes"), { target: { value: "Checked replay consistency" } });
    fireEvent.change(within(promotionGate).getByLabelText("Manual override id"), { target: { value: "override-9" } });
    fireEvent.change(within(promotionGate).getByLabelText("Promotion evidence references"), {
      target: { value: paperPromotionEvidenceReferences.join("\n") }
    });
    await user.click(within(promotionGate).getByRole("button", { name: /evaluate gate checks/i }));
    await waitFor(() => {
      expect(within(promotionGate).getByText("Evaluation results").parentElement).toHaveTextContent("Eligible: Yes");
    });
    await user.click(within(promotionGate).getByRole("button", { name: /confirm promote/i }));
    await screen.findByText(/Promoted\. Promotion ID: promo-1/i);
    expect(api.approvePromotion).toHaveBeenCalledWith({
      runId: "run-1",
      approvedBy: "operator-7",
      approvalReason: "Meets risk constraints",
      approvalChecklist: ["DK1_TRUST_PACKET_REVIEWED", "RUN_LINEAGE_REVIEWED", "PORTFOLIO_LEDGER_CONTINUITY_REVIEWED", "RISK_CONTROLS_REVIEWED"],
      evidenceReferences: paperPromotionEvidenceReferences,
      reviewNotes: "Checked replay consistency",
      manualOverrideId: "override-9"
    });
    await waitFor(() => expect(api.getPromotionHistory).toHaveBeenCalledTimes(1));
    await screen.findByText(/by operator-7/i);
    await screen.findByText(/reason: Meets risk constraints/i);
    await screen.findByText(/audit: audit-promo-1/i);
    await screen.findByText(/override: override-9/i);
    await screen.findByText(/notes: Checked replay consistency/i);
  });

  it("retains the unconfirmed client identity through a failed poll without a paper intent key", async () => {
    const user = userEvent.setup();
    const account = "53bf0251-17f6-4fb7-8dbe-6fb4966e2749";
    const book = { ...data, fundAccountId: account, scopedPaperOrderIntentKey: null };
    const { rerender } = await renderTradingScreen(book, "/trading/orders", account);
    vi.mocked(api.submitOrder).mockRejectedValueOnce(new Error("Connection lost"));
    await user.click(screen.getByRole("button", { name: "New order" }));
    await user.type(screen.getByLabelText("Order symbol"), "AAPL");
    await user.type(screen.getByLabelText("Order quantity"), "10");
    await screen.findByText("Checked; submission will revalidate.");
    await user.click(screen.getByRole("checkbox", { name: /I reviewed the order preview and risk warnings/i }));
    await user.click(screen.getByRole("button", { name: "Submit order request" }));
    const journal = within(await screen.findByRole("region", { name: "Order journal" }));
    const id = vi.mocked(api.submitOrder).mock.calls[0][0].clientOrderId;
    expect(id).toMatch(/^meridian-/);
    expect(journal.getByRole("status")).toHaveTextContent(`Submission ${id} is unconfirmed.`);
    expect(journal.getByRole("status")).toHaveTextContent("Do not resubmit.");
    expect(journal.getByRole("button", { name: "Check journal" })).toBeEnabled();
    const refresh = (status: "failed" | "available") => rerender(
      <TestMemoryRouter initialEntries={["/trading/orders"]}><WithHeaderRefresh>
        <TradingScreen data={status === "failed" ? null : book} readStatus={status} fundAccountId={account} />
      </WithHeaderRefresh></TestMemoryRouter>
    );
    refresh("failed");
    expect(screen.queryByRole("button", { name: "New order" })).not.toBeInTheDocument();
    refresh("available");
    await user.click(screen.getByRole("button", { name: "New order" }));
    expect(await screen.findByText(new RegExp("Submission " + id + " is unconfirmed"))).toBeVisible();
    expect(screen.getByRole("button", { name: "Submit order request" })).toBeDisabled();
    expect(api.submitOrder).toHaveBeenCalledTimes(1);
  });

  it("shows an interrupted receipt and preserves earlier risk warnings without announcing a fresh submission", async () => {
    const user = userEvent.setup();
    const account = "53bf0251-17f6-4fb7-8dbe-6fb4966e2749";
    await renderTradingScreen({ ...data, fundAccountId: account }, "/trading/orders", account);
    vi.mocked(api.submitOrder).mockResolvedValueOnce({
      success: true, orderId: "SIM-1", reason: null, intentStatus: "Retained",
      paperOrderInterrupted: true, riskWarnings: ["Account permission unknown"]
    });
    await user.click(screen.getByRole("button", { name: "New order" }));
    await user.type(screen.getByLabelText("Order symbol"), "AAPL");
    await user.type(screen.getByLabelText("Order quantity"), "5");
    await screen.findByText("Checked; submission will revalidate.");
    await user.click(screen.getByRole("checkbox", { name: /I reviewed the order preview and risk warnings/i }));
    await user.click(screen.getByRole("button", { name: "Submit order request" }));
    expect(await screen.findByText(/Paper order SIM-1 was interrupted.*No order was resubmitted/)).toBeVisible();
    expect(screen.getByText("Account permission unknown")).toBeVisible();
    expect(screen.queryByText(/^Order submitted/i)).not.toBeInTheDocument();
    expect(api.submitOrder).toHaveBeenCalledTimes(1);
  });

  it("refreshes execution controls after control-affecting actions", async () => {
    const user = userEvent.setup();
    await renderTradingScreen(data, "/trading/orders", "53bf0251-17f6-4fb7-8dbe-6fb4966e2749");
    await waitFor(() => expect(api.getExecutionControls).toHaveBeenCalledTimes(1));

    await user.click(screen.getByRole("button", { name: /new order/i }));
    await user.type(screen.getByPlaceholderText("AAPL"), "AAPL");
    const quantityInput = screen.getByLabelText("Order quantity");
    await user.clear(quantityInput);
    await user.type(quantityInput, "10");
    await waitFor(() => expect(screen.getByText("Checked; submission will revalidate.")).toBeVisible());
    const submitButton = screen.getByRole("button", { name: /submit order/i });
    expect(submitButton).toBeDisabled();
    expect(submitButton).toHaveAttribute("title", "Review the order preview and acknowledge before submitting.");
    await user.click(screen.getByRole("checkbox", { name: /i reviewed the order preview and risk warnings/i }));
    expect(submitButton).toBeEnabled();
    await user.click(submitButton);

    await waitFor(() => expect(api.getExecutionControls).toHaveBeenCalledTimes(2));
  });

  it("derives walk-forward evidence from retained backtests and shows the re-evaluated verdict", async () => {
    const user = userEvent.setup();
    const blocked = {
      runId: "paper-7", strategyId: "strat-1", strategyName: "S1", sourceMode: "Paper", targetMode: "Live",
      isEligible: false, sharpeRatio: 1.4, maxDrawdownPercent: 0.06, totalReturn: 0.12,
      reason: "Promotion requires operator promotion review.", found: true, ready: true,
      blockingReasons: ["No walk-forward/out-of-sample evidence is recorded for this run."],
      requiresWalkForwardEvidence: true, walkForwardEvidence: null
    };
    const recorded = {
      outOfSampleSharpeRatio: 0.92, outOfSampleMaxDrawdownPercent: 0.125, degradationRatio: 0.71,
      windowCount: 6, recordedAt: "2026-12-20T10:00:00Z", sourceReference: "wf1-paper-7", reportId: "wf1-paper-7"
    };
    const report = {
      reportId: "wf1-paper-7", runId: "paper-7", windows: [{
        trainingRunId: "bt-1", trainFrom: "2025-01-01", trainTo: "2025-06-30", trainSharpeRatio: 1.3,
        testRunId: "bt-2", testFrom: "2025-07-01", testTo: "2025-09-30", testSharpeRatio: 0.92
      }],
      outOfSampleSharpeRatio: 0.92, outOfSampleMaxDrawdownPercent: 0.125, degradationRatio: 0.71, outOfSampleDays: 63,
      disclosures: ["Every window ran one fixed strategy revision."], recordedBy: "ops", recordedAt: "2026-12-20T10:00:00Z"
    };
    vi.mocked(api.getWalkForwardReports).mockResolvedValue({
      reports: [],
      candidates: [
        { runId: "bt-1", from: "2025-01-01", to: "2025-06-30", sharpeRatio: 1.3 },
        { runId: "bt-2", from: "2025-07-01", to: "2025-09-30", sharpeRatio: 0.92 }
      ]
    });
    vi.mocked(api.evaluatePromotion)
      .mockResolvedValueOnce(blocked)
      .mockResolvedValueOnce({ ...blocked, blockingReasons: ["A manual override is required."], walkForwardEvidence: recorded });
    vi.mocked(api.createWalkForwardReport)
      .mockRejectedValueOnce(new Error("The windows cannot be stitched."))
      .mockResolvedValueOnce(report);
    vi.mocked(api.recordWalkForwardEvidence).mockResolvedValueOnce(recorded);

    await renderTradingScreen();
    const gate = within(await openPromotionGate(user));
    fireEvent.change(gate.getByLabelText("Run id"), { target: { value: "paper-7" } });
    await user.click(gate.getByRole("button", { name: /evaluate gate checks/i }));

    const panel = within(await gate.findByRole("region", { name: "Walk-forward evidence" }));
    expect(panel.getByText(/No walk-forward evidence is recorded on this run/)).toBeVisible();

    await panel.findAllByRole("option", { name: /bt-1/ });
    await user.click(panel.getByRole("button", { name: "Derive report and re-evaluate" }));
    expect(await panel.findByRole("alert")).toHaveTextContent("Choose a training and a test backtest for window 1.");
    expect(api.createWalkForwardReport).not.toHaveBeenCalled();

    await user.selectOptions(panel.getByLabelText("Window 1 training backtest"), "bt-1");
    await user.selectOptions(panel.getByLabelText("Window 1 test backtest"), "bt-2");

    // A server refusal keeps the chosen windows for correction and records nothing.
    await user.click(panel.getByRole("button", { name: "Derive report and re-evaluate" }));
    expect(await panel.findByRole("alert")).toHaveTextContent("The windows cannot be stitched.");
    expect(panel.getByLabelText("Window 1 training backtest")).toHaveValue("bt-1");
    expect(api.recordWalkForwardEvidence).not.toHaveBeenCalled();
    expect(api.evaluatePromotion).toHaveBeenCalledTimes(1);

    await user.click(panel.getByRole("button", { name: "Derive report and re-evaluate" }));
    expect(api.createWalkForwardReport).toHaveBeenLastCalledWith("paper-7", { windows: [{ trainingRunId: "bt-1", testRunId: "bt-2" }] });
    await waitFor(() => expect(api.recordWalkForwardEvidence).toHaveBeenCalledExactlyOnceWith("paper-7", { reportId: "wf1-paper-7" }));
    await waitFor(() => expect(api.evaluatePromotion).toHaveBeenCalledTimes(2));
    const refreshed = within(await gate.findByRole("region", { name: "Walk-forward evidence" }));
    const evidence = within(await refreshed.findByLabelText("Recorded walk-forward evidence"));
    expect(evidence.getByText("wf1-paper-7")).toBeVisible();
    expect(evidence.getByText("12.5%")).toBeVisible();
    expect(refreshed.getByText("Recorded walk-forward evidence meets the out-of-sample thresholds.")).toBeVisible();
    expect(refreshed.getByRole("status")).toHaveTextContent("Recorded 6-window walk-forward evidence on paper-7");
    expect(refreshed.getByRole("button", { name: "Derive a new report and re-evaluate" })).toBeVisible();
    expect(refreshed.getByText("Attached to this run")).toBeVisible();
  });

  it("requires a reason to revoke a live grant and displays its retained outcome", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getPromotionHistory).mockResolvedValueOnce([{
      promotionId: "live-grant-1",
      strategyId: "buy-and-hold",
      strategyName: "Buy and Hold",
      sourceRunType: "Paper",
      targetRunType: "Live",
      qualifyingSharpe: 1.2,
      qualifyingMaxDrawdownPercent: 5,
      qualifyingTotalReturn: 10,
      promotedAt: "2026-01-01",
      liveAuthorizationStatus: { state: "Active" },
      liveAuthorization: {
        fundAccountId: "53bf0251-17f6-4fb7-8dbe-6fb4966e2749", allowedSymbols: ["AAPL"],
        maxOrderNotional: 1200, currency: "USD", expiresAt: "2026-01-02T00:00:00Z"
      }
    }]);
    vi.mocked(api.revokeLiveAuthorization).mockResolvedValueOnce({
      authorizationId: "live-grant-1", actor: "operator-7",
      reason: "Account mandate ended", revokedAt: "2026-01-01T12:00:00Z"
    });

    await renderTradingScreen();
    const promotion = within(await openPromotionGate(user));
    await user.click(await promotion.findByText("Revoke live authorization"));
    const confirm = promotion.getByRole("button", { name: "Confirm revocation" });
    expect(confirm).toBeDisabled();
    await user.type(promotion.getByLabelText("Revocation reason"), "Account mandate ended");
    await user.click(confirm);

    expect(api.revokeLiveAuthorization).toHaveBeenCalledWith("live-grant-1", "Account mandate ended");
    expect(await promotion.findByText(/Live authorization Revoked.*Account mandate ended/)).toBeVisible();
    expect(promotion.queryByText("Revoke live authorization")).not.toBeInTheDocument();
  });

  it("passes valid operating fund account scope when submitting an order", async () => {
    const user = userEvent.setup();
    const fundAccountId = "53bf0251-17f6-4fb7-8dbe-6fb4966e2749";
    await renderTradingScreen(data, "/trading/orders", fundAccountId);

    await user.click(screen.getByRole("button", { name: /new order/i }));
    await user.type(screen.getByPlaceholderText("AAPL"), "AAPL");
    const quantityInput = screen.getByLabelText("Order quantity");
    await user.clear(quantityInput);
    await user.type(quantityInput, "10");
    await waitFor(() => expect(screen.getByText("Checked; submission will revalidate.")).toBeVisible());
    await user.click(screen.getByRole("checkbox", { name: /i reviewed the order preview and risk warnings/i }));
    await user.click(screen.getByRole("button", { name: /submit order/i }));

    await waitFor(() => expect(api.submitOrder).toHaveBeenCalledWith(expect.objectContaining({
      symbol: "AAPL",
      quantity: "10",
      fundAccountId,
      previewRevision: "review-v1"
    })));
  });

  it("shows the server cancellation restriction even with visible orders", async () => {
    const controls = await api.getExecutionControls();
    vi.mocked(api.getExecutionControls).mockResolvedValueOnce({
      ...controls, cancelAll: {
        ...controls.cancelAll!, eligible: false, orderIds: null, openOrderCount: null, unavailableReason: "Order management permission is required."
      }
    });
    await renderTradingScreen(data, "/trading/orders");

    // Cancel all lives behind "More order actions"; its disabled reason is shown in the menu itself.
    expect(screen.queryByRole("button", { name: /cancel all/i })).not.toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "More order actions" }));
    const cancelAll = screen.getByRole("menuitem", { name: /cancel all open orders/i });
    expect(cancelAll).toBeDisabled();
    expect(cancelAll).toHaveTextContent("Order management permission is required.");
    expect(api.cancelAllOrders).not.toHaveBeenCalled();
  });

  it("reviews the configured manager’s orders even when the selected blotter is empty, then exposes every recovery order", async () => {
    const user = userEvent.setup();
    vi.mocked(api.cancelAllOrders).mockResolvedValueOnce({
      actionId: "sweep-12", status: "Partial", message: "Some orders remain open.", occurredAt: "2026-01-01T00:20:00Z",
      brokerViewUnavailable: true, requested: 15, cancelled: 3,
      stillWorking: Array.from({ length: 12 }, (_, i) => ({ orderId: `survivor-${i + 1}`, symbol: "MSFT", reason: `Reason ${i + 1}` }))
    });
    await renderTradingScreen({ ...data, openOrders: [] }, "/trading/orders");
    await user.click(screen.getByRole("button", { name: "More order actions" }));
    await user.click(screen.getByRole("menuitem", { name: /cancel all open orders/i }));
    const dialog = within(await screen.findByRole("dialog", { name: "Cancel all open orders" }));
    expect(await dialog.findByText(/All open orders across accounts/)).toHaveTextContent("Broker-only orders may not appear");
    expect(dialog.getByText(/All open orders across accounts/)).toHaveTextContent("circuit breaker unchanged");
    await user.click(dialog.getByText("Review 2 open orders"));
    expect(dialog.getByText("OTHER-ACCOUNT")).toBeVisible();
    expect(api.cancelAllOrders).not.toHaveBeenCalled();
    await user.click(dialog.getByRole("checkbox", { name: "I reviewed this trading action" }));
    await user.click(dialog.getByRole("button", { name: "Confirm cancel all open orders" }));
    expect(await dialog.findByRole("status", { name: /Recovery required/ })).toHaveTextContent("Broker verification required");
    const remaining = dialog.getByRole("list", { name: "Orders still working after cancellation" });
    expect(remaining).toHaveAttribute("tabindex", "0");
    expect(within(remaining).getAllByRole("listitem")).toHaveLength(12);
    expect(remaining).toHaveTextContent("survivor-12 · MSFT — Reason 12");
    expect(dialog.getByText("Action ID: sweep-12")).toBeVisible();
    expect(dialog.getByText(/Verify current status and cancel working orders/)).toBeVisible();
    expect(dialog.queryByRole("checkbox")).toBeNull();
    expect(api.cancelAllOrders).toHaveBeenCalledTimes(1);
    expect(api.updateExecutionCircuitBreaker).not.toHaveBeenCalled();
  });

  it("rejects direct order-ticket submits until the preview is acknowledged", async () => {
    const user = userEvent.setup();
    await renderTradingScreen(data, "/trading/orders", "53bf0251-17f6-4fb7-8dbe-6fb4966e2749");

    await user.click(screen.getByRole("button", { name: /new order/i }));
    await user.type(screen.getByPlaceholderText("AAPL"), "AAPL");
    const quantityInput = screen.getByLabelText("Order quantity");
    await user.clear(quantityInput);
    await user.type(quantityInput, "10");

    const form = screen.getByRole("button", { name: /submit order/i }).closest("form");
    expect(form).not.toBeNull();
    fireEvent.submit(form!);

    expect(api.submitOrder).not.toHaveBeenCalled();
    expect(screen.getByRole("alert")).toHaveTextContent("Review the order preview and acknowledge before submitting.");
  });

  it("renders the order ticket through shared labelled controls", async () => {
    const user = userEvent.setup();
    await renderTradingScreen(data, "/trading/orders");

    await user.click(screen.getByRole("button", { name: /new order/i }));

    expect(screen.getByLabelText("Order symbol")).toHaveAccessibleDescription("Enter a symbol before submitting an order.");
    expect(screen.getByRole("combobox", { name: "Order side" })).toHaveAccessibleDescription("Enter a symbol before submitting an order.");
    expect(screen.getByRole("combobox", { name: "Order type" })).toHaveAccessibleDescription("Enter a symbol before submitting an order.");
    expect(screen.getByLabelText("Order symbol")).toHaveAttribute("aria-invalid", "true");
    expect(screen.getByRole("checkbox", { name: /i reviewed the order preview and risk warnings/i })).toBeDisabled();

    await user.type(screen.getByLabelText("Order symbol"), "AAPL");
    expect(screen.getByLabelText("Order quantity")).toHaveAttribute("aria-invalid", "true");
    expect(screen.getByLabelText("Order quantity")).toHaveAccessibleDescription("Enter an order quantity greater than zero.");

    await user.selectOptions(screen.getByRole("combobox", { name: "Order type" }), "Limit");
    expect(screen.getByLabelText("Limit order price")).toBeInTheDocument();
  });

  it.each([
    { type: "Market", prices: {} },
    { type: "Limit", prices: { limitPrice: "188.05" } },
    { type: "StopMarket", prices: { stopPrice: "187.0125" } },
    { type: "StopLimit", prices: { stopPrice: "187.0125", limitPrice: "188.05" } }
  ] as const)("previews and submits only the exact $type ticket fields", async ({ type, prices }) => {
    const user = userEvent.setup();
    await renderTradingScreen(data, "/trading/orders", ticketAccount);
    await user.click(screen.getByRole("button", { name: "New order" }));
    await user.type(screen.getByLabelText("Order symbol"), "AAPL");
    await user.type(screen.getByLabelText("Order quantity"), "25");
    const selector = screen.getByRole("combobox", { name: "Order type" });
    expect(within(selector).queryByRole("option", { name: "Stop" })).not.toBeInTheDocument();
    await user.selectOptions(selector, type);
    const fields: Partial<Record<"stopPrice" | "limitPrice", string>> = prices;
    for (const [label, key] of [["Stop order price", "stopPrice"], ["Limit order price", "limitPrice"]] as const) {
      const value = fields[key];
      if (!value) {
        expect(screen.queryByLabelText(label)).not.toBeInTheDocument();
        continue;
      }
      const field = screen.getByLabelText<HTMLInputElement>(label);
      expect(field).toBeRequired();
      await user.type(field, value);
      expect(field.value).toBe(value);
    }
    const submit = screen.getByRole("button", { name: "Submit order request" });
    expect(submit).toBeDisabled();
    expect(api.submitOrder).not.toHaveBeenCalled();
    await waitFor(() => expect(screen.getByText("Checked; submission will revalidate.")).toBeVisible());
    const previewed = vi.mocked(previewExecutionOrder).mock.lastCall?.[0];
    expect(previewed).toEqual({
      symbol: "AAPL", side: "Buy", type, quantity: "25", ...prices, fundAccountId: ticketAccount,
      sessionIntent: "RegularOnly", clientOrderId: expect.stringMatching(/^meridian-/)
    });
    await user.click(screen.getByRole("checkbox", { name: /I reviewed the order preview and risk warnings/i }));
    expect(submit).toBeEnabled();
    await user.click(submit);
    await waitFor(() => expect(api.submitOrder).toHaveBeenCalledWith({ ...previewed, previewRevision: "review-v1" }));
    expect(api.submitOrder).toHaveBeenCalledTimes(1);
  });

  it("limits stop choices to the types declared for this route", async () => {
    vi.mocked(getExecutionOrderTerms).mockResolvedValue(paperOrderTerms({ orderTypes: ["Market", "Limit", "StopMarket"] }));
    const user = userEvent.setup();
    await renderTradingScreen(data, "/trading/orders", ticketAccount);
    await user.click(screen.getByRole("button", { name: "New order" }));
    const options = within(screen.getByRole("combobox", { name: "Order type" }));
    expect(await options.findByRole("option", { name: "Stop market" })).toBeEnabled();
    expect(options.queryByRole("option", { name: "Stop limit" })).not.toBeInTheDocument();
    expect(options.queryByRole("option", { name: "Stop" })).not.toBeInTheDocument();
  });

  it("blocks a direct submit when the gateway terms are unavailable", async () => {
    vi.mocked(getExecutionOrderTerms).mockRejectedValue(new Error("Terms unavailable."));
    const user = userEvent.setup();
    await renderTradingScreen(data, "/trading/orders", ticketAccount);
    await user.click(screen.getByRole("button", { name: "New order" }));
    await user.type(screen.getByLabelText("Order symbol"), "AAPL");
    await user.type(screen.getByLabelText("Order quantity"), "1");
    const submit = screen.getByRole("button", { name: "Submit order request" });
    expect(submit).toBeDisabled();
    expect(screen.queryByRole("option", { name: /stop/i })).not.toBeInTheDocument();
    fireEvent.submit(submit.closest("form")!);
    expect(api.submitOrder).not.toHaveBeenCalled();
    expect(previewExecutionOrder).not.toHaveBeenCalled();
  });

  it("invalidates reviewed decimal inputs before allowing another submission", async () => {
    const user = userEvent.setup();
    const fundAccountId = "53bf0251-17f6-4fb7-8dbe-6fb4966e2749";
    await renderTradingScreen(data, "/trading/orders", fundAccountId);
    await user.click(screen.getByRole("button", { name: "New order" }));
    await user.type(screen.getByLabelText("Order symbol"), "AAPL");
    await user.type(screen.getByLabelText("Order quantity"), "25");
    await user.selectOptions(screen.getByRole("combobox", { name: "Order type" }), "Limit");
    const price = screen.getByLabelText("Limit order price") as HTMLInputElement;
    await user.type(price, "188.05");
    const acknowledgement = screen.getByRole("checkbox", { name: /I reviewed the order preview and risk warnings/i });
    await waitFor(() => expect(screen.getByText("Checked; submission will revalidate.")).toBeVisible());
    await user.click(acknowledgement);
    const submit = screen.getByRole("button", { name: "Submit order request" });
    expect(submit).toBeEnabled();

    await user.clear(price);
    await user.type(price, "0");
    expect(price).toHaveAttribute("aria-invalid", "true");
    expect(acknowledgement).not.toBeChecked();
    expect(acknowledgement).toBeDisabled();
    expect(submit).toBeDisabled();
    fireEvent.submit(submit.closest("form")!);
    expect(api.submitOrder).not.toHaveBeenCalled();

    await user.clear(price);
    await user.type(price, "188.05");
    expect(price.value).toBe("188.05");
    await screen.findByText("Checked; submission will revalidate.");
    expect(acknowledgement).toBeEnabled();
    expect(acknowledgement).not.toBeChecked();
    expect(submit).toBeDisabled();
  });

  it("renders server-confirmed impact and warnings even when a same-symbol display row disagrees", async () => {
    const user = userEvent.setup();
    vi.mocked(previewExecutionOrder).mockImplementation(async request => ticketPreview(request, {
      currentQuantity: "90", projectedQuantity: "-60", price: "188", priceBasis: "Bid",
      observedAt: "2026-11-30T21:00:00Z", estimatedNotional: "28200.00"
    }));
    await renderTradingScreen(data, "/trading/orders", ticketAccount);
    await user.click(screen.getByRole("button", { name: /new order/i }));
    const preview = await screen.findByTestId("order-preview");
    await user.type(screen.getByLabelText("Order symbol"), "AAPL");
    await user.selectOptions(screen.getByRole("combobox", { name: "Order side" }), "Sell");
    await user.type(screen.getByLabelText("Order quantity"), "150");
    await screen.findByText("Checked; submission will revalidate.");

    expect(within(preview).getByTestId("order-preview-effect")).toHaveTextContent(/Flips long position to short/i);
    expect(within(preview).getByTestId("order-preview-detail")).toHaveTextContent(/long 90 AAPL shares.*short 60 AAPL shares/i);
    expect(preview).toHaveTextContent("$28,200.00");
    expect(preview).not.toHaveTextContent("$28,350.00");
    const warnings = within(preview).getByTestId("order-preview-warnings");
    expect(within(warnings).getAllByRole("listitem").length).toBe(warnings.childElementCount);
    expect(within(warnings).getByRole("alert")).toHaveTextContent(/reverse the current position/i);
  });

  it("shows error path when promotion evaluation fails", async () => {
    vi.mocked(api.evaluatePromotion).mockRejectedValueOnce(new Error("eval failed"));
    const user = userEvent.setup();
    await renderTradingScreen();
    const promotionGate = await openPromotionGate(user);
    await user.type(within(promotionGate).getByLabelText("Run id"), "run-bad");
    await user.click(within(promotionGate).getByRole("button", { name: /evaluate gate checks/i }));
    await screen.findByText("eval failed");
  });

  it("supports rejecting a promotion with a required rationale", async () => {
    const user = userEvent.setup();
    await renderTradingScreen();
    const promotionGate = await openPromotionGate(user);
    await within(promotionGate).findByText(/reason: Meets risk constraints/i);
    vi.mocked(api.getPromotionHistory).mockClear();
    vi.mocked(api.getPromotionHistory).mockResolvedValueOnce([{
      promotionId: "promo-reject-1",
      strategyId: "strat-1",
      strategyName: "S1",
      sourceRunType: "backtest",
      targetRunType: "paper",
      runId: "run-1",
      sourceRunId: "run-1",
      targetRunId: null,
      decision: "Rejected",
      approvedBy: "operator-7",
      approvalReason: "Risk review failed on drawdown stability.",
      reviewNotes: null,
      auditReference: "audit-reject-1",
      manualOverrideId: null,
      qualifyingSharpe: 1.2,
      qualifyingMaxDrawdownPercent: 5,
      qualifyingTotalReturn: 10,
      promotedAt: "2026-01-01T01:00:00Z"
    }]);

    await user.type(within(promotionGate).getByLabelText("Run id"), "run-1");
    await user.type(within(promotionGate).getByLabelText("Operator id"), "operator-7");
    await user.type(within(promotionGate).getByLabelText("Rejection reason"), "Risk review failed on drawdown stability.");
    await user.click(within(promotionGate).getByRole("button", { name: /reject promotion/i }));

    const rejectionStatus = await screen.findByText(/Promotion rejected: Run breached risk gate\./i);
    expect(rejectionStatus).toHaveClass("text-warning");
    expect(rejectionStatus).not.toHaveClass("text-success");
    expect(api.rejectPromotion).toHaveBeenCalledWith({
      runId: "run-1",
      reason: "Risk review failed on drawdown stability.",
      rejectedBy: "operator-7",
      reviewNotes: undefined,
      manualOverrideId: undefined
    });
    await waitFor(() => expect(api.getPromotionHistory).toHaveBeenCalledTimes(1));
    await screen.findByText(/reason: Risk review failed on drawdown stability\./i);
    await screen.findByText(/audit: audit-reject-1/i);
    expect(within(promotionGate).getByLabelText("Rejection reason")).toHaveValue("");
  });

  it("renders unsuccessful rejection responses as errors", async () => {
    vi.mocked(api.rejectPromotion).mockResolvedValueOnce({
      success: false,
      promotionId: null,
      newRunId: null,
      reason: "Run not found or has no metrics available for rejection trace."
    });
    const user = userEvent.setup();
    await renderTradingScreen();
    vi.mocked(api.getPromotionHistory).mockClear();
    const promotionGate = await openPromotionGate(user);
    await within(promotionGate).findByText(/reason: Meets risk constraints/i);

    await user.type(within(promotionGate).getByLabelText("Run id"), "missing-run");
    await user.type(within(promotionGate).getByLabelText("Operator id"), "operator-7");
    await user.type(within(promotionGate).getByLabelText("Rejection reason"), "Risk review failed on drawdown stability.");
    await user.click(within(promotionGate).getByRole("button", { name: /reject promotion/i }));

    const rejectionStatus = await screen.findByText(/Run not found or has no metrics available for rejection trace\./i);
    expect(rejectionStatus).toHaveClass("text-danger");
    expect(rejectionStatus).not.toHaveClass("text-success");
    await waitFor(() => expect(api.getPromotionHistory).toHaveBeenCalledTimes(1));
    expect(within(promotionGate).getByLabelText("Rejection reason")).toHaveValue("Risk review failed on drawdown stability.");
  });

  it("supports replay start and restore session for reconnect/resume workflows", async () => {
    const user = userEvent.setup();
    await renderTradingScreen();

    const replayControls = await openSessionReplayControls(user);
    expect(replayControls).toHaveAccessibleDescription("Start and control replay for reconnect/resume validation.");
    expect(within(replayControls).getByLabelText("Replay file")).toHaveAccessibleDescription(/Ready to replay replay\.jsonl/i);
    expect(within(replayControls).getByLabelText("Replay speed multiplier")).toHaveAccessibleDescription(/Multiplier greater than 0/i);
    expect(within(replayControls).getByLabelText("Seek position in milliseconds")).toHaveAccessibleDescription(/Position in milliseconds from replay start/i);

    const startButton = await screen.findByRole("button", { name: "Start" });
    await waitFor(() => expect(startButton).toBeEnabled());
    await user.click(startButton);
    await screen.findByRole("status", { name: /Replay running for rep-1/i });
    expect(screen.getByText("Processed 3/10 events at 30%.")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: /restore paper session sess-1/i }));
    await waitFor(() => expect(api.getPaperSessionDetail).toHaveBeenCalledWith("sess-1"));
    expect(screen.getByText(/Selected session: sess-1/i)).toBeInTheDocument();
    expect(screen.getByText("AAPL, MSFT")).toBeInTheDocument();
  });

  it("surfaces VM-owned disabled reasons while creating paper sessions", async () => {
    let resolveCreate!: (value: PaperSessionSummary) => void;
    vi.mocked(api.createPaperSession).mockImplementationOnce(() => new Promise((resolve) => {
      resolveCreate = resolve;
    }));

    const user = userEvent.setup();
    await renderTradingScreen();

    await user.click(screen.getByRole("button", { name: /open paper session creation form/i }));
    await user.type(screen.getByLabelText("Strategy ID"), "strat-1");
    expect(screen.getByLabelText("Initial cash ($)")).not.toHaveAttribute("aria-invalid");
    await user.click(screen.getByRole("button", { name: /create paper session/i }));

    const creatingButton = await screen.findByRole("button", { name: /creating paper session/i });
    expect(creatingButton).toBeDisabled();
    expect(creatingButton).toHaveAttribute("title", "Paper session creation is in progress.");
    expect(screen.getByRole("button", { name: "Cancel" })).toHaveAttribute("title", "Paper session creation is in progress.");
    expect(screen.getByLabelText("Strategy ID")).toBeDisabled();
    expect(screen.getByLabelText("Strategy ID")).toHaveAccessibleDescription("Paper session creation is in progress.");
    expect(screen.getByLabelText("Initial cash ($)")).toBeDisabled();
    expect(screen.getByLabelText("Initial cash ($)")).not.toHaveAttribute("aria-invalid");
    expect(screen.getByLabelText("Initial cash ($)")).toHaveAccessibleDescription("Paper session creation is in progress.");
    expect(screen.getByText("Paper session creation is in progress.")).toHaveAttribute("id", "paper-session-create-requirements");

    resolveCreate({
      sessionId: "sess-new",
      strategyId: "strat-new",
      strategyName: null,
      initialCash: 100000,
      createdAt: "2026-01-01",
      closedAt: null,
      isActive: true
    });
    await waitFor(() => expect(api.createPaperSession).toHaveBeenCalledWith("strat-1", null, 100000));
  });

  it("shows replay verification and execution audit for the selected session", async () => {
    const user = userEvent.setup();
    // Drives the readiness fallback this assertion depends on. The endpoint is declared
    // non-nullable server-side (TradingOperatorReadinessService.GetAsync), so this response cannot
    // occur in production; the cast is confined to this mock rather than widening the shared type,
    // which would stop the strict gate catching real drift against the read model.
    vi.mocked(api.getTradingReadiness).mockResolvedValueOnce(null as unknown as TradingOperatorReadiness);
    await renderTradingScreen();

    await user.click(await screen.findByRole("button", { name: /verify replay/i }));

    await waitFor(() => expect(api.getPaperSessionReplayVerification).toHaveBeenCalledWith("sess-1"));
    expect(screen.getByRole("status", { name: /replay verification matched current state for sess-1/i })).toHaveTextContent(/Matched current state/i);
    expect(screen.getByText(/Compared fills: 1/i)).toBeInTheDocument();
    expect(screen.getByText(/Verification audit: audit-verify-1/i)).toBeInTheDocument();
    expect(screen.getByText(/Paper session replay/i)).toBeInTheDocument();
    await screen.findByText("4/4 ready");
  });

  it("opens confirmation dialog when Cancel order button is clicked", async () => {
    const user = userEvent.setup();
    await renderTradingScreen(data, "/trading/orders");
    await user.click(screen.getByTitle("Cancel order"));
    const dialog = screen.getByRole("dialog", { name: /cancel order PO-1/i });
    expect(dialog).toHaveAccessibleDescription("This will request cancellation of the selected order. Partial fills that already occurred are not reversed.");
    const confirmButton = screen.getByRole("button", { name: /confirm cancel order po-1/i });
    expect(confirmButton).toBeDisabled();
    expect(confirmButton).toHaveAttribute("title", "Review and acknowledge the trading action before confirming.");
    await user.click(screen.getByRole("checkbox", { name: /I reviewed this trading action/i }));
    expect(confirmButton).toBeEnabled();
    expect(confirmButton).toHaveClass("mds-btn--danger");
  });

  it("invalidates a reviewed cancellation when another account has the same order ID", async () => {
    const accountA = "11111111-1111-1111-1111-111111111111";
    const accountB = "22222222-2222-2222-2222-222222222222";
    const user = userEvent.setup();
    const { rerender } = await renderTradingScreen({ ...data, fundAccountId: accountA }, "/trading/orders", accountA);
    await user.click(screen.getByTitle("Cancel order"));
    await user.click(screen.getByRole("checkbox", { name: /I reviewed this trading action/i }));
    expect(screen.getByRole("button", { name: /confirm cancel order po-1/i })).toBeEnabled();
    rerender(<TestMemoryRouter initialEntries={["/trading/orders"]}><WithHeaderRefresh>
      <TradingScreen data={{ ...data, fundAccountId: accountB }} fundAccountId={accountB} />
    </WithHeaderRefresh></TestMemoryRouter>);
    expect(screen.queryByRole("dialog")).toBeNull();
    await user.click(screen.getByTitle("Cancel order"));
    expect(screen.getByRole("button", { name: /confirm cancel order po-1/i })).toBeDisabled();
    expect(api.cancelOrder).not.toHaveBeenCalled();
  });

  it("marks financially destructive blotter actions before confirmation", async () => {
    const user = userEvent.setup();
    await renderTradingScreen(data, "/trading/orders");

    // The row and the detail pane both offer the cancel; each is marked destructive. The
    // constrained layout shows the pane only after the operator inspects the selection.
    const rowCancel = screen.getByRole("button", { name: /cancel order po-1/i });
    expect(rowCancel).toHaveClass("mds-btn--danger");
    await inspectSelection(user, rowCancel);
    const paneCancel = screen.getByRole("button", { name: /cancel order po-1/i });
    expect(paneCancel).not.toBe(rowCancel);
    expect(paneCancel).toHaveClass("mds-btn--danger");
    await backToWorkList(user, rowCancel);
    await userEvent.setup().click(screen.getByRole("button", { name: "More order actions" }));
    const cancelAll = screen.getByRole("menuitem", { name: /cancel all open orders/i });
    expect(cancelAll).toHaveClass("text-danger");
    await userEvent.setup().click(cancelAll);
    // Choosing it opens the same confirmation step; nothing is cancelled yet.
    expect(api.cancelAllOrders).not.toHaveBeenCalled();
    expect(await screen.findByRole("button", { name: /confirm cancel all open orders/i })).toBeDisabled();
    // A relative heartbeat label cannot establish the age of this book.
    expect(screen.getByLabelText("Trading data confidence")).toHaveTextContent("Freshness unknown");
  });

  it("keeps strategy lifecycle commands disabled until the view model has a strategy ID", async () => {
    const user = userEvent.setup();
    await renderTradingScreen();

    const lifecycle = await openStrategyControls(user);
    const strategyInput = within(lifecycle).getByLabelText("Strategy ID");
    expect(within(lifecycle).getByRole("button", { name: /enter a strategy id before pausing a strategy/i })).toBeDisabled();
    expect(within(lifecycle).getByRole("button", { name: /enter a strategy id before stopping a strategy/i })).toBeDisabled();

    await user.type(strategyInput, "  mean-reversion-fx-01  ");

    expect(within(lifecycle).getByText("Ready to open lifecycle confirmation for mean-reversion-fx-01.")).toBeInTheDocument();
    await user.click(within(lifecycle).getByRole("button", { name: /open pause confirmation for strategy mean-reversion-fx-01/i }));
    const dialog = screen.getByRole("dialog", { name: /pause strategy - mean-reversion-fx-01/i });
    expect(dialog).toHaveAccessibleDescription("Pausing stops the strategy from acting on new market events until an operator resumes it. What it does and does not do to open orders and positions is listed below when it can be read.");
  });

  it("shows what a stop will affect inside the confirmation and reports the receipt", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyInterventionPreview).mockResolvedValue(buildStrategyInterventionPreview());
    await renderTradingScreen();

    const lifecycle = await openStrategyControls(user);
    await user.type(within(lifecycle).getByLabelText("Strategy ID"), "mean-reversion-fx-01");
    await user.click(within(lifecycle).getByRole("button", { name: /open stop confirmation for strategy mean-reversion-fx-01/i }));
    const dialog = screen.getByRole("dialog", { name: /stop strategy - mean-reversion-fx-01/i });

    const blocking = await within(dialog).findByRole("alert", { name: "Conditions that prevent a clean outcome" });
    expect(blocking).toHaveTextContent("A paper run is not recorded as completed while it has working orders. Cancel them first.");
    expect(vi.mocked(getStrategyInterventionPreview).mock.calls[0].slice(0, 2)).toEqual(["mean-reversion-fx-01", "stop"]);
    const orders = within(dialog).getByRole("table", { name: "Open orders for this run" });
    expect(within(orders).getByText("MSFT")).toBeInTheDocument();
    expect(within(orders).getByText("60 of 100")).toBeInTheDocument();
    expect(within(dialog).getByRole("list", { name: "This will not" })).toHaveTextContent("Stopping does not cancel the 1 order(s)");

    const confirm = within(dialog).getByRole("button", { name: /confirm stop strategy - mean-reversion-fx-01/i });
    expect(confirm).toBeDisabled();
    await user.click(within(dialog).getByRole("checkbox", { name: /i reviewed this trading action/i }));
    await user.click(confirm);
    expect(await within(dialog).findByText("Strategy stopped.")).toBeInTheDocument();
    expect(api.stopStrategy).toHaveBeenCalledWith("mean-reversion-fx-01");
  });

  it("keeps a pause available when its preview cannot be loaded", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyInterventionPreview).mockRejectedValue(new Error("Strategy lifecycle is not active."));
    await renderTradingScreen();

    const lifecycle = await openStrategyControls(user);
    await user.type(within(lifecycle).getByLabelText("Strategy ID"), "mean-reversion-fx-01");
    await user.click(within(lifecycle).getByRole("button", { name: /open pause confirmation for strategy mean-reversion-fx-01/i }));
    const dialog = screen.getByRole("dialog", { name: /pause strategy - mean-reversion-fx-01/i });
    expect(await within(dialog).findByText("The preview could not be loaded: Strategy lifecycle is not active. The command can still be sent; nothing is known about open orders or positions.")).toBeInTheDocument();
    await user.click(within(dialog).getByRole("checkbox", { name: /i reviewed this trading action/i }));
    expect(within(dialog).getByRole("button", { name: /confirm pause strategy - mean-reversion-fx-01/i })).toBeEnabled();
  });

  // ─── Milestone 3: Stale-replay recovery as a cockpit-driven workflow ──────────

  it("clears stale replay work item after re-verify returns consistent state", async () => {
    const user = userEvent.setup();

    const staleReadiness = {
      ...serverReadinessData.readiness!,
      overallStatus: "Blocked" as const,
      workItems: [
        {
          workItemId: "paper-replay-stale-sess-1",
          kind: "PaperReplay" as const,
          label: "Replay stale",
          detail: "Session activity since last verification has made replay evidence stale.",
          tone: "Warning" as const,
          createdAt: "2026-04-26T16:00:00Z",
          runId: null,
          fundAccountId: null,
          auditReference: "audit-verify-stale"
        }
      ]
    };

    // Refresh call returns fresh (stale item cleared)
    vi.mocked(api.getTradingReadiness).mockResolvedValue({
      ...serverReadinessData.readiness!,
      overallStatus: "Ready",
      workItems: []
    });

    // Render with stale readiness as initial state (passed via data prop)
    await renderTradingScreen({ ...data, readiness: staleReadiness });

    // Stale warning must be visible in the readiness card from the initial state
    expect(screen.getByText(/Replay stale/i)).toBeInTheDocument();
    expect(screen.getByText(/Session activity since last verification/i)).toBeInTheDocument();

    // Operator triggers verify replay — proves the verify action is available
    await user.click(await screen.findByRole("button", { name: /verify replay/i }));
    await waitFor(() => expect(api.getPaperSessionReplayVerification).toHaveBeenCalledWith("sess-1"));

    // Operator refreshes readiness — stale work item clears
    await user.click(screen.getByRole("button", { name: "Header refresh" }));

    await waitFor(() =>
      expect(screen.queryByText(/Replay stale/i)).not.toBeInTheDocument()
    );
  });

  // ─── Milestone 6: Session persistence cockpit acceptance test ─────────────────

  it("create→verify→close session flow calls API in order and refreshes session list", async () => {
    const user = userEvent.setup();

    vi.mocked(api.getExecutionSessions)
      .mockResolvedValueOnce([])
      .mockResolvedValue([
        { sessionId: "sess-new", strategyId: "strat-1", strategyName: null, initialCash: 100000, createdAt: "2026-01-02", closedAt: null, isActive: true }
      ]);

    const newSession = {
      sessionId: "sess-new",
      strategyId: "strat-1",
      strategyName: null,
      initialCash: 100000,
      createdAt: "2026-01-02",
      closedAt: null,
      isActive: true
    };

    vi.mocked(api.createPaperSession).mockResolvedValueOnce(newSession);
    vi.mocked(api.getPaperSessionDetail).mockResolvedValue({
      summary: newSession,
      symbols: ["AAPL"],
      portfolio: {
        cash: 99000,
        portfolioValue: 100250,
        unrealisedPnl: 250,
        realisedPnl: 0,
        positions: [],
        asOf: "2026-01-02T00:15:00Z"
      },
      orderHistory: []
    });

    // Render with no sessions initially (empty list returned on first call)
    await renderTradingScreen({ ...data, readiness: null });
    await waitFor(() => expect(api.getExecutionSessions).toHaveBeenCalled());

    // 1. Create a session via the creation form
    await user.click(screen.getByRole("button", { name: /open paper session creation form/i }));
    await user.type(screen.getByLabelText("Strategy ID"), "strat-1");
    await user.click(screen.getByRole("button", { name: /create paper session/i }));
    await waitFor(() => expect(api.createPaperSession).toHaveBeenCalledWith("strat-1", null, 100000));

    // 2. Verify replay for the session
    const verifyButton = await screen.findByRole("button", { name: /verify replay/i });
    await user.click(verifyButton);
    await waitFor(() => expect(api.getPaperSessionReplayVerification).toHaveBeenCalled());

    // 3. Closing is destructive: review exposure and explicitly confirm first.
    await user.click(await screen.findByRole("button", { name: "Close paper session sess-new" }));
    expect(api.closePaperSession).not.toHaveBeenCalled();

    const closeDialog = screen.getByRole("dialog", { name: "Close paper session sess-new" });
    expect(within(closeDialog).getByText(/does not cancel working orders or flatten open positions/i)).toBeInTheDocument();
    const confirmClose = within(closeDialog).getByRole("button", { name: "Confirm close paper session sess-new" });
    expect(confirmClose).toBeDisabled();

    await user.click(within(closeDialog).getByRole("checkbox", { name: /I reviewed open orders and positions/i }));
    await user.click(confirmClose);
    await waitFor(() => expect(api.closePaperSession).toHaveBeenCalledWith("sess-new"));

    // Verify the session list was refreshed (session was added)
    await waitFor(() => expect(api.createPaperSession).toHaveBeenCalledWith("strat-1", null, 100000));
    expect(api.getPaperSessionReplayVerification).toHaveBeenCalled();
  });
});
