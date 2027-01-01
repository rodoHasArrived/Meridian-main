import "@/styles/trading-blotter.css";
import { useSectionDescriptionsHidden } from "@/components/ui/section-description";
import { investigationPath } from "@/lib/run-context";
import { DecisionStudies } from "./trading-screen.decision-studies";
import { PageHeading } from "@/components/ui/page-heading";
import { PromotionDisclosureList } from "@/screens/strategy-screen.promotion-review-form";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import { WorkspaceWorkbenchShell } from "@/components/meridian/workspace-workbench-shell";
import { Activity, Cable, CandlestickChart, ClipboardList, FastForward, FlaskConical, Layers, PauseCircle, PlayCircle, PlusCircle, RotateCcw, StopCircle, Trash2, Wallet, XCircle } from "lucide-react";
import React, { type ReactNode } from "react";
import { ServerOrderPreviewPanel } from "./trading-screen.server-preview";
import { SizeSuggestionPanel } from "./trading-screen.size-suggestion";
import { RefusedOrdersPanel, refusedOrderNote, type RefusedOrder } from "./trading-screen.refused-orders";
import { buildOrderSubmitRequest } from "./trading-screen.order-ticket-state";
import { BrokerOrderTermsPanel } from "./trading-screen.broker-order-terms";
import { ExecutionJournalSection } from "./trading-screen.execution-quality";
import { ConfirmActionDialog } from "./trading-screen.confirm-dialog";
import { cancelAllDisabledReason } from "./trading-screen.cancel-preview";
import { PaperReconciliationPanel } from "./trading-screen.paper-reconciliation";
import { PaperSessionTcaPanel } from "./trading-screen.paper-session-tca";
import { WalkForwardEvidencePanel } from "./trading-screen.walk-forward-evidence-panel";
import { MarkFreshnessCell } from "@/components/meridian/mark-freshness-cell";
import { RecordIdentitySpine, useRecordWorkspaceContext } from "@/components/meridian/record-identity-spine";
import { Link, useLocation, useNavigate } from "react-router-dom";
import { describeBrokerageSessionSource, positionSourceAttributes } from "@/lib/position-source";
import { StatusBadge } from "@/design-system/status";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { joinDescribedByIds } from "@/components/ui/field-support";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle
} from "@/components/ui/dialog";
import { RiskHeadroomBoard } from "@/screens/trading-risk-headroom-board";
import { Input } from "@/components/ui/input";
import { RunBudgetFields } from "@/screens/trading-screen.run-budget";
import { LiveAuthorizationRevokeForm } from "@/screens/trading-screen.live-authorization-revoke";
import { OverflowMenu } from "@/components/ui/overflow-menu";
import { OrderStatusBanner } from "@/components/ui/order-status-banner";
import { TradingOrderTicketForm } from "@/screens/trading-screen.order-ticket-form";
import { HeldExposurePanel } from "@/screens/trading-screen.held-exposure";
import { LossStudyStat, OrderLossStudyLink } from "@/screens/trading-screen.loss-study-link";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { TradingRiskControls } from "@/components/ui/trading-risk-controls";
import { CancelAllIncidentPanel } from "@/screens/trading-screen.cancel-incidents";
import {
  dataToneClass,
  promotionChecklistDotTone,
  promotionEvaluationPanelTone,
  promotionEvaluationTextTone,
  promotionOutcomeTone,
  riskTone,
  wiringTone
} from "@/screens/trading-screen.tones";
import {
  Sheet,
  SheetBody,
  SheetCloseButton,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle
} from "@/components/ui/sheet";
import { DetailPane } from "@/components/meridian/detail-pane";
import { type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import type { CsvCell } from "@/lib/csv";
import { OperationalTrustSummary, type OperationalTrustTone } from "@/components/meridian/operational-trust-summary";
import { StatStrip } from "@/components/meridian/stat-strip";
import { KpiProvider } from "@/lib/kpi-context";
import { operatorNote } from "@/lib/internal-copy";
import { workspaceKpiIds } from "@/lib/kpi-registry";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import { cn } from "@/lib/utils";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import {
  AcceptanceStatusCard,
  acceptanceSeverity,
  mapAcceptanceGate,
  type CockpitAcceptanceItem
} from "@/screens/trading-screen.acceptance-panel";
import {
  formatReadinessStatusValue,
  useExecutionEvidenceViewModel,
  usePaperSessionsViewModel,
  useSessionReplayControlsViewModel,
  useStrategyLifecycleControlsViewModel,
  useTradingBlotterViewModel,
  useTradingConfirmViewModel,
  useOrderTicketViewModel,
  usePromotionGateViewModel,
  useTradingReadinessViewModel,
  useTradingScreenShellViewModel,
  type OrderPreview,
  type OrderPreviewEffect,
  type OrderPreviewLevel,
  type OrderPreviewWarning,
  type PaperSessionDetailPanel,
  type PaperSessionReplayPanel,
  type TradingBlotterDetail,
  type TradingFillRow,
  type TradingOrderRow,
  type TradingPositionRow,
  type TradingWorkflowCommandState,
  type TradingConfirmViewModel
} from "@/screens/trading-screen.view-model";
import { ExecutionControlsHeader } from "@/screens/trading-screen.execution-controls-header";
import { BrokerageRecoveryPanel } from "@/screens/trading-screen.brokerage-recovery";
import { DeploymentDraftCitationPanel } from "@/screens/trading-screen.deployment-draft-citation-panel";
import { PromotionReadinessPanel } from "@/screens/trading-screen.promotion-readiness-panel";
import { ExecutionJourneyPanel } from "@/screens/execution-journey";
import { OrderTimelinePanel } from "@/screens/order-timeline";
import { LIVE_GOVERNED_APPROVAL_SERVICES, useGovernedApprovalsViewModel } from "@/screens/trading-screen.governed-approvals";
import type { ExecutionAuditEntry, ExecutionControlSnapshot, MetricFreshness, PaperSessionDetail, PaperSessionReplayVerification, PaperSessionSummary, PromotionEvaluationResult, PromotionRecord, TradingOperatorReadiness, TradingWorkspaceResponse } from "@/types";
import { usesTrackedCaps } from "@/design-system/label-case";
import { applyCrossScreenCounts, selectCrossScreenCounts } from "@/lib/cross-screen-counts";
import { formatTimestamp, isUnavailableLabel, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { hasTradingOrders } from "@/lib/trading-book-availability";
import type { WorkspaceReadStatus } from "@/hooks/use-workstation-data";
import { matchesTradingAccount, tradingObservation, TradingReadPanel } from "./trading-screen.read-state";
import { resolveFigureScope, useWorkspaceFigureContext } from "@/lib/workspace-figure-context";
import { withTradingHeadlineEvidence } from "@/screens/trading-screen.headline-evidence";
import { useSharedCrossScreenCounts } from "@/lib/cross-screen-counts-context";
import { TextArea } from "@/components/ui/text-area";
import { TimeText } from "@/components/ui/time-text";

interface TradingScreenProps {
  readStatus?: WorkspaceReadStatus;
  data: TradingWorkspaceResponse | null;
  fundAccountId?: string | null;
}

type TradingRouteViewId = "overview" | "orders" | "positions" | "risk";
// Stated once on the Orders page (and carried into each CSV export), not under every table.
const TRADING_QUOTE_PRICE_BASIS = "Prices are as quoted by the source; no currency was supplied.";


/**
 * Route-scoped views: each Trading sub-route renders its focused tool and the workspace root
 * renders the acceptance/session overview. The sidebar is the only sub-route navigation.
 */
export function resolveTradingRouteView(pathname: string): TradingRouteViewId {
  // Match the segment right after /trading, like the Portfolio and Strategy resolvers, so a
  // deeper segment can never select a view. app.tsx mounts only the exact Trading routes.
  const view = pathname.split("/").filter(Boolean)[1];
  return view === "positions" || view === "risk" || view === "orders" ? view : "overview";
}

const tradingRouteViewCopy: Record<TradingRouteViewId, { title: string; description: string }> = {
  overview: {
    title: "Trading overview",
    description: "See your positions and open orders, and check whether the paper account is ready to trade."
  },
  orders: {
    title: "Orders blotter",
    description: "Work open orders and review recent fills for the active paper session."
  },
  positions: {
    title: "Position book",
    description: "Open positions with marks, exposure, and unrealized P&L."
  },
  risk: {
    title: "Risk guardrails",
    description: "Check risk limits, trading controls, and broker connection health."
  }
};

function tradingExportColumns<T>(columns: DenseDataTableColumn<T>[], values: Record<string, (row: T) => CsvCell>): TableWorkbenchColumn<T>[] {
  return columns.map((column) => ({ ...column, exportValue: values[column.id] }));
}

function buildPositionColumns(confirmVm: TradingConfirmViewModel): DenseDataTableColumn<TradingPositionRow>[] {
  return [
    {
      id: "mark-readiness",
      label: "Mark readiness",
      // Ascending puts marks that need review first.
      sortValue: (row) => (row.markFreshness.reviewRequired ? 0 : 1),
      render: (row) => <MarkFreshnessCell mark={row.markFreshness} />
    },
    {
      id: "symbol",
      label: "Symbol",
      sortValue: (position) => position.symbol,
      className: "font-mono font-semibold text-foreground",
      render: (position) => position.symbol
    },
    {
      id: "side",
      label: "Side",
      sortValue: (position) => position.side,
      className: "font-mono text-foreground",
      render: (position) => position.side
    },
    {
      id: "quantity",
      label: "Qty",
      numeric: true,
      hideable: true,
      className: "font-mono text-foreground",
      render: (position) => position.quantity
    },
    {
      id: "average",
      label: "Avg",
      numeric: true,
      hideable: true,
      className: "font-mono text-muted-foreground",
      render: (position) => position.averagePrice
    },
    {
      id: "mark",
      label: "Recorded mark",
      numeric: true,
      hideable: true,
      className: "font-mono text-muted-foreground",
      render: (position) => position.markPrice
    },
    {
      id: "day-pnl",
      label: "Day P&L",
      numeric: true,
      hideable: true,
      render: (position) => (
        <span className={cn("font-mono font-semibold", dataToneClass[position.dayPnlTone])}>
          {position.dayPnl}
        </span>
      )
    },
    {
      id: "unrealized",
      label: "Unrealized",
      numeric: true,
      hideable: true,
      render: (position) => (
        <span className={cn("font-mono font-semibold", dataToneClass[position.unrealizedPnlTone])}>
          {position.unrealizedPnl}
        </span>
      )
    },
    {
      id: "exposure",
      label: "Exposure",
      numeric: true,
      hideable: true,
      className: "font-mono text-foreground",
      render: (position) => position.exposure
    },
    {
      id: "actions",
      label: "",
      srLabel: "Row actions",
      align: "right",
      render: (position) => (
        <Button
          size="sm"
          variant="destructive"
          onClick={() => confirmVm.openConfirm({ kind: "close-position", positionKey: position.positionKey, symbol: position.symbol, side: position.side, quantity: position.quantity })}
          aria-label={position.closeAriaLabel}
          title={position.closeTitleLabel}
        >
          {position.closeActionLabel}
        </Button>
      )
    }
  ];
}

function buildOrderColumns(confirmVm: TradingConfirmViewModel): DenseDataTableColumn<TradingOrderRow>[] {
  return [
    {
      id: "order",
      label: "Order",
      sortValue: (order) => order.orderId,
      className: "font-mono font-semibold text-foreground",
      render: (order) => order.orderId
    },
    {
      id: "symbol",
      label: "Symbol",
      sortValue: (order) => order.symbol,
      className: "font-mono text-foreground",
      render: (order) => order.symbol
    },
    {
      id: "side",
      label: "Side",
      sortValue: (order) => order.side,
      className: "font-mono text-foreground",
      render: (order) => order.side
    },
    {
      id: "type",
      label: "Type",
      sortValue: (order) => order.type,
      className: "font-mono text-foreground",
      render: (order) => order.type
    },
    {
      id: "quantity",
      label: "Qty",
      numeric: true,
      hideable: true,
      className: "font-mono text-foreground",
      render: (order) => order.quantity
    },
    {
      id: "limit",
      label: "Limit",
      numeric: true,
      hideable: true,
      className: "font-mono text-muted-foreground",
      render: (order) => order.limitPrice
    },
    {
      id: "status",
      label: "Status",
      sortValue: (order) => order.status,
      render: (order) => (
        <span className={cn("font-mono font-semibold", dataToneClass[order.statusTone])}>
          {order.status}
        </span>
      )
    },
    {
      id: "origin",
      label: "Origin",
      sortValue: (order) => order.origin,
      className: "text-foreground",
      render: (order) => order.origin
    },
    {
      id: "submitted",
      label: "Submitted",
      className: "font-mono text-muted-foreground",
      render: (order) => <TimeText value={order.submittedAt} fallback={order.submittedAt} precision="second" />
    },
    {
      id: "actions",
      label: "",
      srLabel: "Row actions",
      align: "right",
      render: (order) => (
        <Button
          size="sm"
          variant="destructive"
          onClick={() => confirmVm.openConfirm({ kind: "cancel-order", orderId: order.orderId })}
          aria-label={order.cancelAriaLabel}
          title={order.cancelTitleLabel}
        >
          {order.cancelActionLabel}
        </Button>
      )
    }
  ];
}

const fillColumns: DenseDataTableColumn<TradingFillRow>[] = [
  {
    id: "fill",
    label: "Fill",
    className: "font-mono font-semibold text-foreground",
    render: (fill) => fill.fillId
  },
  {
    id: "order",
    label: "Order",
    className: "font-mono text-muted-foreground",
    render: (fill) => fill.orderId
  },
  {
    id: "symbol",
    label: "Symbol",
    className: "font-mono text-foreground",
    render: (fill) => fill.symbol
  },
  {
    id: "side",
    label: "Side",
    className: "font-mono text-foreground",
    render: (fill) => fill.side
  },
  {
    id: "quantity",
    label: "Qty",
    align: "right",
    className: "font-mono text-foreground",
    render: (fill) => fill.quantity
  },
  {
    id: "price",
    label: "Price",
    align: "right",
    className: "font-mono text-foreground",
    render: (fill) => fill.price
  },
  {
    id: "venue",
    label: "Venue",
    className: "font-mono text-muted-foreground",
    render: (fill) => fill.venue
  },
  {
    id: "timestamp",
    label: "Timestamp",
    className: "font-mono text-muted-foreground",
    render: (fill) => <TimeText value={fill.timestamp} fallback={fill.timestamp} precision="second" />
  }
];

const sessionReplayStatusPanelClass = {
  default: "border-border/70 bg-secondary/25 text-muted-foreground",
  success: "border-success/30 bg-success/10 text-success",
  warning: "border-warning/30 bg-warning/10 text-warning",
  danger: "border-danger/30 bg-danger/10 text-danger"
} as const;

export function TradingScreen({ data, fundAccountId, readStatus }: TradingScreenProps) {
  const crossScreenCounts = useSharedCrossScreenCounts();
  const { pathname } = useLocation();
  const loadedAccount = resolveFigureScope(useWorkspaceFigureContext(), "trading");
  const status = readStatus ?? (data ? "available" : "loading");
  if (!data || status !== "available") {
    return <TradingReadPanel pathname={pathname} status={status} />;
  }
  if (!matchesTradingAccount(fundAccountId, loadedAccount, data.fundAccountId)) {
    return <TradingReadPanel pathname={pathname} status="unavailable" />;
  }

  // A new account, paper book or broker cannot inherit the previous ticket or confirmations.
  const scopeKey = JSON.stringify([fundAccountId, data.scopedPaperOrderIntentKey, data.brokerage.account, data.brokerage.environment]);
  return (
    <KpiProvider models={{ trading: data, crossScreenCounts }}>
      <TradingScreenContent key={scopeKey} data={data} fundAccountId={fundAccountId} />
    </KpiProvider>
  );
}

function TradingScreenContent({ data, fundAccountId: operatingFundAccountId }: TradingScreenProps & { data: TradingWorkspaceResponse }) {
  const { pathname, search, hash, key: navigationKey } = useLocation();
  const [descriptionsHidden] = useSectionDescriptionsHidden();
  const [viewport] = React.useState(() => window.matchMedia?.("(max-width: 1279px)"));
  const [narrow, setNarrow] = React.useState(viewport?.matches ?? false);
  React.useEffect(() => {
    const update = () => setNarrow(viewport?.matches ?? false);
    viewport?.addEventListener("change", update);
    return () => viewport?.removeEventListener("change", update);
  }, [viewport]);
  const sharedCounts = useSharedCrossScreenCounts();
  const figureContext = useWorkspaceFigureContext();
  // One open-order count for the headline card, the completeness card and every other screen.
  const crossCounts = selectCrossScreenCounts({ shared: sharedCounts, openOrders: hasTradingOrders(data) ? data.openOrders : null });
  const headlineMetrics = applyCrossScreenCounts(data?.metrics ?? [], crossCounts);
  const shellVm = useTradingScreenShellViewModel({ pathname, data, hash, navigationKey });
  const blotterVm = useTradingBlotterViewModel(data, new URLSearchParams(search).get("positionRef"), new URLSearchParams(search).get("orderId"));
  const positionSource = describeBrokerageSessionSource(data?.brokerage);
  const fundAccountId = normalizeFundAccountGuid(operatingFundAccountId);
  const positionRecord = blotterVm.selectedPositionRecord;
  const scopedPositionRecord = positionRecord ? { ...positionRecord, scope: { ...positionRecord.scope, fundAccountId } } : null;
  const positionContext = useRecordWorkspaceContext(scopedPositionRecord, blotterVm.selectedPositionReference
    ? { positionRef: blotterVm.selectedPositionReference, fundAccountId } : null, `#${blotterVm.positionDetailId}`);
  const tradingReadiness = useTradingReadinessViewModel({ initialReadiness: data?.readiness ?? null, fundAccountId });
  const executionEvidence = useExecutionEvidenceViewModel();
  const cancellation = executionEvidence.controlsSnapshot?.cancelAll;
  const cancellationBlock = cancelAllDisabledReason(cancellation);

  const governedApprovals = useGovernedApprovalsViewModel(LIVE_GOVERNED_APPROVAL_SERVICES);
  const orderTicket = useOrderTicketViewModel({
    fundAccountId,
    scopedPaperIntentKey: data?.scopedPaperOrderIntentKey,
    positions: blotterVm.positionsAvailable ? data.positions : null,
    positionsAvailable: blotterVm.positionsAvailable,
    ordersAvailable: blotterVm.ordersAvailable,
    controls: executionEvidence.controlsSnapshot,
    risk: data?.risk ?? null,
    manualOrderEntry: data?.manualOrderEntry ?? null,
    onOrderAccepted: async () => {
      await Promise.all([
        executionEvidence.refresh(),
        tradingReadiness.refresh(),
        governedApprovals.refresh()
      ]);
    }
  });

  const confirmVm = useTradingConfirmViewModel({
    fundAccountId,
    cancellationBlock,
    positionsAvailable: blotterVm.positionsAvailable,
    blotter: blotterVm,
    onActionSettled: async () => {
      await Promise.all([
        executionEvidence.refresh(),
        tradingReadiness.refresh()
      ]);
    }
  });
  const selectedPositionRow = blotterVm.positionRows.find((row) => row.id === blotterVm.selectedPositionRowId) ?? null;
  const selectedOrderRow = blotterVm.orderRows.find((row) => row.id === blotterVm.selectedOrderRowId) ?? null;
  // A refused order never reaches the open orders or fills, so it has its own selection.
  const [refusedOrder, setRefusedOrder] = React.useState<RefusedOrder | null>(null);
  const journeyOrderId = refusedOrder?.order.orderId ?? (blotterVm.selectedExecutionKind === "fill"
    ? blotterVm.fillRows.find((row) => row.id === blotterVm.selectedFillRowId)?.orderId
    : selectedOrderRow?.orderId);
  const positionColumns = React.useMemo(() => tradingExportColumns(buildPositionColumns(confirmVm), {
    "mark-readiness": (row) => row.markFreshness.label,
    symbol: (row) => row.symbol, side: (row) => row.side, quantity: (row) => row.quantity,
    average: (row) => row.averagePrice, mark: (row) => row.markPrice,
    "day-pnl": (row) => row.dayPnl, unrealized: (row) => row.unrealizedPnl, exposure: (row) => row.exposure
  }), [confirmVm]);
  const orderColumns = React.useMemo(() => tradingExportColumns(buildOrderColumns(confirmVm), {
    order: (row) => row.orderId, symbol: (row) => row.symbol, side: (row) => row.side, type: (row) => row.type,
    quantity: (row) => row.quantity, limit: (row) => row.limitPrice, status: (row) => row.status, submitted: (row) => row.submittedAt
  }), [confirmVm]);
  const exportedFillColumns = React.useMemo(() => tradingExportColumns(fillColumns, {
    fill: (row) => row.fillId, order: (row) => row.orderId, symbol: (row) => row.symbol, side: (row) => row.side,
    quantity: (row) => row.quantity, price: (row) => row.price, venue: (row) => row.venue, timestamp: (row) => row.timestamp
  }), []);

  const paperSessions = usePaperSessionsViewModel({
    onSessionEvidenceChanged: refreshSessionEvidence
  });

  const strategyLifecycle = useStrategyLifecycleControlsViewModel({
    openConfirm: confirmVm.openConfirm
  });
  const sessionReplay = useSessionReplayControlsViewModel();
  const promotionGate = usePromotionGateViewModel();
  const navigate = useNavigate();
  const promotionLink = hash === "#promotion-gate-panel";
  const query = new URLSearchParams(search);
  const linkedRun = query.get("runId");
  const promotionId = query.get("promotionId");
  const showRecord = promotionLink && Boolean(linkedRun || promotionId);
  const matches = showRecord ? promotionGate.history.filter(record =>
    (!promotionId || record.promotionId === promotionId) &&
    (!linkedRun || record.targetRunId === linkedRun || record.sourceRunId === linkedRun)) : [];
  const record = matches.length === 1 ? matches[0] : undefined;
  function closePromotion() {
    shellVm.setWorkflowPanelOpen("promotion", false);
    if (promotionLink) {
      query.delete("promotionId");
      query.delete("runId");
      navigate({ pathname, search: query.toString(), hash: "" }, { replace: true });
    }
  }

  const routeView = resolveTradingRouteView(pathname);
  const [sessionCloseTarget, setSessionCloseTarget] = React.useState<string | null>(null);
  const [sessionCloseAcknowledged, setSessionCloseAcknowledged] = React.useState(false);
  const sessionCloseBusy = paperSessions.busyCommand?.kind === "closing"
    && paperSessions.busyCommand.sessionId === sessionCloseTarget;

  function openSessionCloseConfirmation(sessionId: string) {
    setSessionCloseTarget(sessionId);
    setSessionCloseAcknowledged(false);
  }

  function cancelSessionCloseConfirmation() {
    if (sessionCloseBusy) {
      return;
    }

    setSessionCloseTarget(null);
    setSessionCloseAcknowledged(false);
  }

  async function confirmSessionClose() {
    if (!sessionCloseTarget || !sessionCloseAcknowledged || sessionCloseBusy) {
      return;
    }

    await paperSessions.closeSession(sessionCloseTarget);
    setSessionCloseTarget(null);
    setSessionCloseAcknowledged(false);
  }

  async function refreshSessionEvidence() {
    await Promise.all([
      executionEvidence.refresh(),
      tradingReadiness.refresh()
    ]);
  }
  // Readiness and execution evidence reload with the header Refresh; neither has its own button.
  useOnGlobalRefresh(refreshSessionEvidence);

  const cockpitAcceptance = buildCockpitAcceptance({
    operatorReadiness: tradingReadiness.readiness,
    sessions: paperSessions.sessions,
    selectedSessionDetail: paperSessions.selectedSessionDetail,
    sessionReplayVerification: paperSessions.sessionReplayVerification,
    executionAudit: executionEvidence.auditEntries,
    executionControls: executionEvidence.controlsSnapshot,
    promotionEval: promotionGate.evaluation,
    promotionHistory: promotionGate.history,
    promotionApprovedBy: promotionGate.form.approvedBy,
    promotionApprovalReason: promotionGate.form.approvalReason
  });
  const showOverview = routeView === "overview";
  const showOrders = routeView === "orders";
  const showPositions = routeView === "positions";
  const compact = narrow && (showPositions || showOrders);
  const showRisk = routeView === "risk";
  const notes = data.brokerage.notes;
  const brokerageDescription = (Array.isArray(notes) ? notes : [notes])
    .map((note) => typeof note === "string" ? operatorNote(note) : null)
    .filter(Boolean)
    .join(" ");
  const routeCopy = tradingRouteViewCopy[routeView];
  const readinessStatus = tradingReadiness.readiness?.overallStatus ?? null;
  const recovery = tradingReadiness.readiness?.brokerageRecovery;
  const scopedRecovery = fundAccountId && recovery?.fundAccountId?.toLowerCase() === fundAccountId.toLowerCase() ? recovery : null;
  const hasRecoveryProjection = Boolean(recovery || data.readiness?.brokerageRecovery);
  const reconciliation = scopedRecovery ? tradingReadiness.readiness?.executionReconciliation : null;
  const recoveryPortfolio = scopedRecovery?.portfolio;
  const brokerName = hasRecoveryProjection ? reconciliation?.brokerDisplayName ?? scopedRecovery?.providerId : data.brokerage.provider;
  const sourceUnknown = isUnavailableLabel(brokerName);
  const heartbeat = sourceUnknown ? null : tradingObservation(data.brokerage.lastHeartbeat);
  const observedAt = hasRecoveryProjection ? tradingObservation(recoveryPortfolio?.observedAt) : heartbeat;
  const recoveryUnavailable = tradingReadiness.refreshing || Boolean(tradingReadiness.errorText) || !scopedRecovery || !recoveryPortfolio?.isFresh || !observedAt;
  const sourceTone: OperationalTrustTone = sourceUnknown ? "unknown" : hasRecoveryProjection
    ? recoveryUnavailable || !reconciliation ? "unknown" : !reconciliation.brokerConnected ? "blocked" : reconciliation.brokerHealthy ? "ready" : "review"
    : data.brokerage.connection === "Connected"
    ? "ready"
    : data.brokerage.connection === "Degraded"
      ? "review"
      : data.brokerage.connection === "Disconnected" ? "blocked" : "unknown";
  const completenessCount = blotterVm.positionRows.length + blotterVm.orderRows.length + blotterVm.fillRows.length;
  const readinessTone: OperationalTrustTone = readinessStatus === "Ready"
    ? "ready"
    : readinessStatus === "Blocked"
      ? "blocked"
      : readinessStatus
        ? "review"
        : "unknown";

  // Headline figures are marked when the broker evidence behind them is stale or cannot be
  // confirmed. A readiness refresh in flight does not mute them: the last observation is still
  // the evidence on screen. Scope, as-of and the combined verdict: `withTradingHeadlineEvidence`.
  const brokerFreshness: MetricFreshness = hasRecoveryProjection
    ? recoveryPortfolio?.isFresh === false
      ? "stale"
      : !sourceUnknown && observedAt && recoveryPortfolio?.isFresh && !tradingReadiness.errorText ? "fresh" : "unverified"
    : "unverified";
  const trustedHeadlineMetrics = withTradingHeadlineEvidence(headlineMetrics, {
    figureContext,
    operatingFundAccountId,
    fundAccountId,
    brokerageAccount: data.brokerage.account,
    lastHeartbeat: heartbeat,
    brokerFreshness
  });

  const orderHeading = (
    <div className="flex flex-wrap items-center justify-between gap-3">
      <CardTitle className="flex items-center gap-2 text-base">
        <ClipboardList className="h-4 w-4 text-primary" />
        Open orders
      </CardTitle>
      <div className="panel-action-zone">
        <Button
          size="sm"
          variant="outline"
          onClick={orderTicket.toggleTicket}
          aria-expanded={orderTicket.open}
          aria-controls="trading-order-ticket"
        >
          <PlusCircle className="mr-2 h-4 w-4" />
          {orderTicket.openButtonLabel}
        </Button>
        {/* Cancelling every open order is rare and destructive, so it sits behind "more
            actions" instead of beside New order. Choosing it still opens the confirmation. */}
        <OverflowMenu
          label="More order actions"
          items={[{
            id: "cancel-all",
            label: "Cancel all open orders…",
            description: cancellationBlock ?? cancellation?.scopeDescription,
            icon: <Trash2 className="h-4 w-4" aria-hidden="true" />,
            danger: true,
            disabled: cancellationBlock !== null,
            onSelect: () => confirmVm.openConfirm({ kind: "cancel-all" })
          }]}
        />
      </div>
    </div>
  );

  const tradingConfidence = (
      <OperationalTrustSummary
        label="Trading data confidence"
        showAllFacts={compact}
        source={{
          value: sourceUnknown ? "Broker unavailable" : hasRecoveryProjection ? brokerName! : `${brokerName} · ${data.brokerage.environment}`,
          detail: hasRecoveryProjection
            ? reconciliation && !reconciliation.brokerConnected ? "Disconnected" : recoveryUnavailable ? "Current account evidence unverified" : !reconciliation ? "Connection unknown" : reconciliation.brokerHealthy ? "Connected · healthy" : "Connected · degraded"
            : data.brokerage.connection,
          tone: sourceTone
        }}
        scope={{
          // "Scope" means the operating scope chosen in the header. Without one the page answers
          // for a brokerage account, and says so, instead of a second "scope" the header denies.
          label: fundAccountId ? "Scope" : "Account",
          value: fundAccountId ?? (isUnavailableLabel(data.brokerage.account) ? "Account unavailable" : data.brokerage.account),
          detail: fundAccountId ? "Operating fund account" : "Brokerage account scope",
          tone: fundAccountId || !isUnavailableLabel(data.brokerage.account) ? "ready" : "unknown"
        }}
        freshness={{
          value: observedAt ?? "Freshness unknown",
          detail: hasRecoveryProjection ? "Latest broker portfolio observation" : "Latest brokerage heartbeat",
          tone: brokerFreshness === "stale" ? "blocked" : sourceUnknown || !hasRecoveryProjection || recoveryUnavailable ? "unknown" : "ready"
        }}
        completeness={!blotterVm.positionsAvailable || !blotterVm.ordersAvailable ? {
          value: !blotterVm.positionsAvailable ? "Positions unavailable" : pluralizeCount(blotterVm.positionRows.length, "position"),
          detail: !blotterVm.ordersAvailable ? "Orders and fills unavailable"
            : `${pluralizeCount(blotterVm.orderRows.length, "open order")} · ${pluralizeCount(blotterVm.fillRows.length, "fill")}`,
          tone: "unknown"
        } : {
          value: hasRecoveryProjection ? recoveryPortfolio ? `${pluralizeCount(recoveryPortfolio.positionCount, "position")} · ${typeof reconciliation?.matchedOpenOrderCount === "number" ? pluralizeCount(reconciliation.matchedOpenOrderCount, "matched open order") : "Unknown matched open orders"}` : VALUE_STATE_LABELS.unavailable : `${pluralizeCount(data.positions.length, "position")} · ${pluralizeCount(crossCounts.openOrders ?? blotterVm.orderRows.length, "open order")} · ${pluralizeCount(data.fills.length, "fill")}`,
          detail: hasRecoveryProjection ? recoveryUnavailable ? "Current account evidence unverified" : recoveryPortfolio?.isComplete && recoveryPortfolio.isConsistent ? "Complete and consistent broker evidence" : "Incomplete or inconsistent broker evidence" : `${pluralizeCount(completenessCount, "execution record")} loaded`,
          tone: hasRecoveryProjection ? recoveryUnavailable ? "unknown" : recoveryPortfolio?.isComplete && recoveryPortfolio.isConsistent ? "ready" : "blocked" : completenessCount > 0 ? "ready" : "review"
        }}
        blocker={readinessStatus ? {
          label: compact ? "Readiness" : undefined,
          value: formatReadinessStatusValue(readinessStatus),
          detail: "Operator readiness status",
          tone: readinessTone
        } : undefined}
      />
  );

  return (
    <div className={compact ? "trading-blotter" : showOverview ? "space-y-3" : showOrders ? "space-y-1.5" : "space-y-2"}>
      {/* The route answers "where am I?" first; workspace-wide metrics follow. Sub-route
          navigation is the sidebar's job alone (no in-page tab strip). */}
      <section
        id="trading-overview"
        role="region"
        aria-label="Execution cockpit context"
        className="min-w-0"
      >
        <PageHeading title={routeCopy.title} purpose={compact && !descriptionsHidden ? (
          <details>
            <summary className="cursor-pointer">About this view</summary>
            {routeCopy.description}
            {showPositions && blotterVm.positionsAvailable && <p>Select a holding to keep risk, exposure, and guardrail context visible.</p>}
          </details>
        ) : routeCopy.description} descriptionKey={`trading:${routeView}`} />
      </section>

      {showOverview ? <KpiProvider models={{ trading: { ...data, metrics: trustedHeadlineMetrics } }}><StatStrip ids={workspaceKpiIds("trading", trustedHeadlineMetrics)} label="Trading headline metrics" /></KpiProvider> : null}

      {/* The full recovery workspace belongs to the overview; every other route keeps one
          blocked-state row so its own object (blotter, book, guardrails) stays above the fold. */}
      {compact && tradingConfidence}
      <BrokerageRecoveryPanel
        showWarnings={compact}
        readiness={tradingReadiness.readiness}
        fundAccountId={fundAccountId}
        brokerageEnvironment={data?.brokerage.environment ?? null}
        busy={tradingReadiness.refreshing}
        error={tradingReadiness.errorText}
        onRecover={tradingReadiness.recoverBrokerage}
        // With no account in scope the overview shows one row that picks the account into the
        // header scope, not a second picker box; the recovery workspace appears once one is chosen.
        variant={showOverview && fundAccountId ? "full" : "row"}
        reviewHref={`${WORKSTATION_ROUTE_CATALOG.trading}${search}#brokerage-recovery`}
      />

      {showPositions && fundAccountId && (
        <DecisionStudies key={fundAccountId} account={fundAccountId} onAction={() => {
          void Promise.all([executionEvidence.refresh(), tradingReadiness.refresh(), governedApprovals.refresh()]);
        }} />
      )}

      {showOverview ? tradingConfidence : null}

      {/* The overview leads with its main lists: the position book, then the order blotter. */}
      {showPositions || showOverview ? (
      <section id={showOverview ? "trading-positions" : "trading-actions"} className="workspace-section-band" aria-label="Position book and selected detail">
      <WorkspaceWorkbenchShell label="Trading positions workbench" switchInspector
        switchHeading={compact ? (
          <div className="flex items-center gap-2">
            <CardTitle className="flex items-center gap-2 text-base">
              <Wallet className="h-4 w-4 text-primary" />
              Positions
            </CardTitle>
            <CockpitChip label="Rows" value={blotterVm.positionsAvailable ? String(blotterVm.positionRows.length) : VALUE_STATE_LABELS.unavailable} />
          </div>
        ) : undefined}
        selectedPanelId={blotterVm.positionDetailId}
        inspectorRole="region" inspectorLabel={showOverview ? "Selected position inspector" : undefined} inspector={(
<div className="min-w-0">
          <TradingBlotterDetailPanel
            id={blotterVm.positionDetailId}
            objectType="Position"
            detail={blotterVm.selectedPosition}
            emptyText={blotterVm.positionEmptyText}
            action={selectedPositionRow ? (
              <Button
                size="sm"
                variant="destructive"
                aria-label={selectedPositionRow.closeAriaLabel}
                onClick={() => confirmVm.openConfirm({ kind: "close-position", positionKey: selectedPositionRow.positionKey, symbol: selectedPositionRow.symbol, side: selectedPositionRow.side, quantity: selectedPositionRow.quantity })}
              >
                {selectedPositionRow.closeTitleLabel}
              </Button>
            ) : null}
            identity={scopedPositionRecord ? <RecordIdentitySpine record={scopedPositionRecord} context={positionContext} /> : null}
          />
        </div>
      )}>

        <Card className="panel-surface" {...positionSourceAttributes(positionSource)}>
          <CardHeader className={compact ? "px-3 py-1" : undefined}>
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div>
                {!compact && (
                  <CardTitle className="flex items-center gap-2 text-base">
                    <Wallet className="h-4 w-4 text-primary" />
                    Positions
                  </CardTitle>
                )}
                <p className="mt-1 text-xs text-muted-foreground" data-testid="trading-position-source">
                  Source: {positionSource.label}. Portfolio holdings cover every account and can differ.{" "}
                  <Link className="underline underline-offset-2" to="/portfolio#compare-sources">Compare with Portfolio holdings</Link>
                </p>
                {(!compact || !blotterVm.positionsAvailable) && (
                  <CardDescription className="mt-2">
                    {blotterVm.positionsAvailable
                      ? "Select a holding to keep risk, exposure, and guardrail context visible."
                      : "The position book could not be verified."}
                  </CardDescription>
                )}
              </div>
              {!compact && <CockpitChip label="Rows" value={blotterVm.positionsAvailable ? String(blotterVm.positionRows.length) : VALUE_STATE_LABELS.unavailable} />}
            </div>
          </CardHeader>
          <CardContent className="space-y-3">
            {!blotterVm.positionsAvailable ? <p role="status">{blotterVm.positionEmptyText}</p> : (
            <TableWorkbench
              workbenchId="trading-positions" sourceKey={fundAccountId ?? `default:${data.brokerage.account}`}
              sourceDescription="All positions in the current authorized workspace snapshot; source decimal text and recorded money strings retained without recalculation."
              completePopulation getSearchText={(row) => `${row.symbol} ${row.side} ${row.quantity} ${row.exposure}`}
              compactToolbar={compact}
              scrollLabel={compact ? "Scroll positions columns" : undefined}
              ariaLabel={blotterVm.positionsTableLabel}
              caption="Select a position to update the position detail status window."
              columns={positionColumns}
              rows={blotterVm.positionRows}
              getRowId={(position) => position.id}
              getRowAriaLabel={(position) => position.ariaLabel}
              getRowSelectAriaLabel={(position) => position.selectAriaLabel}
              getRowAriaControls={(position) => position.detailPanelId}
              getRowAriaExpanded={(position) => position.ariaExpanded}
              selectedRowId={blotterVm.selectedPositionRowId}
              onRowSelect={(position) => blotterVm.selectPosition(position.id)}
              emptyText={blotterVm.positionEmptyText}
            />
            )}
          </CardContent>
        </Card>

        </WorkspaceWorkbenchShell>
      </section>
      ) : null}

      {showOrders || showOverview ? (
      <section id={showOverview ? "trading-orders" : "trading-actions"} className="workspace-section-band" aria-label="Order blotter and selected detail">
      <WorkspaceWorkbenchShell label="Trading orders workbench" switchInspector
        switchHeading={compact ? orderHeading : undefined}
        selectedPanelId={blotterVm.executionDetailId}
        inspectorRole="region" inspectorLabel={showOverview ? "Selected order inspector" : undefined} inspector={(
<div className="min-w-0">
          {/* Orders and fills share one pane keyed to the row selected last. */}
          <TradingBlotterDetailPanel
            id={blotterVm.executionDetailId}
            objectType={!refusedOrder && blotterVm.selectedExecutionKind === "fill" ? "Fill" : "Order"}
            detail={refusedOrder ? null : blotterVm.selectedExecution}
            emptyText={refusedOrder ? refusedOrderNote(refusedOrder) : blotterVm.executionEmptyText}
            action={!refusedOrder && blotterVm.selectedExecutionKind === "order" && selectedOrderRow ? (
              <Button
                size="sm"
                variant="destructive"
                aria-label={selectedOrderRow.cancelAriaLabel}
                onClick={() => confirmVm.openConfirm({ kind: "cancel-order", orderId: selectedOrderRow.orderId })}
              >
                {selectedOrderRow.cancelTitleLabel}
              </Button>
            ) : null}
          />
          {journeyOrderId && fundAccountId ? <OrderTimelinePanel accountId={fundAccountId} orderId={journeyOrderId} attemptId={refusedOrder?.order.attemptId} /> : null}
          {journeyOrderId ? <ExecutionJourneyPanel key={`${fundAccountId}:${data.brokerage.account}:${journeyOrderId}`} orderId={journeyOrderId} fills={data.fills} /> : null}
        </div>
      )}>

        <div className="min-w-0 space-y-4">
        <Card className="panel-surface">
          {!compact && <CardHeader className="px-3 py-2">{orderHeading}</CardHeader>}
          {orderTicket.open && (
            <TradingOrderTicketForm
              orderTicket={orderTicket}
              preview={<>
                <OrderPreviewPanel preview={orderTicket.preview} />
                <HeldExposurePanel symbol={orderTicket.controls.symbol.value} side={orderTicket.controls.side.value} quantity={orderTicket.controls.quantity.value} />
                <OrderLossStudyLink symbol={orderTicket.controls.symbol.value} side={orderTicket.controls.side.value}
                  quantity={orderTicket.controls.quantity.value} fundAccountId={fundAccountId} />
                <BrokerOrderTermsPanel declaration={orderTicket.declaration} orderType={orderTicket.controls.type.value} sessionIntent={orderTicket.sessionIntent} />
                <ServerOrderPreviewPanel
                  journal={orderTicket.journalFeedback}
                  preview={orderTicket.serverPreview} error={orderTicket.serverPreviewError}
                  loading={orderTicket.serverPreviewLoading} expired={orderTicket.serverPreviewExpired}
                  sessionIntent={orderTicket.sessionIntent} onSessionIntent={orderTicket.setSessionIntent}
                  onRefresh={orderTicket.refreshServerPreview}
                />
                <SizeSuggestionPanel preview={orderTicket.journalFeedback ? null : orderTicket.serverPreview}
                  buildRequest={() => ({ ...buildOrderSubmitRequest(orderTicket.form, orderTicket.ticketAccountId), sessionIntent: orderTicket.sessionIntent })}
                  onUse={(quantity) => {
                    orderTicket.updateField("quantity", quantity);
                    document.getElementById(orderTicket.controls.quantity.id)?.focus();
                  }} />
              </>}
            />
          )}
          {!orderTicket.open && (
            <OrderStatusBanner
              successText={orderTicket.successText}
              parkedText={orderTicket.parkedText}
              interruptedText={orderTicket.phase === "interrupted" ? orderTicket.statusAnnouncement : null}
              riskWarnings={orderTicket.riskWarnings}
            />
          )}
          {!orderTicket.open && orderTicket.phase === "reconciliation" ? (
            <CardContent className="border-b border-border/60 py-3">
              <p role="status" className="text-sm text-warning">{orderTicket.errorText}</p>
            </CardContent>
          ) : null}
          <CardContent className="space-y-3 px-3 py-2">
            {!blotterVm.ordersAvailable ? <p role="status">{blotterVm.orderEmptyText}</p> : (
            <TableWorkbench
              workbenchId="trading-orders" sourceKey={fundAccountId ?? `default:${data.brokerage.account}`}
              sourceDescription="This table shows authorized open orders. Account, session and table filters do not limit the order manager’s cancel-all action."
              exportContext={{ "Price basis": TRADING_QUOTE_PRICE_BASIS }}
              completePopulation getSearchText={(row) => `${row.orderId} ${row.symbol} ${row.side} ${row.type} ${row.status}`}
              compactToolbar={compact}
              scrollLabel={compact ? "Scroll orders columns" : undefined}
              ariaLabel={blotterVm.ordersTableLabel}
              caption="Select an order to update the order detail status window."
              columns={orderColumns}
              rows={blotterVm.orderRows}
              getRowId={(order) => order.id}
              getRowAriaLabel={(order) => order.ariaLabel}
              getRowSelectAriaLabel={(order) => order.selectAriaLabel}
              getRowAriaControls={() => blotterVm.executionDetailId}
              getRowAriaExpanded={(order) => !refusedOrder && order.ariaExpanded}
              selectedRowId={blotterVm.selectedOrderRowId}
              onRowSelect={(order) => { setRefusedOrder(null); blotterVm.selectOrder(order.id); }}
              emptyText={blotterVm.orderEmptyText}
            />)}
            <p className="text-xs text-muted-foreground">{TRADING_QUOTE_PRICE_BASIS}</p>
          </CardContent>
        </Card>

        <Card className="panel-surface">
          <CardHeader>
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div>
                <CardTitle className="flex items-center gap-2 text-base">
                  <CandlestickChart className="h-4 w-4 text-primary" />
                  Recent fills
                </CardTitle>
                <CardDescription className="mt-2">
                  Select a fill to inspect execution venue, price, and linked order context.
                </CardDescription>
              </div>
              <CockpitChip label="Rows" value={blotterVm.ordersAvailable ? String(blotterVm.fillRows.length) : VALUE_STATE_LABELS.unavailable} />
            </div>
          </CardHeader>
          <CardContent className="space-y-3">
            {!blotterVm.ordersAvailable ? <p role="status">{blotterVm.fillEmptyText}</p> : (
            <TableWorkbench
              workbenchId="trading-fills" sourceKey={fundAccountId ?? `default:${data.brokerage.account}`}
              sourceDescription="All recent fills in the authorized workspace snapshot, not a complete historical execution ledger."
              exportContext={{ "Price basis": TRADING_QUOTE_PRICE_BASIS }}
              completePopulation getSearchText={(row) => `${row.fillId} ${row.orderId} ${row.symbol} ${row.side} ${row.venue}`}
              compactToolbar={compact}
              scrollLabel={compact ? "Scroll fills columns" : undefined}
              ariaLabel={blotterVm.fillsTableLabel}
              caption="Select a fill to update the fill detail status window."
              columns={exportedFillColumns}
              rows={blotterVm.fillRows}
              getRowId={(fill) => fill.id}
              getRowAriaLabel={(fill) => fill.ariaLabel}
              getRowSelectAriaLabel={(fill) => fill.selectAriaLabel}
              getRowAriaControls={() => blotterVm.executionDetailId}
              getRowAriaExpanded={(fill) => !refusedOrder && fill.ariaExpanded}
              selectedRowId={blotterVm.selectedFillRowId}
              onRowSelect={(fill) => { setRefusedOrder(null); blotterVm.selectFill(fill.id); }}
              emptyText={blotterVm.fillEmptyText}
            />)}
          </CardContent>
        </Card>
        {showOrders && fundAccountId ? <RefusedOrdersPanel accountId={fundAccountId} selected={refusedOrder}
          onSelect={setRefusedOrder} detailPanelId={blotterVm.executionDetailId} /> : null}
        </div>

        </WorkspaceWorkbenchShell>
      </section>
      ) : null}

      {showOrders ? (
        <ExecutionJournalSection accountId={fundAccountId} />
      ) : null}

      {showOverview ? (
      <section id="trading-posture" className="workspace-section-band" aria-label="Trading readiness">
      {/* Secondary to the blotters, so collapsed by default. */}
      <TechnicalDetails label="Readiness checks" contentClassName="p-0">
      <AcceptanceStatusCard
        items={cockpitAcceptance}
        readinessVm={tradingReadiness}
      />
      </TechnicalDetails>

      <div
        role="region"
        aria-label={shellVm.workflowStrip.ariaLabel}
        className="panel-surface flex flex-wrap items-center gap-3 px-4 py-3"
      >
        <span className={cn("mr-1 text-xs font-semibold text-muted-foreground", usesTrackedCaps(shellVm.workflowStrip.eyebrow) && "type-label--caps")}>
          {shellVm.workflowStrip.eyebrow}
        </span>
        {shellVm.workflowStrip.chips.map((chip) => (
          <CockpitChip key={chip.label} label={chip.label} value={chip.value} />
        ))}
        <span id={shellVm.workflowStrip.statusId} className="sr-only" aria-live="polite">
          {shellVm.workflowStrip.statusText}
        </span>
        {shellVm.workflowStrip.commands.map((command) => (
          <WorkflowPanelButton
            key={command.id}
            command={command}
            onOpen={() => shellVm.openWorkflowPanel(command.id)}
          />
        ))}
      </div>
      </section>
      ) : null}

      {showRisk ? (
      <section id="trading-exceptions" className="workspace-section-band" aria-labelledby="trading-exceptions-heading">
        <div className="workspace-section-subheader">
          <div className="min-w-0">
            <p className="eyebrow-label">Exceptions</p>
            <h3 id="trading-exceptions-heading" className="workspace-section-title">Risk and adapter exceptions</h3>
          </div>
        </div>
        <Card id="risk-limits" className="panel-surface mb-4 min-w-0 scroll-mt-6">
          <CardHeader>
            <CardTitle className="text-base">Room left before each limit</CardTitle>
            <CardDescription>How much of each risk limit is used and how much more fits, nearest limit first.</CardDescription>
          </CardHeader>
          <CardContent>
            <RiskHeadroomBoard guardrails={data.risk.guardrails} activeGuardrails={data.risk.activeGuardrails} />
          </CardContent>
        </Card>
      <section className="grid min-w-0 gap-4 xl:grid-cols-[minmax(0,1.1fr)_minmax(0,0.9fr)]">
        <Card className="panel-surface min-w-0">
          <CardHeader>
            <div className="eyebrow-label">Risk State</div>
            <CardTitle className="flex items-center gap-2">
              <Activity className="h-5 w-5 text-primary" />
              Paper risk cockpit
            </CardTitle>
            <CardDescription>{data.risk.summary}</CardDescription>
          </CardHeader>
          <CardContent className="grid gap-4 md:grid-cols-3">
            <Stat label="State" value={data.risk.state} tone={riskTone[data.risk.state]} />
            {/* Scope named on the label: these are the paper session's risk figures, not the
                Portfolio header's gross exposure over live holdings. */}
            <Stat label="Net exposure · paper session" value={data.risk.netExposure} />
            <Stat label="Gross exposure · paper session" value={data.risk.grossExposure} />
            <LossStudyStat fundAccountId={fundAccountId} />
            <Stat label="Max Drawdown" value={data.risk.maxDrawdown} />
            <Stat label="Buying Power Used" value={data.risk.buyingPowerUsed} />
          </CardContent>
          <CardContent className="pt-0">
            <div className="rounded-xl border border-border/70 bg-background/80 p-4">
              <ExecutionControlsHeader
                executionEvidence={executionEvidence}
                onConfirm={confirmVm.openConfirm}
              />
              <span className="sr-only" aria-live="polite">{executionEvidence.statusAnnouncement}</span>
              {executionEvidence.errorText && (
                <p role="alert" className="mb-2 rounded-md border border-warning/35 bg-warning/10 px-3 py-2 text-xs text-warning">
                  {executionEvidence.errorText}
                </p>
              )}
              {executionEvidence.controlsPanel ? (
                <TechnicalDetails label="Audit details">
                  <dl
                    aria-label={executionEvidence.controlsPanel.ariaLabel}
                    className="grid gap-2 text-xs text-muted-foreground sm:grid-cols-2"
                  >
                    {executionEvidence.controlsPanel.rows.map((row) => (
                      <div key={row.id} className="rounded-md border border-border/60 bg-secondary/20 px-2.5 py-2">
                        <dt>{row.label}:</dt>
                        <dd className="mt-1 break-words font-mono text-foreground">{row.value}</dd>
                      </div>
                    ))}
                  </dl>
                </TechnicalDetails>
              ) : (
                <p className="text-xs text-muted-foreground">{executionEvidence.controlsEmptyText}</p>
              )}
            </div>
            <TradingRiskControls governedApprovals={governedApprovals} />
          </CardContent>
        </Card>

        <Card className="panel-surface-strong min-w-0 bg-panel-strong">
          <CardHeader>
            <div className="eyebrow-label">Brokerage connection</div>
            <CardTitle className="flex items-center gap-2">
              <Cable className="h-5 w-5 text-primary" />
              Execution adapter health
            </CardTitle>
            {brokerageDescription ? <CardDescription>{brokerageDescription}</CardDescription> : null}
          </CardHeader>
          <CardContent className="space-y-3 text-sm">
            <KeyValueRow label="Provider" value={data.brokerage.provider} />
            <KeyValueRow label="Account" value={data.brokerage.account} />
            <KeyValueRow label="Environment" value={data.brokerage.environment.toUpperCase()} />
            <KeyValueRow label="Connection" value={data.brokerage.connection} tone={wiringTone[data.brokerage.connection]} />
            <KeyValueRow label="Last heartbeat" value={data.brokerage.lastHeartbeat} />
            <KeyValueRow label="Order ingress" value={data.brokerage.orderIngress} />
            <KeyValueRow label="Fill feed" value={data.brokerage.fillFeed} />
          </CardContent>
        </Card>
      </section>
      <CancelAllIncidentPanel fundAccountId={operatingFundAccountId} />
      </section>
      ) : null}

      {showOverview ? (
      <section id="trading-history" className="workspace-section-band" aria-label="Paper session history and execution evidence">
      {/* Secondary to the blotters, so collapsed by default. */}
      <TechnicalDetails label="Paper sessions and execution evidence">
      <section className="grid gap-4 xl:grid-cols-2">
        {/* Paper session management */}
        <Card className="panel-surface">
          <CardHeader>
            <div className="flex items-center justify-between">
              <CardTitle className="flex items-center gap-2 text-base">
                <Layers className="h-4 w-4 text-primary" />
                Paper sessions
              </CardTitle>
              <Button
                size="sm"
                variant="outline"
                onClick={paperSessions.toggleCreateForm}
                aria-expanded={paperSessions.showCreateForm}
                aria-controls={paperSessions.formPanelId}
                aria-label={paperSessions.toggleCreateButtonAriaLabel}
                disabled={paperSessions.isBusy && !paperSessions.showCreateForm}
                disabledReason={paperSessions.toggleCreateButtonDisabledReason}
              >
                <PlusCircle className="mr-2 h-4 w-4" aria-hidden="true" />
                {paperSessions.toggleCreateButtonLabel}
              </Button>
            </div>
            <CardDescription>Manage paper trading sessions and initial capital allocation.</CardDescription>
          </CardHeader>

          <span className="sr-only" aria-live="polite">{paperSessions.statusAnnouncement}</span>

          {paperSessions.errorText && (
            <CardContent className="pt-0 pb-2">
              <div role="alert" className="rounded-lg border border-danger/30 bg-danger/10 px-4 py-3 text-sm text-danger flex items-center gap-2">
                <XCircle className="h-4 w-4 shrink-0" aria-hidden="true" />
                {paperSessions.errorText}
              </div>
            </CardContent>
          )}

          {paperSessions.showCreateForm && (
            <CardContent id={paperSessions.formPanelId} className="border-b border-border/60 pb-6">
              <form
                onSubmit={(event) => { event.preventDefault(); void paperSessions.createSession(); }}
                className="space-y-4"
                aria-describedby={paperSessions.formDescriptionId}
              >
                <div className="grid gap-3 sm:grid-cols-2">
                  <div className="space-y-1">
                    <label htmlFor={paperSessions.strategyIdField.id} className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(paperSessions.strategyIdField.label) && "type-label--caps")}>
                      {paperSessions.strategyIdField.label}
                    </label>
                    <Input
                      id={paperSessions.strategyIdField.id}
                      type={paperSessions.strategyIdField.type}
                      placeholder={paperSessions.strategyIdField.placeholder}
                      value={paperSessions.strategyIdField.value}
                      autoComplete={paperSessions.strategyIdField.autoComplete}
                      aria-label={paperSessions.strategyIdField.ariaLabel}
                      aria-describedby={joinDescribedByIds(
                        paperSessions.strategyIdField.describedBy,
                        `${paperSessions.strategyIdField.id}-disabled-reason`
                      )}
                      disabled={paperSessions.strategyIdField.disabled}
                      error={paperSessions.strategyIdField.invalid}
                      onChange={(e) => paperSessions.updateField(paperSessions.strategyIdField.field, e.target.value)}
                      className="font-mono"
                    />
                  </div>
                  <div className="space-y-1">
                    <label htmlFor={paperSessions.initialCashField.id} className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(paperSessions.initialCashField.label) && "type-label--caps")}>
                      {paperSessions.initialCashField.label}
                    </label>
                    <Input
                      id={paperSessions.initialCashField.id}
                      type={paperSessions.initialCashField.type}
                      min={paperSessions.initialCashField.min}
                      step={paperSessions.initialCashField.step}
                      value={paperSessions.initialCashField.value}
                      autoComplete={paperSessions.initialCashField.autoComplete}
                      aria-label={paperSessions.initialCashField.ariaLabel}
                      aria-describedby={joinDescribedByIds(
                        paperSessions.initialCashField.describedBy,
                        `${paperSessions.initialCashField.id}-disabled-reason`
                      )}
                      disabled={paperSessions.initialCashField.disabled}
                      error={paperSessions.initialCashField.invalid}
                      onChange={(e) => paperSessions.updateField(paperSessions.initialCashField.field, e.target.value)}
                      className="font-mono"
                      required
                    />
                  </div>
                </div>
                <p id={paperSessions.formDescriptionId} className="text-xs text-muted-foreground">
                  {paperSessions.formRequirementText}
                </p>
                <div className="panel-action-zone justify-start">
                  <Button
                    type="submit"
                    size="sm"
                    disabled={!paperSessions.canSubmitCreate}
                    disabledReason={paperSessions.createButtonDisabledReason}
                    busy={paperSessions.createButtonBusy}
                    busyLabel={paperSessions.createButtonBusyLabel}
                    aria-label={paperSessions.createButtonAriaLabel}
                  >
                    {paperSessions.createButtonLabel}
                  </Button>
                  <Button
                    type="button"
                    size="sm"
                    variant="outline"
                    onClick={paperSessions.closeCreateForm}
                    disabled={!paperSessions.canCloseCreateForm}
                    disabledReason={paperSessions.cancelCreateButtonDisabledReason}
                  >
                    {paperSessions.cancelCreateButtonLabel}
                  </Button>
                </div>
              </form>
            </CardContent>
          )}

          <CardContent>
            {paperSessions.rows.length === 0 ? (
              <p className="text-sm text-muted-foreground py-4 text-center">
                {paperSessions.emptyText}
              </p>
            ) : (
              <div className="space-y-2">
                {paperSessions.rows.map((session) => (
                  <div
                    key={session.sessionId}
                    role="group"
                    aria-label={session.ariaLabel}
                    className={cn(
                      "flex items-center justify-between rounded-lg border px-4 py-3",
                      session.isSelected
                        ? "border-primary/40 bg-primary/10"
                        : "border-border/70 bg-secondary/20"
                    )}
                  >
                    <div className="min-w-0 flex-1">
                      <div className="font-mono text-sm text-foreground truncate">{session.sessionId}</div>
                      <div className="text-xs text-muted-foreground mt-0.5">
                        {session.strategyId} · {session.initialCashText} · {session.statusLabel}
                      </div>
                    </div>
                    <div className="panel-action-zone ml-4 shrink-0">
                      <Button
                        size="sm"
                        variant="outline"
                        onClick={() => { void paperSessions.restoreSession(session.sessionId); }}
                        disabled={!session.canRestore}
                        disabledReason={session.restoreDisabledReason}
                        aria-label={session.restoreAriaLabel}
                      >
                        {session.restoreButtonLabel}
                      </Button>
                      <Button
                        size="sm"
                        variant="outline"
                        onClick={() => { void paperSessions.verifySessionReplay(session.sessionId); }}
                        disabled={!session.canVerify}
                        disabledReason={session.verifyDisabledReason}
                        aria-label={session.verifyAriaLabel}
                      >
                        {session.verifyButtonLabel}
                      </Button>
                      {session.isActive && (
                        <Button
                          size="sm"
                          variant="destructive"
                          onClick={() => openSessionCloseConfirmation(session.sessionId)}
                          disabled={!session.canClose}
                          disabledReason={session.closeDisabledReason}
                          aria-label={session.closeAriaLabel}
                        >
                          {session.closeButtonLabel}
                        </Button>
                      )}
                    </div>
                  </div>
                ))}
              </div>
            )}
            {paperSessions.selectedSessionLabel && (
              <p className="mt-3 text-xs text-muted-foreground">{paperSessions.selectedSessionLabel}</p>
            )}
            {paperSessions.detail && (
              <PaperSessionDetailPanelView detail={paperSessions.detail} />
            )}
            <div
              role="region"
              aria-label={executionEvidence.auditListLabel}
              className="mt-4 rounded-lg border border-border/70 bg-secondary/20 p-4"
            >
              <div className="mb-2 flex flex-wrap items-center justify-between gap-2">
                <p className={cn("text-xs font-semibold text-muted-foreground", usesTrackedCaps(executionEvidence.auditTitle) && "type-label--caps")}>
                  {executionEvidence.auditTitle}
                </p>
                <span className="font-mono text-xs text-muted-foreground">{executionEvidence.auditCountLabel}</span>
              </div>
              {executionEvidence.auditRows.length === 0 ? (
                <p className="text-xs text-muted-foreground">{executionEvidence.auditEmptyText}</p>
              ) : (
                <div className="space-y-2">
                  {executionEvidence.auditRows.map((entry) => (
                    <div
                      key={entry.id}
                      role="group"
                      aria-label={entry.ariaLabel}
                      className="rounded-lg border border-border/60 bg-background/70 px-3 py-2"
                    >
                      <div className="flex items-center justify-between gap-3 text-xs">
                        <span className="font-semibold text-foreground">{entry.action}</span>
                        <span
                          className={cn(
                            "font-mono",
                            entry.outcomeTone === "danger"
                              ? "text-danger"
                              : entry.outcomeTone === "success"
                                ? "text-success"
                                : "text-warning"
                          )}
                        >
                          {entry.outcome}
                        </span>
                      </div>
                      <p className="mt-1 text-xs text-muted-foreground">{entry.message}</p>
                      <p className="mt-1 font-mono text-xs text-muted-foreground">{entry.metadataText}</p>
                      {entry.technicalMetadataText ? (
                        <TechnicalDetails label="Execution references" className="mt-2">
                          <p className="break-all font-mono text-xs text-muted-foreground">
                            {entry.technicalMetadataText}
                          </p>
                        </TechnicalDetails>
                      ) : null}
                    </div>
                  ))}
                </div>
              )}
            </div>
          </CardContent>
        </Card>

        {/* Strategy lifecycle controls — moved to sheet; trigger in Workflow Tools strip */}
      </section>
      </TechnicalDetails>
      </section>
      ) : null}

      {/* ---- Strategy Controls Sheet ---- */}
      <Sheet open={shellVm.strategySheetOpen} onOpenChange={(open) => shellVm.setWorkflowPanelOpen("strategy", open)}>
        <SheetContent id="strategy-lifecycle-panel" aria-labelledby="strategy-lifecycle-title" aria-describedby="strategy-lifecycle-description">
          <SheetHeader>
            <SheetTitle id="strategy-lifecycle-title">
              <PlayCircle className="h-4 w-4 text-primary" />
              {strategyLifecycle.title}
            </SheetTitle>
            <SheetDescription id="strategy-lifecycle-description">{strategyLifecycle.description}</SheetDescription>
            <SheetCloseButton onClick={() => shellVm.closeWorkflowPanel("strategy")} />
          </SheetHeader>
          <SheetBody>
            <div className="space-y-1">
              <label htmlFor={strategyLifecycle.strategyIdInputId} className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(strategyLifecycle.strategyIdLabel) && "type-label--caps")}>
                {strategyLifecycle.strategyIdLabel}
              </label>
              <Input
                id={strategyLifecycle.strategyIdInputId}
                type="text"
                placeholder={strategyLifecycle.strategyIdPlaceholder}
                value={strategyLifecycle.strategyId}
                aria-describedby={`${strategyLifecycle.strategyIdHelpId} ${strategyLifecycle.strategyIdStatusId}`}
                onChange={(e) => strategyLifecycle.updateStrategyId(e.target.value)}
                className="w-full font-mono text-sm"
              />
              <p id={strategyLifecycle.strategyIdHelpId} className="text-xs text-muted-foreground">
                {strategyLifecycle.helpText}
              </p>
              <p id={strategyLifecycle.strategyIdStatusId} role="status" className="text-xs text-muted-foreground">
                {strategyLifecycle.statusText}
              </p>
              <span className="sr-only" aria-live="polite">{strategyLifecycle.statusAnnouncement}</span>
            </div>
            <div className="flex flex-wrap gap-3">
              <Button
                size="sm"
                variant="outline"
                aria-label={strategyLifecycle.pauseAriaLabel}
                onClick={strategyLifecycle.openPauseConfirm}
                disabled={!strategyLifecycle.canPause}
                disabledReason={strategyLifecycle.pauseDisabledReason}
              >
                <PauseCircle className="mr-2 h-4 w-4" />
                {strategyLifecycle.pauseButtonLabel}
              </Button>
              <Button
                size="sm"
                variant="destructive"
                aria-label={strategyLifecycle.stopAriaLabel}
                onClick={strategyLifecycle.openStopConfirm}
                disabled={!strategyLifecycle.canStop}
                disabledReason={strategyLifecycle.stopDisabledReason}
              >
                <StopCircle className="mr-2 h-4 w-4" />
                {strategyLifecycle.stopButtonLabel}
              </Button>
            </div>
          </SheetBody>
        </SheetContent>
      </Sheet>

      {/* ---- Session Replay Sheet ---- */}
      <Sheet open={shellVm.replaySheetOpen} onOpenChange={(open) => shellVm.setWorkflowPanelOpen("replay", open)}>
        <SheetContent id="session-replay-panel" aria-labelledby={sessionReplay.sectionTitleId} aria-describedby={sessionReplay.sectionDescriptionId}>
          <SheetHeader>
            <SheetTitle id={sessionReplay.sectionTitleId}>
              <RotateCcw className="h-4 w-4 text-primary" />
              {sessionReplay.sectionTitle}
            </SheetTitle>
            <SheetDescription id={sessionReplay.sectionDescriptionId}>{sessionReplay.sectionDescription}</SheetDescription>
            <SheetCloseButton onClick={() => shellVm.closeWorkflowPanel("replay")} />
          </SheetHeader>
          <SheetBody className="space-y-3">
            <div className="grid gap-2">
              <label htmlFor={sessionReplay.fileSelectId} className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(sessionReplay.fileSelectLabel) && "type-label--caps")}>
                {sessionReplay.fileSelectLabel}
              </label>
              <Select
                id={sessionReplay.fileSelectId}
                aria-label={sessionReplay.fileSelectAriaLabel}
                value={sessionReplay.selectedFilePath}
                onChange={(e) => sessionReplay.selectReplayFile(e.target.value)}
                disabled={sessionReplay.loadingFiles || sessionReplay.fileOptions.length === 0}
                aria-describedby={sessionReplay.fileSelectDescribedBy}
              >
                {sessionReplay.fileOptions.length === 0 ? (
                  <option value="">{sessionReplay.fileEmptyOptionText}</option>
                ) : sessionReplay.fileOptions.map((file) => (
                  <option key={file.path} value={file.path} aria-label={file.ariaLabel}>
                    {file.name}
                  </option>
                ))}
              </Select>
            </div>

            <div className="grid gap-3 lg:grid-cols-[minmax(7rem,9rem)_1fr] lg:items-end">
              <div className="grid gap-1.5">
                <label htmlFor={sessionReplay.speedInputId} className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(sessionReplay.speedLabel) && "type-label--caps")}>
                  {sessionReplay.speedLabel}
                </label>
                <Input
                  id={sessionReplay.speedInputId}
                  aria-label={sessionReplay.speedAriaLabel}
                  value={sessionReplay.replaySpeed}
                  onChange={(e) => sessionReplay.updateReplaySpeed(e.target.value)}
                  aria-describedby={sessionReplay.speedDescribedBy}
                  inputMode="decimal"
                  error={Boolean(sessionReplay.speedValidationText)}
                />
                <span id={sessionReplay.speedHelpId} className="text-xs text-muted-foreground">
                  {sessionReplay.speedHelpText}
                </span>
              </div>
              <div className="flex flex-col gap-2 sm:flex-row sm:flex-wrap">
                <Button
                  size="sm"
                  onClick={sessionReplay.startReplay}
                  disabled={!sessionReplay.canStart}
                  disabledReason={sessionReplay.startDisabledReason}
                >
                  {sessionReplay.startButtonLabel}
                </Button>
                <Button
                  size="sm"
                  variant="outline"
                  onClick={sessionReplay.pauseReplay}
                  disabled={!sessionReplay.canPause}
                  disabledReason={sessionReplay.pauseDisabledReason}
                >
                  <PauseCircle className="mr-2 h-4 w-4" />
                  {sessionReplay.pauseButtonLabel}
                </Button>
                <Button
                  size="sm"
                  variant="outline"
                  onClick={sessionReplay.resumeReplay}
                  disabled={!sessionReplay.canResume}
                  disabledReason={sessionReplay.resumeDisabledReason}
                >
                  <PlayCircle className="mr-2 h-4 w-4" />
                  {sessionReplay.resumeButtonLabel}
                </Button>
                <Button
                  size="sm"
                  variant="outline"
                  onClick={sessionReplay.stopReplay}
                  disabled={!sessionReplay.canStop}
                  disabledReason={sessionReplay.stopDisabledReason}
                >
                  <StopCircle className="mr-2 h-4 w-4" />
                  {sessionReplay.stopButtonLabel}
                </Button>
              </div>
            </div>

            <div className="grid gap-3 lg:grid-cols-[minmax(8rem,10rem)_1fr] lg:items-end">
              <div className="grid gap-1.5">
                <label htmlFor={sessionReplay.seekInputId} className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(sessionReplay.seekLabel) && "type-label--caps")}>
                  {sessionReplay.seekLabel}
                </label>
                <Input
                  id={sessionReplay.seekInputId}
                  aria-label={sessionReplay.seekAriaLabel}
                  value={sessionReplay.seekMs}
                  onChange={(e) => sessionReplay.updateSeekMs(e.target.value)}
                  aria-describedby={sessionReplay.seekDescribedBy}
                  inputMode="numeric"
                  error={Boolean(sessionReplay.seekValidationText)}
                />
                <span id={sessionReplay.seekHelpId} className="text-xs text-muted-foreground">
                  {sessionReplay.seekHelpText}
                </span>
              </div>
              <div className="flex flex-col gap-2 sm:flex-row sm:flex-wrap">
                <Button
                  size="sm"
                  variant="outline"
                  onClick={sessionReplay.seekReplay}
                  disabled={!sessionReplay.canSeek}
                  disabledReason={sessionReplay.seekDisabledReason}
                >
                  {sessionReplay.seekButtonLabel}
                </Button>
                <Button
                  size="sm"
                  variant="outline"
                  onClick={sessionReplay.applyReplaySpeed}
                  disabled={!sessionReplay.canApplySpeed}
                  disabledReason={sessionReplay.applySpeedDisabledReason}
                >
                  <FastForward className="mr-2 h-4 w-4" />
                  {sessionReplay.applySpeedButtonLabel}
                </Button>
              </div>
            </div>

            <div
              id={sessionReplay.statusId}
              role={sessionReplay.statusPanel.role}
              aria-live={sessionReplay.statusPanel.ariaLive}
              aria-label={sessionReplay.statusPanel.ariaLabel}
              className={cn(
                "rounded-lg border px-3 py-2 text-xs",
                sessionReplayStatusPanelClass[sessionReplay.statusPanel.tone]
              )}
            >
              <div className="font-semibold">{sessionReplay.statusPanel.title}</div>
              <div className="mt-1">{sessionReplay.statusPanel.detail}</div>
            </div>
            {sessionReplay.activeErrorText && (
              <p id={sessionReplay.errorId} className="sr-only">
                {sessionReplay.activeErrorText}
              </p>
            )}
            <span className="sr-only" aria-live="polite">{sessionReplay.statusAnnouncement}</span>
          </SheetBody>
        </SheetContent>
      </Sheet>

      {/* ---- Promotion Gate Sheet ---- */}
      <Sheet open={promotionLink || shellVm.promotionSheetOpen} onOpenChange={(open) => open ? shellVm.setWorkflowPanelOpen("promotion", true) : closePromotion()}>
        <SheetContent id="promotion-gate-panel" aria-labelledby="promotion-gate-title" aria-describedby="promotion-gate-description">
          <SheetHeader>
            <SheetTitle id="promotion-gate-title">
              <FlaskConical className="h-4 w-4 text-primary" />
              {showRecord ? "Retained promotion" : promotionGate.evaluation?.targetMode?.toLowerCase() === "live"
                ? "Paper → Live promotion gate" : "Backtest → Paper promotion gate"}
            </SheetTitle>
            <SheetDescription id="promotion-gate-description">{showRecord ? "This decision records promotion only. Execution status is separate." : "Requires eligibility check before confirmation and audit refresh."}</SheetDescription>
            <SheetCloseButton onClick={closePromotion} />
          </SheetHeader>
          <SheetBody className="space-y-3">
            {showRecord ? record ? (
              <section className="space-y-3 break-words" aria-label="Promotion evidence">
                <h3>{record.strategyName} · {record.decision ?? "Decision unavailable"}</h3>
                <p>Promotion {record.promotionId} · {formatTimestamp(record.promotedAt, { precision: "second" })}</p>
                <p>Source · {record.sourceRunType} · {record.sourceRunId ?? VALUE_STATE_LABELS.unavailable}</p>
                <p>Target · {record.targetRunType} · {record.targetRunId ?? VALUE_STATE_LABELS.unavailable}</p>
                <p>Approved by {record.approvedBy ?? VALUE_STATE_LABELS.unavailable} · {record.approvalReason}</p>
                <p>Audit · {record.auditReference ?? VALUE_STATE_LABELS.unavailable}</p>
                <p>Evidence · {record.evidenceReferences?.join(", ") || VALUE_STATE_LABELS.unavailable}</p>
                {record.sourceRunId && <Link className="text-primary underline" to={investigationPath(record.sourceRunId, search)}>Investigate source result</Link>}
              </section>
            ) : <p role="status">{promotionGate.historyState === "loading" ? "Loading promotion…" :
              promotionGate.historyState === "failed" ? "Promotion history unavailable." :
              "No unique retained decision matches this link."}</p> : <>
            <div id="promotion-action-state" className="rounded-lg border border-border/70 bg-secondary/25 px-4 py-3">
              <div className="eyebrow-label">Action state</div>
              <p className="mt-2 text-sm font-semibold text-foreground">{promotionGate.nextActionText}</p>
              <div className="mt-2 grid gap-2 text-xs leading-5 text-muted-foreground md:grid-cols-2">
                <p>{promotionGate.approvalRequirementText}</p>
                <p>{promotionGate.rejectionRequirementText}</p>
              </div>
            </div>

            <span className="sr-only" aria-live="polite">{promotionGate.statusAnnouncement}</span>

            <div className="grid gap-3 sm:grid-cols-2">
              <label htmlFor={promotionGate.fields.runId.id} className="grid gap-1 text-sm">
                <span className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(promotionGate.fields.runId.label) && "type-label--caps")}>{promotionGate.fields.runId.label}</span>
                <Input
                  id={promotionGate.fields.runId.id}
                  aria-label={promotionGate.fields.runId.ariaLabel}
                  placeholder={promotionGate.fields.runId.placeholder}
                  value={promotionGate.form.runId}
                  onChange={(e) => promotionGate.updateField(promotionGate.fields.runId.field, e.target.value)}
                  aria-describedby={promotionGate.fields.runId.describedBy ?? undefined}
                  disabled={promotionGate.busy}
                  className="w-full font-mono text-sm"
                />
                {promotionGate.fields.runId.helpText ? (
                  <span id={promotionGate.fields.runId.helpId ?? undefined} className="text-xs text-muted-foreground">{promotionGate.fields.runId.helpText}</span>
                ) : null}
              </label>
              <label htmlFor={promotionGate.fields.approvedBy.id} className="grid gap-1 text-sm">
                <span className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(promotionGate.fields.approvedBy.label) && "type-label--caps")}>{promotionGate.fields.approvedBy.label}</span>
                <Input
                  id={promotionGate.fields.approvedBy.id}
                  aria-label={promotionGate.fields.approvedBy.ariaLabel}
                  placeholder={promotionGate.fields.approvedBy.placeholder}
                  value={promotionGate.form.approvedBy}
                  onChange={(e) => promotionGate.updateField(promotionGate.fields.approvedBy.field, e.target.value)}
                  aria-describedby={promotionGate.fields.approvedBy.describedBy ?? undefined}
                  disabled={promotionGate.busy}
                  className="w-full text-sm"
                  required={promotionGate.fields.approvedBy.required}
                />
              </label>
            </div>
            <label htmlFor={promotionGate.fields.approvalReason.id} className="grid gap-1 text-sm">
              <span className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(promotionGate.fields.approvalReason.label) && "type-label--caps")}>{promotionGate.fields.approvalReason.label}</span>
              <Input
                id={promotionGate.fields.approvalReason.id}
                aria-label={promotionGate.fields.approvalReason.ariaLabel}
                placeholder={promotionGate.fields.approvalReason.placeholder}
                value={promotionGate.form.approvalReason}
                onChange={(e) => promotionGate.updateField(promotionGate.fields.approvalReason.field, e.target.value)}
                aria-describedby={promotionGate.fields.approvalReason.describedBy ?? undefined}
                disabled={promotionGate.busy}
                className="w-full text-sm"
                required={promotionGate.fields.approvalReason.required}
              />
            </label>
            <label htmlFor={promotionGate.fields.rejectionReason.id} className="grid gap-1 text-sm">
              <span className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(promotionGate.fields.rejectionReason.label) && "type-label--caps")}>{promotionGate.fields.rejectionReason.label}</span>
              <Input
                id={promotionGate.fields.rejectionReason.id}
                aria-label={promotionGate.fields.rejectionReason.ariaLabel}
                placeholder={promotionGate.fields.rejectionReason.placeholder}
                value={promotionGate.form.rejectionReason}
                onChange={(e) => promotionGate.updateField(promotionGate.fields.rejectionReason.field, e.target.value)}
                aria-describedby={promotionGate.fields.rejectionReason.describedBy ?? undefined}
                disabled={promotionGate.busy}
                className="w-full text-sm"
              />
            </label>
            <div className="grid gap-3 sm:grid-cols-2">
              <label htmlFor={promotionGate.fields.reviewNotes.id} className="grid gap-1 text-sm">
                <span className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(promotionGate.fields.reviewNotes.label) && "type-label--caps")}>{promotionGate.fields.reviewNotes.label}</span>
                <Input
                  id={promotionGate.fields.reviewNotes.id}
                  aria-label={promotionGate.fields.reviewNotes.ariaLabel}
                  placeholder={promotionGate.fields.reviewNotes.placeholder}
                  value={promotionGate.form.reviewNotes}
                  onChange={(e) => promotionGate.updateField(promotionGate.fields.reviewNotes.field, e.target.value)}
                  aria-describedby={promotionGate.fields.reviewNotes.describedBy ?? undefined}
                  disabled={promotionGate.busy}
                  className="w-full text-sm"
                />
              </label>
              <label htmlFor={promotionGate.fields.manualOverrideId.id} className="grid gap-1 text-sm">
                <span className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(promotionGate.fields.manualOverrideId.label) && "type-label--caps")}>{promotionGate.fields.manualOverrideId.label}</span>
                <Input
                  id={promotionGate.fields.manualOverrideId.id}
                  aria-label={promotionGate.fields.manualOverrideId.ariaLabel}
                  placeholder={promotionGate.fields.manualOverrideId.placeholder}
                  value={promotionGate.form.manualOverrideId}
                  onChange={(e) => promotionGate.updateField(promotionGate.fields.manualOverrideId.field, e.target.value)}
                  aria-describedby={promotionGate.fields.manualOverrideId.describedBy ?? undefined}
                  disabled={promotionGate.busy}
                  className="w-full font-mono text-sm"
                />
              </label>
            </div>
            <label htmlFor={promotionGate.fields.evidenceReferences.id} className="grid gap-1 text-sm">
              <span className={cn("text-xs font-medium text-muted-foreground", usesTrackedCaps(promotionGate.fields.evidenceReferences.label) && "type-label--caps")}>{promotionGate.fields.evidenceReferences.label}</span>
              <TextArea rows={2}
                id={promotionGate.fields.evidenceReferences.id}
                aria-label={promotionGate.fields.evidenceReferences.ariaLabel}
                placeholder={promotionGate.fields.evidenceReferences.placeholder}
                value={promotionGate.form.evidenceReferences}
                onChange={(e) => promotionGate.updateField(promotionGate.fields.evidenceReferences.field, e.target.value)}
                aria-describedby={promotionGate.fields.evidenceReferences.describedBy ?? undefined}
                disabled={promotionGate.busy}
                className="min-h-24 w-full font-mono text-sm"
              />
              {promotionGate.fields.evidenceReferences.helpText ? (
                <span id={promotionGate.fields.evidenceReferences.helpId ?? undefined} className="text-xs text-muted-foreground">{promotionGate.fields.evidenceReferences.helpText}</span>
              ) : null}
            </label>
            {promotionGate.evaluation?.targetMode?.toLowerCase() === "live" && (
              <fieldset className="grid gap-3 rounded-lg border border-border/60 p-3 text-xs sm:grid-cols-3" disabled={promotionGate.busy}>
                <legend className="px-1 font-semibold">Live authorization</legend>
                <p className="break-all text-muted-foreground sm:col-span-3">
                  Strategy revision {promotionGate.evaluation.strategyArtifactId ?? "unavailable"}
                </p>
                <label className="grid gap-1">
                  Allowed symbols
                  <Input value={promotionGate.form.liveSymbols ?? ""} onChange={(event) => promotionGate.updateField("liveSymbols", event.target.value)} />
                </label>
                <label className="grid gap-1">
                  Max USD per order
                  <Input type="number" min="0.01" step="0.01" value={promotionGate.form.liveNotional ?? ""} onChange={(event) => promotionGate.updateField("liveNotional", event.target.value)} />
                </label>
                <label className="grid gap-1">
                  Expiry (local time)
                  <Input type="datetime-local" value={promotionGate.form.liveExpiry ?? ""} onChange={(event) => promotionGate.updateField("liveExpiry", event.target.value)} />
                </label>
              </fieldset>
            )}
            {promotionGate.evaluation?.targetMode && (
              <RunBudgetFields form={promotionGate.form} disabled={promotionGate.busy} update={promotionGate.updateField} />
            )}
            <div className="flex flex-wrap gap-2">
              <Button
                size="sm"
                variant="outline"
                onClick={() => void promotionGate.evaluateGateChecks()}
                disabled={promotionGate.evaluateCommand.disabled}
                disabledReason={promotionGate.evaluateCommand.disabledReason}
                busy={promotionGate.evaluateCommand.busy}
                busyLabel={promotionGate.evaluateCommand.busyLabel}
                aria-label={promotionGate.evaluateCommand.ariaLabel}
              >
                {promotionGate.evaluateCommand.label}
              </Button>
              <Button
                size="sm"
                onClick={() => void promotionGate.promoteToPaper()}
                disabled={promotionGate.promoteCommand.disabled}
                disabledReason={promotionGate.promoteCommand.disabledReason}
                busy={promotionGate.promoteCommand.busy}
                busyLabel={promotionGate.promoteCommand.busyLabel}
                aria-label={promotionGate.promoteCommand.ariaLabel}
              >
                {promotionGate.promoteCommand.label}
              </Button>
              <Button
                size="sm"
                variant="destructive"
                onClick={() => void promotionGate.rejectPromotion()}
                disabled={promotionGate.rejectCommand.disabled}
                disabledReason={promotionGate.rejectCommand.disabledReason}
                busy={promotionGate.rejectCommand.busy}
                busyLabel={promotionGate.rejectCommand.busyLabel}
                aria-label={promotionGate.rejectCommand.ariaLabel}
              >
                {promotionGate.rejectCommand.label}
              </Button>
            </div>
            {promotionGate.evaluationPanel && (
              <div className="space-y-3">
                <div
                  role={promotionGate.evaluationPanel.role}
                  aria-live={promotionGate.evaluationPanel.ariaLive}
                  aria-label={promotionGate.evaluationPanel.ariaLabel}
                  className={cn(
                    "rounded-lg border p-3 text-xs",
                    promotionEvaluationPanelTone[promotionGate.evaluationPanel.tone]
                  )}
                >
                  <p className="font-semibold">{promotionGate.evaluationPanel.title}</p>
                  <p className="mt-1">
                    <span className={promotionEvaluationTextTone[promotionGate.evaluationPanel.eligibleTone]}>
                      {promotionGate.evaluationPanel.eligibleLabel}
                    </span>
                  </p>
                  <dl className="mt-2 grid gap-2 sm:grid-cols-3">
                    {promotionGate.evaluationPanel.metrics.map((metric) => (
                      <div key={metric.id}>
                        <dt className={cn("text-xs opacity-75", usesTrackedCaps(metric.label) && "uppercase tracking-[0.08em]")}>{metric.label}</dt>
                        <dd className="font-mono text-xs">{metric.value}</dd>
                      </div>
                    ))}
                  </dl>
                  {promotionGate.evaluationPanel.reason && (
                    <p className="mt-2 text-muted-foreground">{promotionGate.evaluationPanel.reason}</p>
                  )}
                  {promotionGate.evaluationPanel.warnings.map((warning) => (
                    <p key={warning.id} className="mt-1 text-warning">{warning.text}</p>
                  ))}
                  {promotionGate.evaluationPanel.blockingReasons.length > 0 && (
                    <div className="mt-2 rounded border border-danger/30 bg-danger/10 p-2">
                      <p className="font-semibold text-danger">Blocking reasons:</p>
                      <ul aria-label={promotionGate.evaluationPanel.blockingListLabel ?? undefined} className="mt-1 list-disc space-y-1 pl-4 text-danger">
                        {promotionGate.evaluationPanel.blockingReasons.map((reason) => (
                          <li key={reason.id}>{reason.text}</li>
                        ))}
                      </ul>
                    </div>
                  )}
                </div>
                <PromotionDisclosureList
                  disclosures={promotionGate.evaluation?.disclosures ?? []}
                  acknowledged={promotionGate.form.acknowledgedDisclosures ?? []}
                  onAcknowledge={promotionGate.acknowledgeDisclosure}
                  disabledReason={promotionGate.busy ? "Wait for the running promotion command." : null}
                />
                <WalkForwardEvidencePanel
                  evaluation={promotionGate.evaluation}
                  reevaluate={promotionGate.evaluateGateChecks}
                  disabled={promotionGate.busy}
                />
                <div className="rounded-lg border border-border/60 p-3 text-xs">
                  <p className="font-semibold">Approval checklist</p>
                  <ul className="mt-2 space-y-2">
                    {promotionGate.approvalChecklist.map((item) => (
                      <li key={item.id} className="flex items-start gap-2" aria-label={item.ariaLabel}>
                        <span className={cn(
                          "mt-0.5 inline-block h-2 w-2 rounded-full shrink-0",
                          promotionChecklistDotTone[item.status]
                        )} />
                        <div>
                          <p className="font-medium">{item.label}</p>
                          {item.description && <p className="text-muted-foreground">{item.description}</p>}
                        </div>
                      </li>
                    ))}
                  </ul>
                </div>
              </div>
            )}
            {promotionGate.evaluation?.found && promotionGate.evaluation.runId ? (
              <DeploymentDraftCitationPanel key={promotionGate.evaluation.runId} runId={promotionGate.evaluation.runId}
                evidenceReferences={promotionGate.form.evidenceReferences} disabled={promotionGate.busy}
                onEvidenceReferencesChange={(next) => promotionGate.updateField("evidenceReferences", next)} />
            ) : null}
            <PromotionReadinessPanel form={promotionGate.form} evaluation={promotionGate.evaluation} disabled={promotionGate.busy} resetToken={promotionGate.outcome ?? promotionGate.evaluation} />
            {promotionGate.outcome && (
              <p role="status" className={cn("text-xs", promotionOutcomeTone[promotionGate.outcome.level])}>
                {promotionGate.outcome.message}
              </p>
            )}
            {promotionGate.errorText && <p role="alert" className="text-xs text-danger">{promotionGate.errorText}</p>}
            <div className="rounded-lg border border-border/60 p-3">
              <p className="mb-2 text-xs font-semibold uppercase tracking-[0.14em] text-muted-foreground">Audit trail</p>
              <ul className="space-y-1 text-xs">
                {promotionGate.historyRows.length === 0 && (
                  <li className="text-muted-foreground">{promotionGate.historyEmptyText}</li>
                )}
                {promotionGate.historyRows.map((record) => (
                  <li key={record.id} className="font-mono" aria-label={record.ariaLabel}>
                    {record.label}
                    {record.canRevoke && (
                      <LiveAuthorizationRevokeForm
                        authorizationId={record.id}
                        disabled={promotionGate.busy}
                        revoke={promotionGate.revokeLiveAuthorization}
                      />
                    )}
                  </li>
                ))}
              </ul>
            </div>
            </>}
          </SheetBody>
        </SheetContent>
      </Sheet>

      {!showOverview && !compact ? <TechnicalDetails label="Trading data confidence">{tradingConfidence}</TechnicalDetails> : null}
      <ConfirmActionDialog vm={confirmVm} />
      <SessionCloseConfirmationDialog
        sessionId={sessionCloseTarget}
        acknowledged={sessionCloseAcknowledged}
        busy={sessionCloseBusy}
        onAcknowledgedChange={setSessionCloseAcknowledged}
        onCancel={cancelSessionCloseConfirmation}
        onConfirm={confirmSessionClose}
      />
    </div>
  );
}

function buildCockpitAcceptance({
  operatorReadiness,
  sessions,
  selectedSessionDetail,
  sessionReplayVerification,
  executionAudit,
  executionControls,
  promotionEval,
  promotionHistory,
  promotionApprovedBy,
  promotionApprovalReason
}: {
  operatorReadiness: TradingOperatorReadiness | null;
  sessions: PaperSessionSummary[];
  selectedSessionDetail: PaperSessionDetail | null;
  sessionReplayVerification: PaperSessionReplayVerification | null;
  executionAudit: ExecutionAuditEntry[];
  executionControls: ExecutionControlSnapshot | null;
  promotionEval: PromotionEvaluationResult | null;
  promotionHistory: PromotionRecord[];
  promotionApprovedBy: string;
  promotionApprovalReason: string;
}): CockpitAcceptanceItem[] {
  if (operatorReadiness?.acceptanceGates?.length) {
    return operatorReadiness.acceptanceGates.map(mapAcceptanceGate);
  }

  const readinessSession = operatorReadiness?.activeSession ?? null;
  const sessionCount = Math.max(sessions.length, operatorReadiness?.sessions.length ?? 0);
  const readinessReplay = operatorReadiness?.replay ?? null;
  const replayEvidence = sessionReplayVerification
    ? {
        isConsistent: sessionReplayVerification.isConsistent,
        comparedFillCount: sessionReplayVerification.comparedFillCount,
        comparedOrderCount: sessionReplayVerification.comparedOrderCount,
        comparedLedgerEntryCount: sessionReplayVerification.comparedLedgerEntryCount,
        mismatchReasons: sessionReplayVerification.mismatchReasons
      }
    : readinessReplay;
  const readinessControls = operatorReadiness?.controls ?? null;
  const circuitBreakerOpen = readinessControls?.circuitBreakerOpen ?? executionControls?.circuitBreaker.isOpen ?? false;
  const circuitBreakerReason = readinessControls?.circuitBreakerReason ?? executionControls?.circuitBreaker.reason ?? null;
  const manualOverrideCount = readinessControls?.manualOverrideCount ?? executionControls?.manualOverrides.length ?? 0;
  const serverAuditEvidenceCount = (readinessReplay?.verificationAuditId ? 1 : 0) + (operatorReadiness?.promotion?.auditReference ? 1 : 0);
  const latestPromotion = promotionHistory[0];
  const latestPromotionHasRationale = Boolean(
    latestPromotion?.approvalReason || latestPromotion?.reviewNotes
  );
  const latestPromotionHasLineage = Boolean(
    latestPromotion?.sourceRunId || latestPromotion?.runId
  );
  const latestPromotionTraceComplete = Boolean(
    latestPromotion?.decision &&
    latestPromotion?.approvedBy &&
    latestPromotionHasRationale &&
    latestPromotionHasLineage &&
    latestPromotion?.auditReference
  );
  const promotionReviewPrepared = Boolean(
    promotionEval?.isEligible &&
    promotionApprovedBy.trim() &&
    promotionApprovalReason.trim()
  );
  const readinessPromotion = operatorReadiness?.promotion ?? null;
  const readinessPromotionTraceComplete = Boolean(
    readinessPromotion?.approvalStatus &&
    readinessPromotion?.approvedBy &&
    readinessPromotion?.reason &&
    readinessPromotion?.sourceRunId &&
    readinessPromotion?.auditReference &&
    !readinessPromotion?.requiresReview
  );

  return [
    selectedSessionDetail
      ? {
          label: "Session persistence",
          value: "Ready",
          detail: `Restored ${selectedSessionDetail.summary.sessionId} with ${selectedSessionDetail.orderHistory?.length ?? 0} retained orders.`,
          level: "ready"
        }
      : readinessSession
        ? {
            label: "Session persistence",
            value: readinessSession.isActive ? "Active" : "Restored",
            detail: `${readinessSession.sessionId} tracks ${readinessSession.orderCount} retained orders and ${readinessSession.positionCount} positions.`,
            level: readinessSession.isActive ? "ready" : "review"
          }
      : sessionCount > 0
        ? {
            label: "Session persistence",
            value: "Restore required",
            detail: "Restore a paper session before treating the cockpit as operator-ready.",
            level: "review"
          }
        : {
            label: "Session persistence",
            value: "No session",
            detail: "Create a paper session so orders, fills, and portfolio state can be retained.",
            level: "atRisk"
          },
    replayEvidence
      ? {
          label: "Replay confidence",
          value: replayEvidence.isConsistent ? "Ready" : "Mismatch detected",
          detail: replayEvidence.isConsistent
            ? `Compared ${replayEvidence.comparedFillCount} fills, ${replayEvidence.comparedOrderCount} orders, and ${replayEvidence.comparedLedgerEntryCount} ledger entries.`
            : replayEvidence.mismatchReasons[0] ?? "Replay output differs from current session state.",
          level: replayEvidence.isConsistent ? "ready" : "atRisk"
        }
      : {
          label: "Replay confidence",
          value: "Verify required",
          detail: "Run replay verification for the selected paper session before accepting cockpit readiness.",
          level: "review"
        },
    circuitBreakerOpen
      ? {
          label: "Audit + controls",
          value: "Circuit open",
          detail: circuitBreakerReason ?? "The execution circuit breaker must be resolved before acceptance.",
          level: "atRisk"
        }
      : executionAudit.length > 0 || serverAuditEvidenceCount > 0
        ? {
            label: "Audit + controls",
            value: "Ready",
            detail: `${executionAudit.length || serverAuditEvidenceCount} recent execution audit ${executionAudit.length + serverAuditEvidenceCount === 1 ? "entry is" : "entries are"} visible; ${manualOverrideCount} manual override(s) active.`,
            level: "ready"
          }
        : {
            label: "Audit + controls",
            value: "No entries",
            detail: "Execution actions need visible audit and control evidence for daily operation.",
            level: "review"
          },
    readinessPromotionTraceComplete
      ? {
          label: "Promotion review",
          value: "Ready",
          detail: `${readinessPromotion!.approvalStatus} by ${formatTradingOperatorLabel(readinessPromotion!.approvedBy)}: ${readinessPromotion!.reason}. Audit evidence retained.`,
          level: "ready"
        }
      : readinessPromotion
        ? {
            label: "Promotion review",
            value: "Trace incomplete",
            detail: readinessPromotion.reason || "Promotion decision is missing operator, lineage, rationale, or audit linkage.",
            level: "review"
          }
      : promotionEval
          ? {
              label: "Promotion review",
              value: promotionEval.isEligible
                ? promotionReviewPrepared ? "Trace pending" : "Rationale required"
                : "Gate blocked",
              detail: promotionEval.isEligible
                ? promotionReviewPrepared
                  ? "Confirm promotion to write the durable audit-linked decision record."
                  : "Add operator and approval reason before confirming promotion."
                : promotionEval.blockingReasons?.[0] ?? promotionEval.reason,
              level: promotionEval.isEligible ? "review" : "atRisk"
            }
      : latestPromotionTraceComplete
        ? {
            label: "Promotion review",
            value: "Ready",
            detail: `${latestPromotion!.decision} by ${formatTradingOperatorLabel(latestPromotion!.approvedBy)}: ${latestPromotion!.approvalReason ?? latestPromotion!.reviewNotes}. Audit evidence retained.`,
            level: "ready"
          }
        : latestPromotion && latestPromotionHasRationale
          ? {
              label: "Promotion review",
              value: "Trace incomplete",
              detail: "Latest promotion decision has rationale but is missing operator, lineage, or audit linkage.",
              level: "review"
            }
      : {
          label: "Promotion review",
          value: "Evaluate gate",
          detail: "Evaluate a backtest run before promoting it into paper operation.",
          level: "review"
        }
  ];
}

function formatTradingOperatorLabel(value: string | null | undefined): string {
  const normalized = value?.trim() ?? "";
  if (!normalized) {
    return "Unknown operator";
  }

  if (/^fixture[-_:]/i.test(normalized)) {
    return "Paper operator";
  }

  const words = normalized.replace(/[._:-]+/g, " ").replace(/\s+/g, " ").trim();
  return words
    .split(" ")
    .map((word) => word ? `${word.charAt(0).toUpperCase()}${word.slice(1)}` : word)
    .join(" ");
}

function PaperSessionDetailPanelView({ detail }: { detail: PaperSessionDetailPanel }) {
  return (
    <div
      className="mt-4 space-y-3 rounded-lg border border-border/70 bg-background/70 p-4"
      role="region"
      aria-label={detail.ariaLabel}
    >
      <div className="flex items-start justify-between gap-3">
        <div>
          <p className="text-xs font-semibold uppercase tracking-[0.14em] text-muted-foreground">Session detail</p>
          <p className="mt-1 font-mono text-sm text-foreground">{detail.sessionId}</p>
        </div>
        <StatusBadge status={acceptanceSeverity[detail.statusTone]} dot={false} label={detail.statusLabel} />
      </div>

      <div className="grid gap-3 sm:grid-cols-2">
        {detail.infoRows.map((row) => (
          <DataRow key={row.label} label={row.label} value={row.value} />
        ))}
      </div>

      {detail.metricRows.length > 0 && (
        <div className="grid gap-3 sm:grid-cols-3">
          {detail.metricRows.map((row) => (
            <DataRow key={row.label} label={row.label} value={row.value} />
          ))}
        </div>
      )}

      {detail.replay && <PaperSessionReplayPanelView panel={detail.replay} />}
      <PaperSessionTcaPanel key={`tca-${detail.sessionId}`} sessionId={detail.sessionId} />
      <PaperReconciliationPanel key={detail.sessionId} sessionId={detail.sessionId} />
    </div>
  );
}

function PaperSessionReplayPanelView({ panel }: { panel: PaperSessionReplayPanel }) {
  return (
    <div
      role="status"
      aria-label={panel.ariaLabel}
      className={cn(
        "rounded-lg border px-3 py-3 text-sm",
        panel.tone === "success"
          ? "border-success/30 bg-success/10"
          : "border-warning/30 bg-warning/10"
      )}
    >
      <div className="flex items-center justify-between gap-3">
        <span className="font-semibold text-foreground">Replay verification</span>
        <span className={panel.tone === "success" ? "text-success" : "text-warning"}>
          {panel.statusLabel}
        </span>
      </div>
      <p className="mt-1 text-xs text-muted-foreground">{panel.metadataText}</p>
      <div className="mt-2 grid gap-1 text-xs text-foreground sm:grid-cols-2">
        {panel.rows.map((row) => (
          <span key={row.label}>{row.label}: {row.value}</span>
        ))}
      </div>
      {panel.mismatchReasons.length > 0 && (
        <ul className="mt-2 space-y-1 text-xs text-foreground">
          {panel.mismatchReasons.map((reason) => (
            <li key={reason}>• {reason}</li>
          ))}
        </ul>
      )}
    </div>
  );
}

/** Shared label+value tile used in session info and session metric contexts. */
function DataRow({ label, value }: { label: string; value: string | null }) {
  return (
    <div className="data-grid-surface px-3 py-2">
      <div className={cn("text-xs font-semibold text-muted-foreground", usesTrackedCaps(label) && "type-label--caps")}>{label}</div>
      <div className="mt-1 font-mono text-sm text-foreground">{value ?? VALUE_STATE_LABELS.unavailable}</div>
    </div>
  );
}

function SessionCloseConfirmationDialog({
  sessionId,
  acknowledged,
  busy,
  onAcknowledgedChange,
  onCancel,
  onConfirm
}: {
  sessionId: string | null;
  acknowledged: boolean;
  busy: boolean;
  onAcknowledgedChange: (acknowledged: boolean) => void;
  onCancel: () => void;
  onConfirm: () => Promise<void>;
}) {
  const titleId = "paper-session-close-title";
  const descriptionId = "paper-session-close-description";
  const acknowledgementId = "paper-session-close-acknowledgement";

  return (
    <Dialog open={sessionId !== null} onOpenChange={(open) => { if (!open) onCancel(); }}>
      <DialogContent
        className="sm:max-w-md"
        aria-labelledby={titleId}
        aria-describedby={descriptionId}
      >
        <DialogHeader>
          <DialogTitle id={titleId}>Close paper session {sessionId}</DialogTitle>
          <DialogDescription id={descriptionId}>
            Closing stops further execution for this paper session. It does not cancel working orders or flatten open positions.
          </DialogDescription>
        </DialogHeader>
        <label
          htmlFor={acknowledgementId}
          className="flex items-start gap-3 rounded-md border border-danger/30 bg-danger/10 px-3 py-3 text-sm"
        >
          <input
            id={acknowledgementId}
            type="checkbox"
            checked={acknowledged}
            disabled={busy}
            onChange={(event) => onAcknowledgedChange(event.target.checked)}
            className="mt-1 h-4 w-4 accent-danger"
          />
          <span>
            <span className="block font-medium text-foreground">I reviewed open orders and positions</span>
            <span className="mt-1 block text-xs leading-5 text-muted-foreground">
              Confirm any remaining exposure is intentional before closing the session.
            </span>
          </span>
        </label>
        <div className="panel-action-zone pt-2">
          <Button variant="outline" onClick={onCancel} disabled={busy}>Keep session open</Button>
          <Button
            variant="destructive"
            onClick={() => { void onConfirm(); }}
            disabled={!acknowledged || busy}
            disabledReason={!acknowledged ? "Review open orders and positions before closing this session." : undefined}
            busy={busy}
            busyLabel="Closing paper session"
            aria-label={sessionId ? `Confirm close paper session ${sessionId}` : "Confirm close paper session"}
          >
            Close session
          </Button>
        </div>
      </DialogContent>
    </Dialog>
  );
}

function TradingBlotterDetailPanel({
  id,
  objectType,
  detail,
  emptyText,
  action,
  identity
}: {
  id: string;
  objectType: string;
  detail: TradingBlotterDetail | null;
  emptyText: string;
  /** The next action for the selected row, e.g. cancel the order. */
  action?: ReactNode;
  identity?: ReactNode;
}) {
  return (
    <DetailPane
      id={id}
      ariaLabel={detail?.ariaLabel ?? "Trading blotter detail"}
      objectType={detail?.objectType ?? objectType}
      title={detail?.title}
      status={detail ? { label: detail.statusLabel, tone: detail.statusTone } : null}
      subtitle={detail?.subtitle}
      summary={detail?.detail}
      actions={detail ? action : null}
      identity={identity}
      fields={detail?.fields}
      shownInRow={detail?.shownInRow}
      empty={{ text: emptyText }}
    />
  );
}

function Stat({ label, value, tone }: { label: string; value: string; tone?: string }) {
  return (
    <div className="workspace-header-card p-4">
      {/* KPI labels are the one place the tracked-caps eyebrow is used, and every tile in a row
          uses it: per-label casing left "Buying Power Used" beside "MAX DRAWDOWN". */}
      <div className="text-xs font-medium uppercase tracking-[0.12em] text-muted-foreground">{label}</div>
      <div className={cn("mt-2 font-mono text-sm font-semibold text-foreground", tone)}>{value}</div>
    </div>
  );
}

/** Shared key-value row used in brokerage wiring and route context panels. */
function KeyValueRow({ label, value, tone }: { label: string; value: string; tone?: string }) {
  return (
    <div className="data-grid-surface flex items-center justify-between gap-4 px-3 py-2">
      <span className="text-muted-foreground">{label}</span>
      <span className={cn("font-mono text-foreground", tone)}>{value}</span>
    </div>
  );
}

function CockpitChip({ label, value }: { label: string; value: string }) {
  return (
    <span className="toolbar-chip" aria-label={`${label}: ${value}`}>
      <span className="text-muted-foreground">{label}</span>
      <span className="font-mono text-foreground">{value}</span>
    </span>
  );
}

function WorkflowPanelButton({
  command,
  onOpen
}: {
  command: TradingWorkflowCommandState;
  onOpen: () => void;
}) {
  const Icon = command.icon === "strategy" ? PlayCircle : command.icon === "replay" ? RotateCcw : FlaskConical;

  return (
    <Button
      size="sm"
      variant={command.active ? "secondary" : "outline"}
      aria-label={command.ariaLabel}
      aria-expanded={command.expanded}
      aria-controls={command.controlsId}
      onClick={onOpen}
    >
      <Icon className="mr-2 h-4 w-4" aria-hidden="true" />
      {command.label}
    </Button>
  );
}

const orderPreviewWarningTone: Record<OrderPreviewLevel, string> = {
  info: "border-border/70 bg-secondary/30 text-muted-foreground",
  warning: "border-warning/30 bg-warning/10 text-foreground",
  danger: "border-danger/30 bg-danger/10 text-foreground"
};

const orderPreviewEffectTone: Record<OrderPreviewEffect, string> = {
  "open-long": "text-success",
  "open-short": "text-warning",
  "add-long": "text-success",
  "add-short": "text-warning",
  "reduce-long": "text-muted-foreground",
  "reduce-short": "text-muted-foreground",
  "close-long": "text-foreground",
  "close-short": "text-foreground",
  "flip-to-short": "text-danger",
  "flip-to-long": "text-danger"
};

function OrderPreviewPanel({ preview }: { preview: OrderPreview }) {
  const effectTone = preview.effect ? orderPreviewEffectTone[preview.effect] : "text-muted-foreground";
  return (
    <section
      role="region"
      aria-label="Order impact preview"
      aria-live="polite"
      className="rounded-lg border border-border/60 bg-secondary/15 p-3 text-xs"
      data-testid="order-preview"
    >
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <div className="text-xs font-medium text-muted-foreground">
          Order impact preview
        </div>
        <div className={cn("font-semibold", effectTone)} data-testid="order-preview-effect">
          {preview.effectLabel}
        </div>
      </div>

      <p className="sr-only">{preview.ariaSummary}</p>

      <dl className="mt-2 grid gap-2 sm:grid-cols-[repeat(auto-fit,minmax(min(100%,14rem),1fr))]">
        <PreviewStat label="Estimated notional" value={preview.notionalLabel} mono />
        <PreviewStat
          label={preview.priceSourceLabel}
          value={preview.referencePriceLabel}
          mono
        />
        <PreviewStat label="Resulting position" value={preview.resultingPositionLabel} />
      </dl>

      <p className="mt-2 text-muted-foreground" data-testid="order-preview-detail">
        {preview.effectDetail}
      </p>

      {preview.riskNote && (
        <p className="mt-1 text-muted-foreground">{preview.riskNote}</p>
      )}

      {preview.warnings.length > 0 && (
        <ul className="mt-2 space-y-1" data-testid="order-preview-warnings">
          {preview.warnings.map((warning) => (
            <OrderPreviewWarningRow key={warning.id} warning={warning} />
          ))}
        </ul>
      )}
    </section>
  );
}

function PreviewStat({ label, value, mono }: { label: string; value: string; mono?: boolean }) {
  return (
    <div>
      <dt className={cn("text-xs text-muted-foreground", usesTrackedCaps(label) && "type-label--caps")}>{label}</dt>
      <dd className={cn("text-foreground [overflow-wrap:anywhere]", mono && "font-mono")}>{value}</dd>
    </div>
  );
}

function OrderPreviewWarningRow({ warning }: { warning: OrderPreviewWarning }) {
  return (
    <li
      className={cn("rounded-md border px-2 py-1.5 text-xs", orderPreviewWarningTone[warning.level])}
    >
      <span role={warning.level === "danger" ? "alert" : undefined}>{warning.message}</span>
    </li>
  );
}
