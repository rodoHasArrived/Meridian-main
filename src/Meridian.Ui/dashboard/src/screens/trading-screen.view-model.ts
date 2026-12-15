import { presentMarkFreshness, type MarkFreshnessPresentation } from "@/lib/mark-freshness";
import { formatAuthorityRefusal, manualOrderEntryDisabledReason, orderOriginLabel } from "@/screens/trading-screen.order-authority";
import { buildFillDetail, buildOrderDetail, buildPositionDetail } from "@/screens/trading-screen.blotter-details";
import {
  buildOrderSubmitRequest,
  buildOrderTicketState,
  emptyOrderTicketForm,
  normalizeOrderSymbol,
  updateOrderTicketForm,
  validateOrderTicketForm,
  type OrderTicketField,
  type OrderTicketPhase
} from "./trading-screen.order-ticket-state";
export {
  buildOrderSubmitRequest,
  buildOrderTicketState,
  emptyOrderTicketForm,
  updateOrderTicketForm,
  validateOrderTicketForm
} from "./trading-screen.order-ticket-state";
export type {
  OrderTicketField,
  OrderTicketPhase,
  OrderTicketFieldControl,
  OrderTicketSelectControl,
  OrderTicketControls,
  OrderTicketAcknowledgementState,
  OrderTicketState,
  BuildOrderTicketStateOptions
} from "./trading-screen.order-ticket-state";
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type SetStateAction } from "react";
import { getJournalOrder, previewExecutionOrder, type ServerOrderPreview, type SessionIntent } from "@/lib/api/execution-workflows.api";
import { useRequestLifecycle, type RequestLifecycleStatus } from "@/hooks/use-request-lifecycle";
import { hasTradingOrders, matchesReadinessScope, readTradingPositions, type TradingPositionSource } from "@/lib/trading-book-availability";
import { findUniqueRecord, positionRecordIdentity, positionReference, type RecordIdentity } from "@/lib/record-workspace-context";
import * as workstationApi from "@/lib/api";
import {
  clearPendingPaperIntent,
  readPendingPaperIntent,
  unresolvedPaperIntentMessage
} from "./trading-screen.pending-paper-intent";
import { formatCurrency, formatDecimal, formatMoney as formatMoneyValue, formatPercent, formatQuantity as formatQuantityValue, pluralizeCount, VALUE_STATE_LABELS, isUnavailableLabel } from "@/lib/format";
import { buildExecutionAuditRow, type ExecutionAuditRow, type ExecutionEvidenceTone } from "./trading-screen.execution-audit-rows";
import { normalizeFundAccountGuid, FundAccountScopeError } from "@/lib/fund-account-scope";
import { isApiError } from "@/lib/api-errors";
import { readCancelAllPreview, type CancelAllPreview } from "./trading-screen.cancel-preview";
import { interventionConfirmBlock, loadInterventionPreview, readStrategyInterventionPreview, type InterventionPreviewLoad } from "./trading-screen.intervention-preview";
import { strategyLifecycleActionResult } from "./trading-screen.lifecycle-receipt";
import { useBrokerageRecoveryObservation } from "./trading-screen.brokerage-recovery-state";
import type { ApiRequestOptions, ApprovePromotionRequest, RejectPromotionRequest } from "@/lib/api";
import { evidenceWorkbenchPath, normalizeLocalWorkstationRoute, WORKSTATION_ROUTE_CATALOG, workflowTargetPath } from "@/lib/workspace";
import {
  buildCircuitBreakerActionResult,
  buildExecutionControlsPanel
} from "@/screens/trading-screen.execution-controls";
import {
  buildTradingReadinessSummaryRows,
  formatReadinessStatusValue,
  formatTradingDateTime,
  type AcceptanceLevel,
  type TradingReadinessSummaryRow
} from "@/screens/trading-screen.readiness-summary";
import type {
  ExecutionAuditEntry,
  ExecutionCircuitBreakerActivationResponse,
  ExecutionControlSnapshot,
  OperatorWorkItem,
  OrderResult,
  OrderSubmitRequest,
  PaperSessionDetail,
  PaperSessionReplayVerification,
  PaperSessionSummary,
  PromotionDecisionResult,
  PromotionEvaluationResult,
  PromotionRecord,
  ReplayFileRecord,
  ReplayStatus,
  StrategyInterventionPreview,
  TradingActionResult,
  UpdateExecutionCircuitBreakerRequest,
  VerifiedOperationOutcome,
  TradingFill,
  TradingOperatorReadiness,
  TradingOrder,
  TradingPosition,
  TradingManualOrderEntry,
  TradingRiskState,
  TradingWorkspaceResponse
} from "@/types";

import {
  buildPromotionApprovalChecklist,
  buildPromotionApprovalRequest,
  buildPromotionRejectionRequest,
  emptyPromotionGateForm,
  isPromotionEvaluationForRun,
  selectPromotionEvaluationForRun,
  trimPromotionGateForm,
  validatePromotionApproval,
  validatePromotionRejection,
  type PromotionApprovalChecklistItem,
  type PromotionGateField,
  type PromotionGateForm
} from "./trading-screen.promotion-evidence";

export {
  buildPromotionApprovalChecklist,
  buildPromotionApprovalRequest,
  buildPromotionRejectionRequest,
  emptyPromotionGateForm,
  livePromotionApprovalChecklist,
  paperPromotionApprovalChecklist,
  validatePromotionApproval,
  validatePromotionRejection
} from "./trading-screen.promotion-evidence";
export type { PromotionApprovalChecklistItem, PromotionGateField, PromotionGateForm } from "./trading-screen.promotion-evidence";

export {
  formatReadinessStatusValue,
  mapBrokerageSyncLevel,
  mapReadinessStatusLevel
} from "@/screens/trading-screen.readiness-summary";
export type {
  AcceptanceLevel,
  TradingReadinessSummaryRow
} from "@/screens/trading-screen.readiness-summary";
export type { ExecutionAuditRow, ExecutionEvidenceTone } from "./trading-screen.execution-audit-rows";

export type TradingDataTone = "default" | "success" | "warning" | "danger" | "muted";
export type TradingRouteWorkstream = "orders" | "positions" | "risk";
export type TradingWorkflowPanelId = "strategy" | "replay" | "promotion";

export interface TradingScreenRouteState {
  pathname: string;
  workstream: TradingRouteWorkstream;
  title: string;
  description: string;
}

export interface TradingWorkflowCommandState {
  id: TradingWorkflowPanelId;
  label: string;
  ariaLabel: string;
  controlsId: string;
  icon: "strategy" | "replay" | "promotion";
  expanded: boolean;
  active: boolean;
}

export interface TradingScreenChipState {
  label: string;
  value: string;
}

export interface TradingWorkflowStripState {
  ariaLabel: string;
  eyebrow: string;
  statusId: string;
  statusText: string;
  chips: TradingScreenChipState[];
  commands: TradingWorkflowCommandState[];
}

export interface TradingLoadingChipState {
  label: string;
  value: string;
}

export interface TradingLoadingState {
  role: "status";
  ariaBusy: true;
  ariaLive: "polite";
  regionLabel: string;
  titleId: string;
  detailId: string;
  title: string;
  detail: string;
  statusLabel: string;
  routeLabel: string;
  chips: TradingLoadingChipState[];
}

export interface TradingScreenShellViewModel {
  route: TradingScreenRouteState;
  loadingState: TradingLoadingState;
  headerChips: TradingScreenChipState[];
  workflowStrip: TradingWorkflowStripState;
  strategySheetOpen: boolean;
  replaySheetOpen: boolean;
  promotionSheetOpen: boolean;
  openWorkflowPanel: (panel: TradingWorkflowPanelId) => void;
  closeWorkflowPanel: (panel: TradingWorkflowPanelId) => void;
  setWorkflowPanelOpen: (panel: TradingWorkflowPanelId, open: boolean) => void;
}

const tradingRouteCopy: Record<TradingRouteWorkstream, { title: string; description: string }> = {
  orders: {
    title: "Orders blotter",
    description: "Working and partially filled orders remain visible in real time so you can cancel, replace, or monitor fill progress without leaving the cockpit."
  },
  positions: {
    title: "Position book",
    description: "Open positions with mark prices, exposure, and unrealized P&L are refreshed from the live execution layer each time the workspace loads."
  },
  risk: {
    title: "Risk guardrails",
    description: "Paper thresholds, drawdown limits, and buying-power constraints are evaluated on every order submission and displayed here for operator review."
  }
};

export function useTradingScreenShellViewModel({
  pathname,
  data,
  hash = "",
  navigationKey = ""
}: {
  pathname: string;
  data: TradingWorkspaceResponse | null;
  hash?: string;
  navigationKey?: string;
}): TradingScreenShellViewModel {
  const [activeWorkflowPanel, setActiveWorkflowPanel] = useState<TradingWorkflowPanelId | null>(() => workflowPanelFromHash(hash));

  // A task link opens its existing sheet without remounting it or resetting drafted inputs.
  // Closing stays respected on refreshes/rerenders; following the same task link again reopens it.
  useEffect(() => {
    const panel = workflowPanelFromHash(hash);
    if (panel) setActiveWorkflowPanel(panel);
  }, [hash, navigationKey]);

  const openWorkflowPanel = useCallback((panel: TradingWorkflowPanelId) => {
    setActiveWorkflowPanel(panel);
  }, []);

  const closeWorkflowPanel = useCallback((panel: TradingWorkflowPanelId) => {
    setActiveWorkflowPanel((current) => current === panel ? null : current);
  }, []);

  const setWorkflowPanelOpen = useCallback((panel: TradingWorkflowPanelId, open: boolean) => {
    setActiveWorkflowPanel((current) => {
      if (open) {
        return panel;
      }

      return current === panel ? null : current;
    });
  }, []);

  return useMemo(
    () => buildTradingScreenShellViewModel({
      pathname,
      data,
      activeWorkflowPanel,
      openWorkflowPanel,
      closeWorkflowPanel,
      setWorkflowPanelOpen
    }),
    [activeWorkflowPanel, closeWorkflowPanel, data, openWorkflowPanel, pathname, setWorkflowPanelOpen]
  );
}

function workflowPanelFromHash(hash: string): TradingWorkflowPanelId | null {
  switch (hash) {
    case "#strategy-lifecycle-panel": return "strategy";
    case "#session-replay-panel": return "replay";
    case "#promotion-gate-panel": return "promotion";
    default: return null;
  }
}

/** The broker link in operator words; an unknown state says the status is unavailable. */
export function describeBrokerConnection(connection: TradingWorkspaceResponse["brokerage"]["connection"] | undefined): string {
  switch (connection) {
    case "Connected":
      return "Online";
    case "Degraded":
      return "Degraded";
    case "Disconnected":
      return "Offline";
    default:
      return "Status unavailable";
  }
}

export function buildTradingScreenShellViewModel({
  pathname,
  data,
  activeWorkflowPanel,
  openWorkflowPanel = () => {},
  closeWorkflowPanel = () => {},
  setWorkflowPanelOpen = () => {}
}: {
  pathname: string;
  data: TradingWorkspaceResponse | null;
  activeWorkflowPanel: TradingWorkflowPanelId | null;
  openWorkflowPanel?: (panel: TradingWorkflowPanelId) => void;
  closeWorkflowPanel?: (panel: TradingWorkflowPanelId) => void;
  setWorkflowPanelOpen?: (panel: TradingWorkflowPanelId, open: boolean) => void;
}): TradingScreenShellViewModel {
  const workstream = resolveTradingWorkstream(pathname);
  const routeCopy = tradingRouteCopy[workstream];
  const positionCount = readTradingPositions(data)?.length;
  const ordersAvailable = hasTradingOrders(data);
  const activeLabel = activeWorkflowPanel ? workflowPanelLabel(activeWorkflowPanel) : null;

  return {
    route: {
      pathname,
      workstream,
      title: routeCopy.title,
      description: routeCopy.description
    },
    loadingState: buildTradingLoadingState(pathname),
    headerChips: [
      { label: "Route", value: pathname },
      { label: "Account", value: data?.brokerage.account ?? "-" },
      { label: "Environment", value: data?.brokerage.environment.toUpperCase() ?? "-" },
      { label: "Orders", value: data && ordersAvailable ? String(data.openOrders.length) : VALUE_STATE_LABELS.unavailable },
      { label: "Fills", value: data && ordersAvailable && Array.isArray(data.fills) ? String(data.fills.length) : VALUE_STATE_LABELS.unavailable }
    ],
    workflowStrip: {
      ariaLabel: "Workflow control strip",
      eyebrow: "Workflow tools",
      statusId: "trading-workflow-panel-status",
      statusText: activeWorkflowPanel
        ? `${activeLabel} panel open. Press Escape or the close button to return to the trading cockpit.`
        : "No workflow panel open.",
      // Plain-language posture: the broker link reads as a sentence, and the open panel is only
      // named while one is open (an always-on "Panel: None" reads like debug output).
      chips: [
        { label: "Positions", value: positionCount === undefined ? VALUE_STATE_LABELS.unavailable : String(positionCount) },
        { label: "Broker", value: describeBrokerConnection(data?.brokerage.connection) },
        ...(activeLabel ? [{ label: "Open panel", value: activeLabel }] : [])
      ],
      commands: [
        buildWorkflowCommand("strategy", activeWorkflowPanel),
        buildWorkflowCommand("replay", activeWorkflowPanel),
        buildWorkflowCommand("promotion", activeWorkflowPanel)
      ]
    },
    strategySheetOpen: activeWorkflowPanel === "strategy",
    replaySheetOpen: activeWorkflowPanel === "replay",
    promotionSheetOpen: activeWorkflowPanel === "promotion",
    openWorkflowPanel,
    closeWorkflowPanel,
    setWorkflowPanelOpen
  };
}

export function buildTradingLoadingState(pathname: string): TradingLoadingState {
  const workstream = resolveTradingWorkstream(pathname);
  const routeCopy = tradingRouteCopy[workstream];

  return {
    role: "status",
    ariaBusy: true,
    ariaLive: "polite",
    regionLabel: "Trading cockpit loading state",
    titleId: "trading-loading-title",
    detailId: "trading-loading-detail",
    title: "Loading Trading",
    detail: workstream === "positions" ? "Loading positions." : "Waiting for paper-trading state, order flow, brokerage wiring, and risk guardrail snapshots.",
    statusLabel: "Loading",
    routeLabel: routeCopy.title,
    chips: [
      { label: "Route", value: pathname },
      { label: "Area", value: routeCopy.title },
      { label: "Snapshots", value: "Pending" }
    ]
  };
}

export function resolveTradingWorkstream(pathname: string): TradingRouteWorkstream {
  if (pathname.includes("/positions")) {
    return "positions";
  }

  if (pathname.includes("/risk")) {
    return "risk";
  }

  return "orders";
}

function buildWorkflowCommand(
  id: TradingWorkflowPanelId,
  activeWorkflowPanel: TradingWorkflowPanelId | null
): TradingWorkflowCommandState {
  const label = workflowPanelLabel(id);
  const expanded = activeWorkflowPanel === id;

  return {
    id,
    label,
    ariaLabel: expanded ? `${label} panel is open` : workflowPanelOpenAriaLabel(id),
    controlsId: workflowPanelControlsId(id),
    icon: id,
    expanded,
    active: expanded
  };
}

function workflowPanelLabel(panel: TradingWorkflowPanelId): string {
  if (panel === "strategy") {
    return "Strategy controls";
  }

  if (panel === "replay") {
    return "Session replay";
  }

  return "Promotion gate";
}

function workflowPanelOpenAriaLabel(panel: TradingWorkflowPanelId): string {
  if (panel === "strategy") {
    return "Open strategy controls panel";
  }

  if (panel === "replay") {
    return "Open session replay controls panel";
  }

  return "Open promotion gate panel";
}

function workflowPanelControlsId(panel: TradingWorkflowPanelId): string {
  if (panel === "strategy") {
    return "strategy-lifecycle-panel";
  }

  if (panel === "replay") {
    return "session-replay-panel";
  }

  return "promotion-gate-panel";
}

export interface TradingBlotterField {
  label: string;
  value: string;
  tone: TradingDataTone;
}

export interface TradingPositionRow {
  markFreshness: MarkFreshnessPresentation;
  id: string;
  positionKey: string;
  symbol: string;
  side: string;
  quantity: string;
  averagePrice: string;
  markPrice: string;
  dayPnl: string;
  unrealizedPnl: string;
  exposure: string;
  dayPnlTone: TradingDataTone;
  unrealizedPnlTone: TradingDataTone;
  isSelected: boolean;
  detailPanelId: string;
  ariaExpanded: boolean;
  selectAriaLabel: string;
  closeActionLabel: string;
  closeTitleLabel: string;
  closeAriaLabel: string;
  ariaLabel: string;
}

export interface TradingOrderRow {
  id: string;
  orderId: string;
  symbol: string;
  side: string;
  type: string;
  quantity: string;
  limitPrice: string;
  status: string;
  submittedAt: string;
  /** Who or what originated the order (Ticket, Position, Release, Strategy, Untyped). */
  origin: string;
  statusTone: TradingDataTone;
  isSelected: boolean;
  detailPanelId: string;
  ariaExpanded: boolean;
  selectAriaLabel: string;
  cancelActionLabel: string;
  cancelTitleLabel: string;
  cancelAriaLabel: string;
  ariaLabel: string;
}

export interface TradingFillRow {
  id: string;
  fillId: string;
  orderId: string;
  symbol: string;
  side: string;
  quantity: string;
  price: string;
  venue: string;
  timestamp: string;
  cells: string[];
  isSelected: boolean;
  detailPanelId: string;
  ariaExpanded: boolean;
  selectAriaLabel: string;
  ariaLabel: string;
}

/** Which execution table the shared order/fill detail pane is showing. */
export type TradingExecutionDetailKind = "order" | "fill";

export interface TradingBlotterDetail {
  id: string;
  /** What kind of thing is selected, shown first in the pane heading. */
  objectType: "Position" | "Order" | "Fill";
  title: string;
  subtitle: string;
  statusLabel: string;
  statusTone: TradingDataTone;
  ariaLabel: string;
  detail: string;
  fields: TradingBlotterField[];
  /** Field labels the selected table row always shows; the pane does not repeat them. */
  shownInRow: string[];
}

export interface TradingBlotterViewModel {
  positionRows: TradingPositionRow[];
  orderRows: TradingOrderRow[];
  fillRows: TradingFillRow[];
  selectedPosition: TradingBlotterDetail | null;
  selectedPositionRecord: RecordIdentity | null;
  selectedPositionReference: string | null;
  selectedOrder: TradingBlotterDetail | null;
  selectedFill: TradingBlotterDetail | null;
  /**
   * Orders and fills share one detail pane keyed to the table selected last; this is the detail
   * it shows and which table it came from.
   */
  selectedExecution: TradingBlotterDetail | null;
  selectedExecutionKind: TradingExecutionDetailKind;
  executionDetailId: string;
  executionEmptyText: string;
  selectedPositionRowId: string | null;
  selectedOrderRowId: string | null;
  selectedFillRowId: string | null;
  positionsAvailable: boolean;
  ordersAvailable: boolean;
  hasPositions: boolean;
  hasOpenOrders: boolean;
  hasFills: boolean;
  positionsTableLabel: string;
  ordersTableLabel: string;
  fillsTableLabel: string;
  positionDetailId: string;
  orderDetailId: string;
  fillDetailId: string;
  positionEmptyText: string;
  orderEmptyText: string;
  fillEmptyText: string;
  cancelAllDisabled: boolean;
  cancelAllDisabledReason: string | null;
  cancelAllAriaLabel: string;
  selectPosition: (id: string) => void;
  selectOrder: (id: string) => void;
  selectFill: (id: string) => void;
}

export interface TradingReadinessWorkItemRow {
  workItemId: string;
  kind: string;
  label: string;
  detail: string;
  tone: TradingDataTone;
  metadataText: string | null;
  action: TradingReadinessWorkItemAction | null;
  ariaLabel: string;
}

export interface TradingReadinessWorkItemAction {
  label: string;
  href: string;
  ariaLabel: string;
  detail: string;
}

export interface TradingReadinessWarningRow {
  id: string;
  text: string;
  ariaLabel: string;
}

export interface TradingReadinessEvidenceAction {
  label: string;
  href: string;
  ariaLabel: string;
}

export interface TradingReadinessState {
  readiness: TradingOperatorReadiness | null;
  refreshing: boolean;
  errorText: string | null;
  workItems: OperatorWorkItem[];
  warnings: string[];
  summaryRows: TradingReadinessSummaryRow[];
  summaryLabel: string;
  hasOperatorAttention: boolean;
  visibleWorkItems: TradingReadinessWorkItemRow[];
  hiddenWorkItemCount: number;
  workItemOverflowLabel: string | null;
  visibleWarnings: TradingReadinessWarningRow[];
  hiddenWarningCount: number;
  warningOverflowLabel: string | null;
  primaryWorkItemKind: string | null;
  workItemSummaryText: string;
  workItemListLabel: string;
  evidenceAction: TradingReadinessEvidenceAction;
  refreshButtonLabel: string;
  refreshAriaLabel: string;
  refreshBusyLabel: string | null;
  refreshDisabled: boolean;
  refreshDisabledReason: string | null;
  statusAnnouncement: string;
  requestStatus: RequestLifecycleStatus;
}

export interface TradingReadinessViewModel extends TradingReadinessState {
  refresh: () => Promise<void>;
  recoverBrokerage: () => Promise<void>;
}

export interface TradingReadinessServices {
  getTradingReadiness: (options?: ApiRequestOptions & { fundAccountId?: string }) => Promise<TradingOperatorReadiness | null>;
  synchronizeTradingBrokerage?: (fundAccountId: string, options?: ApiRequestOptions) => Promise<TradingOperatorReadiness>;
}

export interface BuildTradingReadinessStateOptions {
  readiness: TradingOperatorReadiness | null;
  refreshing: boolean;
  errorText: string | null;
  requestStatus?: RequestLifecycleStatus;
}

const defaultTradingReadinessServices: TradingReadinessServices = {
  getTradingReadiness: (options) => workstationApi.getTradingReadiness(options),
  synchronizeTradingBrokerage: (fundAccountId, options) => workstationApi.synchronizeTradingBrokerage(fundAccountId, options)
};

const idleTradingReadinessStatus: RequestLifecycleStatus = {
  operation: "trading readiness handoff refresh",
  phase: "idle",
  inFlight: false,
  version: 0,
  message: "Ready to refresh trading readiness.",
  error: null,
  startedAt: null,
  settledAt: null,
  lastSucceededAt: null,
  staleDiscardCount: 0,
  backoff: { attempt: 0, retryCount: 0, nextRetryDelayMs: null, maxRetries: 0 }
};

const idleExecutionEvidenceStatus: RequestLifecycleStatus = {
  operation: "execution evidence refresh",
  phase: "idle",
  inFlight: false,
  version: 0,
  message: "Ready to refresh execution evidence.",
  error: null,
  startedAt: null,
  settledAt: null,
  lastSucceededAt: null,
  staleDiscardCount: 0,
  backoff: { attempt: 0, retryCount: 0, nextRetryDelayMs: null, maxRetries: 0 }
};

const visibleWorkItemLimit = 4;
const visibleWarningLimit = 3;
const tradingPositionDetailId = "trading-position-detail";
// Orders and fills share one pane, so both tables control the same element.
const tradingExecutionDetailId = "trading-execution-detail";
const tradingOrderDetailId = tradingExecutionDetailId;
const tradingFillDetailId = tradingExecutionDetailId;

export function useTradingBlotterViewModel(data: TradingWorkspaceResponse | null, requestedPositionRef: string | null = null): TradingBlotterViewModel {
  const [positionSelection, setPositionSelection] = useState<{ id: string; requested: string | null } | null>(null);
  const setSelectedPositionId = useCallback((id: string) => setPositionSelection({ id, requested: requestedPositionRef }), [requestedPositionRef]);
  const selectedPositionId = positionSelection?.requested === requestedPositionRef ? positionSelection.id : null;
  if (positionSelection && !readTradingPositions(data)?.some((row, i) => positionRowId(row, i) === selectedPositionId)) {
    setPositionSelection(null);
  }
  const [selectedOrderId, setSelectedOrderId] = useState<string | null>(null);
  const [selectedFillId, setSelectedFillId] = useState<string | null>(null);
  const [lastExecutionKind, setLastExecutionKind] = useState<TradingExecutionDetailKind | null>(null);
  const ordersAvailable = hasTradingOrders(data);
  if (selectedOrderId && (!ordersAvailable || !data?.openOrders.some((row, i) => orderRowId(row, i) === selectedOrderId))) {
    setSelectedOrderId(null);
  }
  if (selectedFillId && (!ordersAvailable || !data?.fills?.some((row, i) => fillRowId(row, i) === selectedFillId))) {
    setSelectedFillId(null);
  }
  if (!ordersAvailable && lastExecutionKind) setLastExecutionKind(null);
  const selectOrder = useCallback((id: string) => {
    setSelectedOrderId(id);
    setLastExecutionKind("order");
  }, []);
  const selectFill = useCallback((id: string) => {
    setSelectedFillId(id);
    setLastExecutionKind("fill");
  }, []);

  return useMemo(
    () => buildTradingBlotterViewModel({
      data,
      selectedPositionId,
      requestedPositionRef,
      selectedOrderId,
      selectedFillId,
      lastExecutionKind,
      selectPosition: setSelectedPositionId,
      selectOrder,
      selectFill
    }),
    [data, lastExecutionKind, requestedPositionRef, selectFill, selectOrder, selectedFillId, selectedOrderId, selectedPositionId, setSelectedPositionId]
  );
}

export function buildTradingBlotterViewModel({
  data,
  selectedPositionId = null,
  requestedPositionRef = null,
  selectedOrderId = null,
  selectedFillId = null,
  lastExecutionKind = null,
  selectPosition = () => {},
  selectOrder = () => {},
  selectFill = () => {}
}: {
  data: TradingWorkspaceResponse | null;
  selectedPositionId?: string | null;
  requestedPositionRef?: string | null;
  selectedOrderId?: string | null;
  selectedFillId?: string | null;
  /** The execution table selected last; defaults to orders when there are any, else fills. */
  lastExecutionKind?: TradingExecutionDetailKind | null;
  selectPosition?: (id: string) => void;
  selectOrder?: (id: string) => void;
  selectFill?: (id: string) => void;
}): TradingBlotterViewModel {
  const positionBook = readTradingPositions(data);
  const positions = positionBook ?? [];
  const ordersAvailable = hasTradingOrders(data);
  const orders = ordersAvailable ? data!.openOrders : [];
  const fills = ordersAvailable ? data!.fills ?? [] : [];
  const positionKeys = positions.map((position, index) => ({ position, id: positionRowId(position, index), ref: positionReference(position) }));
  const selectedPositionKey = positionKeys.find((entry) => entry.id === selectedPositionId) ?? (requestedPositionRef
    ? findUniqueRecord(positionKeys, (entry) => entry.ref === requestedPositionRef)
    : positionKeys[0]);
  const effectivePositionId = selectedPositionKey?.id ?? null;
  const effectiveOrderId = resolveSelectedId(orders, selectedOrderId, orderRowId);
  const effectiveFillId = resolveSelectedId(fills, selectedFillId, fillRowId);

  // The shared pane shows the table selected last; with no selection yet it shows an open order
  // when there is one (orders are what an operator acts on), otherwise the latest fill.
  const selectedExecutionKind: TradingExecutionDetailKind =
    lastExecutionKind === "fill" && fills.length > 0
      ? "fill"
      : lastExecutionKind === "order" && orders.length > 0
        ? "order"
        : orders.length > 0 || fills.length === 0 ? "order" : "fill";

  const positionRows = positions.map((position, index) => buildPositionRow(position, index, effectivePositionId));
  const orderRows = orders.map((order, index) => buildOrderRow(order, index, effectiveOrderId, selectedExecutionKind === "order"));
  const fillRows = fills.map((fill, index) => buildFillRow(fill, index, effectiveFillId, selectedExecutionKind === "fill"));
  const selectedPositionRow = positionRows.find((row) => row.id === effectivePositionId) ?? null;
  const selectedOrderRow = orderRows.find((row) => row.id === effectiveOrderId) ?? null;
  const selectedFillRow = fillRows.find((row) => row.id === effectiveFillId) ?? null;

  const selectedOrder = selectedOrderRow ? buildOrderDetail(selectedOrderRow, data?.brokerage.provider ?? null) : null;
  const selectedFill = selectedFillRow ? buildFillDetail(selectedFillRow, data?.brokerage.provider ?? null) : null;
  const orderEmptyText = !data ? "Trading workspace data unavailable."
    : ordersAvailable ? "No open orders require operator action." : "Open orders unavailable.";
  const fillEmptyText = !data ? "Trading workspace data unavailable."
    : ordersAvailable ? "No recent fills have been reported for this session." : "Recent fills unavailable.";

  return {
    positionRows,
    orderRows,
    fillRows,
    selectedPosition: selectedPositionRow ? buildPositionDetail(selectedPositionRow, data?.risk ?? null) : null,
    selectedPositionRecord: selectedPositionRow && selectedPositionKey
      ? positionRecordIdentity(selectedPositionKey.position, selectedPositionRow.markFreshness) : null,
    selectedPositionReference: selectedPositionKey?.ref ?? null,
    selectedOrder,
    selectedFill,
    selectedExecution: selectedExecutionKind === "fill" ? selectedFill : selectedOrder,
    selectedExecutionKind,
    executionDetailId: tradingExecutionDetailId,
    executionEmptyText: !data
      ? "Trading workspace data unavailable."
      : !ordersAvailable ? "Order and fill evidence unavailable."
      : orders.length === 0 && fills.length === 0
        ? "No open orders or recent fills in this session."
        : selectedExecutionKind === "fill" ? fillEmptyText : orderEmptyText,
    selectedPositionRowId: effectivePositionId,
    selectedOrderRowId: effectiveOrderId,
    selectedFillRowId: effectiveFillId,
    positionsAvailable: positionBook !== null,
    ordersAvailable,
    hasPositions: positionRows.length > 0,
    hasOpenOrders: orderRows.length > 0,
    hasFills: fillRows.length > 0,
    positionsTableLabel: "Session positions evidence",
    ordersTableLabel: "Open orders evidence",
    fillsTableLabel: "Recent fills evidence",
    positionDetailId: tradingPositionDetailId,
    orderDetailId: tradingOrderDetailId,
    fillDetailId: tradingFillDetailId,
    positionEmptyText: !data ? "Trading workspace data unavailable."
      : !positionBook ? "Positions unavailable."
      : requestedPositionRef && !selectedPositionKey ? "The linked position is unavailable in the current trading scope."
      : "No open positions.",
    orderEmptyText,
    fillEmptyText,
    cancelAllDisabled: orderRows.length === 0,
    cancelAllDisabledReason: !ordersAvailable ? "Open orders unavailable." : orderRows.length === 0 ? "No open orders require cancellation." : null,
    cancelAllAriaLabel: !ordersAvailable ? "Open orders unavailable" : orderRows.length === 0 ? "No open orders to cancel" : `Cancel all ${pluralizeCount(orderRows.length, "open order")}`,
    selectPosition,
    selectOrder,
    selectFill
  };
}

export function useTradingReadinessViewModel({
  initialReadiness,
  fundAccountId,
  services = defaultTradingReadinessServices
}: {
  initialReadiness: TradingOperatorReadiness | null;
  fundAccountId?: string;
  services?: TradingReadinessServices;
}): TradingReadinessViewModel {
  const matches = matchesReadinessScope(initialReadiness, fundAccountId);
  const [readiness, setReadiness] = useState<TradingOperatorReadiness | null>(matches ? initialReadiness : null);
  const [refreshing, setRefreshing] = useState(false);
  const [errorText, setErrorText] = useState<string | null>(null);
  const [withheld, setWithheld] = useState(!matches);
  const readinessScopeRef = useRef(fundAccountId);
  const refreshRef = useRef<(options?: { attempt?: number }) => Promise<void>>(async () => {});
  const { invalidate, fail, finish, markStale, start, succeed, status: requestStatus } = useRequestLifecycle({
    operation: "trading readiness handoff refresh",
    runningMessage: "Refreshing trading readiness evidence.",
    successMessage: "Trading readiness refreshed.",
    failureMessage: "Trading readiness refresh failed.",
    staleMessage: "Older trading readiness response discarded.",
    maxRetries: 2,
    onRetry: ({ attempt }) => {
      void refreshRef.current({ attempt });
    }
  });

  useLayoutEffect(() => {
    invalidate();
    const scopeChanged = readinessScopeRef.current !== fundAccountId;
    const evidenceAccount = initialReadiness?.brokerageRecovery?.fundAccountId ?? initialReadiness?.brokerageSync?.fundAccountId;
    setReadiness(matches && (!scopeChanged || (fundAccountId && evidenceAccount)) ? initialReadiness : null);
    setWithheld(!matches);
    readinessScopeRef.current = fundAccountId;
    setErrorText(matches ? null : "Readiness evidence does not match the selected account.");
    setRefreshing(false);
  }, [initialReadiness, fundAccountId, matches, invalidate]);

  const refresh = useCallback(async (options: { attempt?: number; synchronize?: boolean } = {}) => {
    const token = start({ attempt: options.attempt, busyMode: "drop" });
    if (!token) return;
    token.safeSetState(setRefreshing, true);
    token.safeSetState(setErrorText, null);

    try {
      if (options.synchronize && (!fundAccountId || !services.synchronizeTradingBrokerage)) {
        throw new Error("Select a fund account before synchronizing brokerage evidence.");
      }
      const nextReadiness = options.synchronize
        ? await services.synchronizeTradingBrokerage!(fundAccountId!, { signal: token.signal })
        : await services.getTradingReadiness({ signal: token.signal, fundAccountId, allowDevelopmentFallback: false });
      if (!token.isCurrent()) {
        markStale(token.version);
        return;
      }
      if (!matchesReadinessScope(nextReadiness, fundAccountId)) {
        throw new FundAccountScopeError("Readiness evidence does not match the selected account.");
      }
      token.safeSetState(setWithheld, false);
      token.safeSetState(setReadiness, nextReadiness);
      succeed(token);
    } catch (err) {
      if (!token.isCurrent()) {
        markStale(token.version);
        return;
      }
      const denied = err instanceof FundAccountScopeError || (isApiError(err) && [400, 401, 403].includes(err.status));
      if (denied) {
        token.safeSetState(setWithheld, true);
        token.safeSetState(setReadiness, null);
      }
      token.safeSetState(setErrorText, toErrorMessage(err, "Failed to refresh trading readiness."));
      fail(token, err, { fallback: "Failed to refresh trading readiness.", retry: !denied && !options.synchronize });
    } finally {
      if (token.isCurrent()) {
        token.safeSetState(setRefreshing, false);
      }
      finish(token);
    }
  }, [fundAccountId, fail, finish, markStale, start, succeed, services]);

  useEffect(() => {
    refreshRef.current = refresh;
  }, [refresh]);

  useBrokerageRecoveryObservation({ fundAccountId: withheld ? undefined : fundAccountId, readiness, setReadiness, refreshRef });

  const state = useMemo(
    () => buildTradingReadinessState({ readiness, refreshing, errorText, requestStatus }),
    [errorText, readiness, requestStatus, refreshing]
  );

  return {
    ...state,
    refresh,
    recoverBrokerage: () => refresh({ synchronize: true })
  };
}

export function buildTradingReadinessState({
  readiness,
  refreshing,
  errorText,
  requestStatus
}: BuildTradingReadinessStateOptions): TradingReadinessState {
  const summaryRows = readiness ? buildTradingReadinessSummaryRows(readiness) : [];
  const workItems = readiness?.workItems ?? [];
  const warnings = readiness?.warnings ?? [];
  const visibleWorkItems = buildTradingReadinessWorkItemRows(workItems.slice(0, visibleWorkItemLimit));
  const visibleWarnings = buildTradingReadinessWarningRows(warnings.slice(0, visibleWarningLimit));
  const hiddenWorkItemCount = Math.max(0, workItems.length - visibleWorkItemLimit);
  const hiddenWarningCount = Math.max(0, warnings.length - visibleWarningLimit);

  return {
    readiness,
    refreshing,
    errorText,
    workItems,
    warnings,
    summaryRows,
    summaryLabel: "Trading readiness contract summary",
    hasOperatorAttention: workItems.length > 0 || warnings.length > 0,
    visibleWorkItems,
    hiddenWorkItemCount,
    workItemOverflowLabel: hiddenWorkItemCount > 0
      ? `${hiddenWorkItemCount} more readiness item${hiddenWorkItemCount === 1 ? "" : "s"} in the Operator Readiness Console.`
      : null,
    visibleWarnings,
    hiddenWarningCount,
    warningOverflowLabel: hiddenWarningCount > 0
      ? `${hiddenWarningCount} more warning${hiddenWarningCount === 1 ? "" : "s"} in the Operator Readiness Console.`
      : null,
    primaryWorkItemKind: workItems[0]?.kind ?? null,
    workItemSummaryText: `${workItems.length} readiness item${workItems.length === 1 ? "" : "s"} and ${warnings.length} warning${warnings.length === 1 ? "" : "s"}.`,
    workItemListLabel: "Trading readiness operator work items",
    evidenceAction: {
      label: "Evidence",
      href: evidenceWorkbenchPath("paper-readiness", "current"),
      ariaLabel: "Open paper cockpit readiness evidence"
    },
    refreshButtonLabel: refreshing ? "Retrying..." : "Retry",
    refreshAriaLabel: refreshing ? "Retrying trading readiness" : "Retry trading readiness",
    refreshBusyLabel: refreshing ? "Refreshing readiness..." : null,
    refreshDisabled: refreshing,
    refreshDisabledReason: refreshing ? "Trading readiness refresh is already running." : null,
    statusAnnouncement: buildTradingReadinessAnnouncement({ readiness, refreshing, errorText }),
    requestStatus: requestStatus ?? idleTradingReadinessStatus
  };
}

function buildTradingReadinessWorkItemRows(items: OperatorWorkItem[]): TradingReadinessWorkItemRow[] {
  return items.map((item) => {
    const metadataText = [
      item.workspace,
      item.targetPageTag,
      item.runId,
      item.auditReference
    ].filter(Boolean).join(" · ");

    return {
      workItemId: item.workItemId,
      kind: item.kind,
      label: item.label,
      detail: item.detail,
      tone: mapOperatorWorkItemTone(item.tone),
      metadataText: metadataText || null,
      action: buildTradingReadinessWorkItemAction(item),
      ariaLabel: [
        `${item.tone} readiness item`,
        item.label,
        item.detail,
        metadataText || null
      ].filter(Boolean).map((part) => String(part).trim().replace(/[.]+$/g, "")).join(". ")
    };
  });
}

function buildTradingReadinessWorkItemAction(item: OperatorWorkItem): TradingReadinessWorkItemAction | null {
  const sharedTargetHref = resolveTradingReadinessSharedTargetHref(item);

  switch (item.kind) {
    case "BrokerageSync":
      return {
        label: "Fix provider setup",
        href: resolveBrokerageSyncWorkItemHref(item, sharedTargetHref),
        ariaLabel: `Open provider setup for ${item.label}`,
        detail: "Review provider credentials and connection status in Settings."
      };

    case "PaperReplay":
      return {
        label: "Verify replay",
        href: `${WORKSTATION_ROUTE_CATALOG.trading}#session-replay-panel`,
        ariaLabel: `Open session replay panel for ${item.label}`,
        detail: "Verify replay consistency in the Trading cockpit."
      };

    case "ExecutionControl":
      return {
        label: "Review risk controls",
        href: sharedTargetHref ?? WORKSTATION_ROUTE_CATALOG.tradingRisk,
        ariaLabel: `Open risk controls for ${item.label}`,
        detail: "Review execution guardrails and circuit-breaker state in Trading."
      };

    case "BrokerExecutionReconciliation":
      return {
        label: "Review broker orders",
        href: sharedTargetHref ?? WORKSTATION_ROUTE_CATALOG.tradingReadiness,
        ariaLabel: `Open broker execution reconciliation for ${item.label}`,
        detail: "Review broker/OMS open-order parity before live operation."
      };

    case "PromotionReview": {
      const href = sharedTargetHref ?? `${WORKSTATION_ROUTE_CATALOG.trading}#promotion-gate-panel`;
      return {
        label: "Open promotion gate",
        href,
        ariaLabel: `Open promotion gate panel for ${item.label}`,
        detail: "Complete the promotion approval checklist in the Trading cockpit."
      };
    }

    case "SecurityMasterCoverage":
      return {
        label: "Open security master",
        href: WORKSTATION_ROUTE_CATALOG.accountingSecurityMaster,
        ariaLabel: `Open security master for ${item.label}`,
        detail: "Review missing security coverage in Accounting."
      };

    case "ProviderTrustGate":
      return {
        label: "Open provider readiness",
        href: WORKSTATION_ROUTE_CATALOG.dataProviders,
        ariaLabel: `Open provider readiness for ${item.label}`,
        detail: "Review provider trust evidence and operator sign-off in Data."
      };

    case "ReconciliationBreak":
      return {
        label: "Open reconciliation",
        href: WORKSTATION_ROUTE_CATALOG.accountingReconciliation,
        ariaLabel: `Open reconciliation break queue for ${item.label}`,
        detail: "Review open reconciliation breaks in Accounting."
      };

    default:
      return null;
  }
}

function resolveBrokerageSyncWorkItemHref(item: OperatorWorkItem, _sharedTargetHref: string | null): string {
  const text = `${item.workItemId} ${item.label} ${item.detail}`.toLowerCase();
  if (text.includes("credential") || text.includes("provider setup") || text.includes("failed")) {
    return WORKSTATION_ROUTE_CATALOG.settingsAlpacaProviderSetup;
  }

  const targetsAccount =
    item.targetPageTag === "AccountPortfolio" &&
    text.includes("incomplete") &&
    /\/api\/fund-accounts\/[^/]+\/brokerage-sync/i.test(item.targetRoute ?? "");

  return targetsAccount && item.fundAccountId
    // Brokerage sync is the account's sync page; the account is carried as the operating scope.
    ? `${WORKSTATION_ROUTE_CATALOG.portfolioBrokerageSync}?fundAccountId=${encodeURIComponent(item.fundAccountId)}`
    : WORKSTATION_ROUTE_CATALOG.settingsAlpacaProviderSetup;
}

function mapOperatorWorkItemTone(tone: OperatorWorkItem["tone"]): TradingDataTone {
  switch (tone) {
    case "Critical":
      return "danger";
    case "Warning":
      return "warning";
    case "Success":
      return "success";
    case "Info":
    default:
      return "default";
  }
}

function resolveTradingReadinessSharedTargetHref(item: OperatorWorkItem): string | null {
  if (item.kind === "PaperReplay") {
    return null;
  }

  return normalizeLocalWorkstationRoute(item.targetRoute)
    ?? (item.targetPageTag || item.workspace ? workflowTargetPath(item.targetPageTag, item.workspace) : null);
}

function buildTradingReadinessWarningRows(warnings: string[]): TradingReadinessWarningRow[] {
  return warnings.map((warning, index) => ({
    id: `warning-${index + 1}-${warning.toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/(^-|-$)/g, "") || "item"}`,
    text: warning,
    ariaLabel: `Trading readiness warning: ${warning}`
  }));
}

function buildTradingReadinessAnnouncement({
  readiness,
  refreshing,
  errorText
}: BuildTradingReadinessStateOptions): string {
  if (refreshing) {
    return "Refreshing trading readiness.";
  }

  if (errorText) {
    return `Trading readiness refresh failed: ${errorText}`;
  }

  if (readiness) {
    return `Trading readiness ${formatReadinessStatusValue(readiness.overallStatus).toLowerCase()} as of ${formatTradingDateTime(readiness.asOf)}.`;
  }

  return "";
}

function resolveSelectedId<T>(
  rows: T[],
  requestedId: string | null,
  getId: (row: T, index: number) => string
): string | null {
  if (requestedId && rows.some((row, index) => getId(row, index) === requestedId)) {
    return requestedId;
  }

  return rows.length > 0 ? getId(rows[0], 0) : null;
}

function buildPositionRow(
  position: TradingPosition,
  index: number,
  selectedId: string | null
): TradingPositionRow {
  const id = positionRowId(position, index);
  const positionKey = position.positionKey?.trim() || position.symbol;

  return {
    id,
    positionKey,
    symbol: position.symbol,
    side: position.side,
    quantity: position.quantity,
    averagePrice: position.averagePrice,
    markPrice: position.markPrice,
    markFreshness: presentMarkFreshness(position.markFreshness),
    dayPnl: position.dayPnl,
    unrealizedPnl: position.unrealizedPnl,
    exposure: position.exposure,
    dayPnlTone: pnlTextTone(position.dayPnl),
    unrealizedPnlTone: pnlTextTone(position.unrealizedPnl),
    isSelected: id === selectedId,
    detailPanelId: tradingPositionDetailId,
    ariaExpanded: id === selectedId,
    selectAriaLabel: `Inspect ${position.symbol} ${position.side.toLowerCase()} position`,
    closeActionLabel: "Close",
    closeTitleLabel: "Close position",
    closeAriaLabel: `Close ${position.symbol} position`,
    ariaLabel: `${position.symbol} ${position.side} position, ${position.quantity} quantity, ${position.exposure} exposure, ${position.unrealizedPnl} unrealized P&L`
  };
}

function buildOrderRow(
  order: TradingOrder,
  index: number,
  selectedId: string | null,
  paneShowsOrders = true
): TradingOrderRow {
  const id = orderRowId(order, index);

  return {
    id,
    orderId: order.orderId,
    symbol: order.symbol,
    side: order.side,
    type: order.type,
    quantity: order.quantity,
    limitPrice: order.limitPrice,
    status: order.status,
    submittedAt: order.submittedAt,
    origin: orderOriginLabel(order.origin),
    statusTone: orderStatusTone(order.status),
    isSelected: id === selectedId,
    detailPanelId: tradingOrderDetailId,
    // Expanded only while the shared pane is showing this table's selection.
    ariaExpanded: id === selectedId && paneShowsOrders,
    selectAriaLabel: `Inspect order ${order.orderId}`,
    cancelActionLabel: "Cancel",
    cancelTitleLabel: "Cancel order",
    cancelAriaLabel: `Cancel order ${order.orderId}`,
    ariaLabel: `${order.orderId}, ${order.side} ${order.quantity} ${order.symbol} ${order.type}, ${order.status}, submitted ${order.submittedAt}`
  };
}

function buildFillRow(
  fill: TradingFill,
  index: number,
  selectedId: string | null,
  paneShowsFills = true
): TradingFillRow {
  const id = fillRowId(fill, index);
  const isSelected = id === selectedId;

  return {
    id,
    fillId: fill.fillId,
    orderId: fill.orderId,
    symbol: fill.symbol,
    side: fill.side,
    quantity: fill.quantity,
    price: fill.price,
    venue: fill.venue,
    timestamp: fill.timestamp,
    cells: [
      fill.fillId,
      fill.orderId,
      fill.symbol,
      fill.side,
      fill.quantity,
      fill.price,
      fill.venue,
      fill.timestamp
    ],
    isSelected,
    detailPanelId: tradingFillDetailId,
    ariaExpanded: isSelected && paneShowsFills,
    selectAriaLabel: `Inspect fill ${fill.fillId}`,
    ariaLabel: `${fill.fillId}, ${fill.side} ${fill.quantity} ${fill.symbol} at ${fill.price} on ${fill.venue}, ${fill.timestamp}`
  };
}

function positionRowId(position: TradingPosition, index: number): string {
  return position.positionKey?.trim() || `${position.symbol.toLowerCase()}-${position.side.toLowerCase()}-${index}`;
}

function orderRowId(order: TradingOrder, index: number): string {
  return `${order.orderId.toLowerCase()}-${index}`;
}

function fillRowId(fill: TradingFill, index: number): string {
  return fill.fillId || `fill-${index}`;
}

function pnlTextTone(value: string): TradingDataTone {
  if (value.trim().startsWith("+")) return "success";
  if (value.trim().startsWith("-")) return "danger";
  return "default";
}

function orderStatusTone(status: TradingOrder["status"]): TradingDataTone {
  if (status === "Working") return "success";
  if (status === "Partially Filled") return "warning";
  return "muted";
}

export interface ExecutionEvidenceFieldRow {
  id: string;
  label: string;
  value: string;
}

export interface ExecutionControlsPanel {
  title: string;
  statusLabel: string;
  statusTone: ExecutionEvidenceTone;
  ariaLabel: string;
  rows: ExecutionEvidenceFieldRow[];
  breakerAction: TradingConfirmAction;
  breakerActionLabel: string;
  breakerActionDisabled: boolean;
  breakerActionDisabledReason: string | null;
  breakerActionAriaLabel: string;
}

export interface ExecutionEvidenceState {
  auditEntries: ExecutionAuditEntry[];
  controlsSnapshot: ExecutionControlSnapshot | null;
  auditRows: ExecutionAuditRow[];
  controlsPanel: ExecutionControlsPanel | null;
  loading: boolean;
  errorText: string | null;
  auditTitle: string;
  auditListLabel: string;
  auditEmptyText: string;
  auditCountLabel: string;
  controlsEmptyText: string;
  refreshButtonLabel: string;
  refreshAriaLabel: string;
  refreshBusyLabel: string | null;
  refreshDisabled: boolean;
  refreshDisabledReason: string | null;
  statusAnnouncement: string;
  requestStatus: RequestLifecycleStatus;
}

export interface ExecutionEvidenceViewModel extends ExecutionEvidenceState {
  refresh: () => Promise<void>;
}

export interface ExecutionEvidenceServices {
  getExecutionAudit: (take: number) => Promise<ExecutionAuditEntry[]>;
  getExecutionControls: () => Promise<ExecutionControlSnapshot>;
}

export interface BuildExecutionEvidenceStateOptions {
  auditEntries: ExecutionAuditEntry[];
  controlsSnapshot: ExecutionControlSnapshot | null;
  loading: boolean;
  errorText: string | null;
  requestStatus?: RequestLifecycleStatus;
}

const defaultExecutionEvidenceServices: ExecutionEvidenceServices = {
  getExecutionAudit: (take) => workstationApi.getExecutionAudit(take),
  getExecutionControls: () => workstationApi.getExecutionControls()
};

export function useExecutionEvidenceViewModel({
  services = defaultExecutionEvidenceServices,
  auditTake = 8
}: {
  services?: ExecutionEvidenceServices;
  auditTake?: number;
} = {}): ExecutionEvidenceViewModel {
  const [auditEntries, setAuditEntries] = useState<ExecutionAuditEntry[]>([]);
  const [controlsSnapshot, setControlsSnapshot] = useState<ExecutionControlSnapshot | null>(null);
  const [loading, setLoading] = useState(false);
  const [errorText, setErrorText] = useState<string | null>(null);
  const refreshRef = useRef<(options?: { attempt?: number }) => Promise<void>>(async () => {});
  const executionLifecycle = useRequestLifecycle({
    operation: "execution evidence refresh",
    runningMessage: "Refreshing execution audit and control evidence.",
    successMessage: "Execution evidence refreshed.",
    failureMessage: "Execution evidence refresh failed.",
    staleMessage: "Older execution evidence response discarded.",
    maxRetries: 2,
    onRetry: ({ attempt }) => {
      void refreshRef.current({ attempt });
    }
  });

  const refresh = useCallback(async (options: { attempt?: number } = {}) => {
    const token = executionLifecycle.start({ busyMode: "drop", attempt: options.attempt });
    if (!token) return;
    token.safeSetState(setLoading, true);
    token.safeSetState(setErrorText, null);

    const [auditResult, controlsResult] = await Promise.allSettled([
      Promise.resolve().then(() => services.getExecutionAudit(auditTake)),
      Promise.resolve().then(() => services.getExecutionControls())
    ]);

    if (!token.isCurrent()) {
      executionLifecycle.markStale(token.version);
      return;
    }

    if (auditResult.status === "fulfilled") {
      token.safeSetState(setAuditEntries, auditResult.value);
    } else {
      token.safeSetState(setAuditEntries, []);
    }

    if (controlsResult.status === "fulfilled") {
      token.safeSetState(setControlsSnapshot, controlsResult.value);
    } else {
      token.safeSetState(setControlsSnapshot, null);
    }

    const failures = [auditResult, controlsResult].filter((result) => result.status === "rejected");
    if (failures.length > 0) {
      const firstFailure = failures[0];
      const reason = firstFailure.status === "rejected" ? firstFailure.reason : null;
      token.safeSetState(setErrorText, toErrorMessage(reason, "Execution evidence refresh failed."));
      executionLifecycle.fail(token, reason, { fallback: "Execution evidence refresh failed." });
    } else {
      executionLifecycle.succeed(token);
    }

    if (token.isCurrent()) {
      token.safeSetState(setLoading, false);
    }
    executionLifecycle.finish(token);
  }, [auditTake, executionLifecycle.fail, executionLifecycle.finish, executionLifecycle.markStale, executionLifecycle.start, executionLifecycle.succeed, services]);

  useEffect(() => {
    refreshRef.current = refresh;
  }, [refresh]);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  const state = useMemo(
    () => buildExecutionEvidenceState({ auditEntries, controlsSnapshot, loading, errorText, requestStatus: executionLifecycle.status }),
    [auditEntries, controlsSnapshot, errorText, executionLifecycle.status, loading]
  );

  return {
    ...state,
    refresh
  };
}

export function buildExecutionEvidenceState({
  auditEntries,
  controlsSnapshot,
  loading,
  errorText,
  requestStatus
}: BuildExecutionEvidenceStateOptions): ExecutionEvidenceState {
  const auditRows = auditEntries.map(buildExecutionAuditRow);
  const controlsPanel = controlsSnapshot ? buildExecutionControlsPanel(controlsSnapshot) : null;

  return {
    auditEntries,
    controlsSnapshot,
    auditRows,
    controlsPanel,
    loading,
    errorText,
    auditTitle: "Recent execution audit",
    auditListLabel: "Recent execution audit entries",
    auditEmptyText: loading ? "Loading execution audit entries..." : "No execution audit entries available.",
    auditCountLabel: `${auditRows.length} audit ${auditRows.length === 1 ? "entry" : "entries"}`,
    controlsEmptyText: loading ? "Loading execution controls snapshot..." : "Snapshot unavailable.",
    refreshButtonLabel: loading ? "Retrying..." : "Retry",
    refreshAriaLabel: loading ? "Retrying execution evidence" : "Retry execution audit and controls evidence",
    refreshBusyLabel: loading ? "Refreshing evidence..." : null,
    refreshDisabled: loading,
    refreshDisabledReason: loading ? "Execution evidence refresh is already running." : null,
    statusAnnouncement: buildExecutionEvidenceAnnouncement({ auditRows, controlsPanel, loading, errorText }),
    requestStatus: requestStatus ?? idleExecutionEvidenceStatus
  };
}

function buildExecutionEvidenceAnnouncement({
  auditRows,
  controlsPanel,
  loading,
  errorText
}: {
  auditRows: ExecutionAuditRow[];
  controlsPanel: ExecutionControlsPanel | null;
  loading: boolean;
  errorText: string | null;
}): string {
  if (loading) {
    return "Refreshing execution evidence.";
  }

  if (errorText) {
    return `Execution evidence refresh failed: ${errorText}`;
  }

  if (controlsPanel) {
    return `${controlsPanel.statusLabel}. ${auditRows.length} audit ${auditRows.length === 1 ? "entry" : "entries"} loaded.`;
  }

  if (auditRows.length > 0) {
    return `${auditRows.length} execution audit ${auditRows.length === 1 ? "entry" : "entries"} loaded.`;
  }

  return "";
}

export type PaperSessionField = "strategyId" | "initialCash";
export type PaperSessionCommandKind = "loading" | "creating" | "restoring" | "verifying" | "closing";

export interface PaperSessionForm {
  strategyId: string;
  initialCash: string;
}

export interface PaperSessionBusyCommand {
  kind: PaperSessionCommandKind;
  sessionId?: string;
}

export interface PaperSessionRow {
  sessionId: string;
  strategyId: string;
  initialCashText: string;
  statusLabel: string;
  isActive: boolean;
  isSelected: boolean;
  ariaLabel: string;
  restoreButtonLabel: string;
  verifyButtonLabel: string;
  closeButtonLabel: string;
  restoreAriaLabel: string;
  verifyAriaLabel: string;
  closeAriaLabel: string;
  canRestore: boolean;
  canVerify: boolean;
  canClose: boolean;
  restoreDisabledReason: string | null;
  verifyDisabledReason: string | null;
  closeDisabledReason: string | null;
}

export interface PaperSessionFormFieldState {
  id: string;
  label: string;
  ariaLabel: string;
  field: PaperSessionField;
  value: string;
  type: "text" | "number";
  placeholder?: string;
  autoComplete: string;
  describedBy: string;
  disabled: boolean;
  disabledReason: string | null;
  invalid: boolean;
  min?: number;
  step?: number;
}

export interface PaperSessionFieldRow {
  label: string;
  value: string;
}

export interface PaperSessionMetricRow {
  label: string;
  value: string;
}

export interface PaperSessionReplayPanel {
  tone: "success" | "warning";
  statusLabel: string;
  ariaLabel: string;
  metadataText: string;
  rows: PaperSessionFieldRow[];
  mismatchReasons: string[];
}

export interface PaperSessionDetailPanel {
  sessionId: string;
  statusLabel: string;
  statusTone: AcceptanceLevel;
  ariaLabel: string;
  infoRows: PaperSessionFieldRow[];
  metricRows: PaperSessionMetricRow[];
  replay: PaperSessionReplayPanel | null;
}

export interface PaperSessionState {
  sessions: PaperSessionSummary[];
  selectedSessionId: string | null;
  selectedSessionDetail: PaperSessionDetail | null;
  sessionReplayVerification: PaperSessionReplayVerification | null;
  form: PaperSessionForm;
  showCreateForm: boolean;
  busyCommand: PaperSessionBusyCommand | null;
  isBusy: boolean;
  errorText: string | null;
  rows: PaperSessionRow[];
  detail: PaperSessionDetailPanel | null;
  emptyText: string;
  selectedSessionLabel: string | null;
  formPanelId: string;
  formDescriptionId: string;
  strategyIdField: PaperSessionFormFieldState;
  initialCashField: PaperSessionFormFieldState;
  formRequirementText: string;
  toggleCreateButtonLabel: string;
  toggleCreateButtonAriaLabel: string;
  toggleCreateButtonDisabledReason: string | null;
  createButtonLabel: string;
  createButtonBusy: boolean;
  createButtonBusyLabel: string | null;
  cancelCreateButtonLabel: string;
  createButtonAriaLabel: string;
  canSubmitCreate: boolean;
  createButtonDisabledReason: string | null;
  canCloseCreateForm: boolean;
  cancelCreateButtonDisabledReason: string | null;
  statusAnnouncement: string;
}

export interface PaperSessionServices {
  getExecutionSessions: () => Promise<PaperSessionSummary[]>;
  createPaperSession: (strategyId: string, strategyName: string | null, initialCash: number) => Promise<PaperSessionSummary>;
  closePaperSession: (sessionId: string) => Promise<TradingActionResult>;
  getPaperSessionDetail: (sessionId: string) => Promise<PaperSessionDetail>;
  getPaperSessionReplayVerification: (sessionId: string) => Promise<PaperSessionReplayVerification>;
}

export interface BuildPaperSessionStateOptions {
  sessions: PaperSessionSummary[];
  selectedSessionId: string | null;
  selectedSessionDetail: PaperSessionDetail | null;
  sessionReplayVerification: PaperSessionReplayVerification | null;
  form: PaperSessionForm;
  showCreateForm: boolean;
  busyCommand: PaperSessionBusyCommand | null;
  errorText: string | null;
}

export interface PaperSessionCreateRequest {
  strategyId: string;
  initialCash: number;
}

export const emptyPaperSessionForm: PaperSessionForm = {
  strategyId: "",
  initialCash: "100000"
};

const defaultPaperSessionServices: PaperSessionServices = {
  getExecutionSessions: () => workstationApi.getExecutionSessions(),
  createPaperSession: (strategyId, strategyName, initialCash) => workstationApi.createPaperSession(strategyId, strategyName, initialCash),
  closePaperSession: (sessionId) => workstationApi.closePaperSession(sessionId),
  getPaperSessionDetail: (sessionId) => workstationApi.getPaperSessionDetail(sessionId),
  getPaperSessionReplayVerification: (sessionId) => workstationApi.getPaperSessionReplayVerification(sessionId)
};

export function usePaperSessionsViewModel({
  services = defaultPaperSessionServices,
  onSessionEvidenceChanged
}: {
  services?: PaperSessionServices;
  onSessionEvidenceChanged?: () => Promise<void> | void;
} = {}) {
  const [sessions, setSessions] = useState<PaperSessionSummary[]>([]);
  const [selectedSessionId, setSelectedSessionId] = useState<string | null>(null);
  const [selectedSessionDetail, setSelectedSessionDetail] = useState<PaperSessionDetail | null>(null);
  const [sessionReplayVerification, setSessionReplayVerification] = useState<PaperSessionReplayVerification | null>(null);
  const [form, setForm] = useState<PaperSessionForm>(emptyPaperSessionForm);
  const [showCreateForm, setShowCreateForm] = useState(false);
  const [busyCommand, setBusyCommand] = useState<PaperSessionBusyCommand | null>({ kind: "loading" });
  const [errorText, setErrorText] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    setBusyCommand({ kind: "loading" });
    setErrorText(null);

    services.getExecutionSessions()
      .then((rows) => {
        if (!cancelled) {
          setSessions(rows);
        }
      })
      .catch((err) => {
        if (!cancelled) {
          setSessions([]);
          setErrorText(toErrorMessage(err, "Failed to load paper sessions."));
        }
      })
      .finally(() => {
        if (!cancelled) {
          setBusyCommand(null);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [services]);

  const state = useMemo(
    () => buildPaperSessionState({
      sessions,
      selectedSessionId,
      selectedSessionDetail,
      sessionReplayVerification,
      form,
      showCreateForm,
      busyCommand,
      errorText
    }),
    [busyCommand, errorText, form, selectedSessionDetail, selectedSessionId, sessionReplayVerification, sessions, showCreateForm]
  );

  const toggleCreateForm = useCallback(() => {
    setShowCreateForm((current) => !current);
    setErrorText(null);
  }, []);

  const closeCreateForm = useCallback(() => {
    setShowCreateForm(false);
    setErrorText(null);
  }, []);

  const updateField = useCallback((field: PaperSessionField, value: string) => {
    setForm((current) => ({ ...current, [field]: value }));
    setErrorText(null);
  }, []);

  const createSession = useCallback(async () => {
    const validationError = validatePaperSessionForm(form);
    if (validationError) {
      setErrorText(validationError);
      return;
    }

    const request = buildPaperSessionCreateRequest(form);
    setBusyCommand({ kind: "creating" });
    setErrorText(null);

    try {
      const summary = await services.createPaperSession(request.strategyId, null, request.initialCash);
      setSessions((current) => [summary, ...current]);
      setShowCreateForm(false);
      setForm(emptyPaperSessionForm);
      await onSessionEvidenceChanged?.();
    } catch (err) {
      setErrorText(toErrorMessage(err, "Failed to create session."));
    } finally {
      setBusyCommand(null);
    }
  }, [form, onSessionEvidenceChanged, services]);

  const closeSession = useCallback(async (sessionId: string) => {
    setBusyCommand({ kind: "closing", sessionId });
    setErrorText(null);

    try {
      const result = await services.closePaperSession(sessionId);
      setSessions((current) => current.map((session) => (
        session.sessionId === sessionId
          ? { ...session, closedAt: result.occurredAt, isActive: false }
          : session
      )));
      setSelectedSessionDetail((current) => {
        if (!current || current.summary.sessionId !== sessionId) {
          return current;
        }

        return {
          ...current,
          summary: {
            ...current.summary,
            closedAt: result.occurredAt,
            isActive: false
          }
        };
      });
      await onSessionEvidenceChanged?.();
    } catch (err) {
      setErrorText(toErrorMessage(err, "Failed to close session."));
    } finally {
      setBusyCommand(null);
    }
  }, [onSessionEvidenceChanged, services]);

  const restoreSession = useCallback(async (sessionId: string) => {
    setBusyCommand({ kind: "restoring", sessionId });
    setErrorText(null);

    try {
      const detail = await services.getPaperSessionDetail(sessionId);
      setSelectedSessionId(sessionId);
      setSelectedSessionDetail(detail);
      setSessionReplayVerification(null);
    } catch (err) {
      setErrorText(toErrorMessage(err, "Failed to restore session."));
    } finally {
      setBusyCommand(null);
    }
  }, [services]);

  const verifySessionReplay = useCallback(async (sessionId: string) => {
    setBusyCommand({ kind: "verifying", sessionId });
    setErrorText(null);

    try {
      const [detail, verification] = await Promise.all([
        services.getPaperSessionDetail(sessionId),
        services.getPaperSessionReplayVerification(sessionId)
      ]);
      setSelectedSessionId(sessionId);
      setSelectedSessionDetail(detail);
      setSessionReplayVerification(verification);
      await onSessionEvidenceChanged?.();
    } catch (err) {
      setErrorText(toErrorMessage(err, "Failed to verify session replay."));
    } finally {
      setBusyCommand(null);
    }
  }, [onSessionEvidenceChanged, services]);

  return {
    ...state,
    toggleCreateForm,
    closeCreateForm,
    updateField,
    createSession,
    closeSession,
    restoreSession,
    verifySessionReplay
  };
}

export function buildPaperSessionState({
  sessions,
  selectedSessionId,
  selectedSessionDetail,
  sessionReplayVerification,
  form,
  showCreateForm,
  busyCommand,
  errorText
}: BuildPaperSessionStateOptions): PaperSessionState {
  const validationError = validatePaperSessionForm(form);
  const isBusy = busyCommand !== null;
  const busyReason = buildPaperSessionBusyReason(busyCommand);
  const canSubmitCreate = !isBusy && validationError === null;
  const canCloseCreateForm = !isBusy;
  const formPanelId = "paper-session-create-form";
  const formDescriptionId = "paper-session-create-requirements";
  const fieldDisabledReason = isBusy ? busyReason : null;

  return {
    sessions,
    selectedSessionId,
    selectedSessionDetail,
    sessionReplayVerification,
    form,
    showCreateForm,
    busyCommand,
    isBusy,
    errorText,
    rows: buildPaperSessionRows({ sessions, selectedSessionId, busyCommand }),
    detail: selectedSessionDetail
      ? buildPaperSessionDetailPanel(selectedSessionDetail, sessionReplayVerification)
      : null,
    emptyText: busyCommand?.kind === "loading"
      ? "Loading paper sessions."
      : "No paper sessions active. Create one above to start tracking execution.",
    selectedSessionLabel: selectedSessionId ? `Selected session: ${selectedSessionId}` : null,
    formPanelId,
    formDescriptionId,
    strategyIdField: {
      id: "paper-session-strategy-id",
      label: "Strategy ID",
      ariaLabel: "Strategy ID",
      field: "strategyId",
      value: form.strategyId,
      type: "text",
      placeholder: "my-strategy-01",
      autoComplete: "off",
      describedBy: formDescriptionId,
      disabled: isBusy,
      disabledReason: fieldDisabledReason,
      invalid: false
    },
    initialCashField: {
      id: "paper-session-initial-cash",
      label: "Initial cash ($)",
      ariaLabel: "Initial cash ($)",
      field: "initialCash",
      value: form.initialCash,
      type: "number",
      autoComplete: "off",
      describedBy: formDescriptionId,
      disabled: isBusy,
      disabledReason: fieldDisabledReason,
      invalid: validationError !== null,
      min: 1000,
      step: 1000
    },
    formRequirementText: busyReason ?? validationError ?? "Strategy ID is optional. Initial cash must be at least $1,000.",
    toggleCreateButtonLabel: showCreateForm ? "Close form" : "New session",
    toggleCreateButtonAriaLabel: showCreateForm ? "Close paper session creation form" : "Open paper session creation form",
    toggleCreateButtonDisabledReason: isBusy && !showCreateForm ? busyReason : null,
    createButtonLabel: busyCommand?.kind === "creating" ? "Creating…" : "Create session",
    createButtonBusy: busyCommand?.kind === "creating",
    createButtonBusyLabel: busyCommand?.kind === "creating" ? "Creating…" : null,
    cancelCreateButtonLabel: "Cancel",
    createButtonAriaLabel: busyCommand?.kind === "creating" ? "Creating paper session" : "Create paper session",
    canSubmitCreate,
    createButtonDisabledReason: canSubmitCreate ? null : busyReason ?? validationError,
    canCloseCreateForm,
    cancelCreateButtonDisabledReason: canCloseCreateForm ? null : busyReason,
    statusAnnouncement: buildPaperSessionAnnouncement({
      sessions,
      selectedSessionDetail,
      sessionReplayVerification,
      busyCommand,
      errorText
    })
  };
}

export function validatePaperSessionForm(form: PaperSessionForm): string | null {
  const initialCash = parsePaperSessionCash(form.initialCash);

  if (initialCash === null || initialCash < 1_000) {
    return "Enter initial cash of at least $1,000.";
  }

  return null;
}

export function buildPaperSessionCreateRequest(
  form: PaperSessionForm,
  now: () => number = Date.now
): PaperSessionCreateRequest {
  return {
    strategyId: form.strategyId.trim() || `strat-${now()}`,
    initialCash: parsePaperSessionCash(form.initialCash) ?? 100_000
  };
}

function buildPaperSessionRows({
  sessions,
  selectedSessionId,
  busyCommand
}: {
  sessions: PaperSessionSummary[];
  selectedSessionId: string | null;
  busyCommand: PaperSessionBusyCommand | null;
}): PaperSessionRow[] {
  return sessions.map((session) => {
    const rowBusy = busyCommand?.sessionId === session.sessionId;
    const anyBusy = busyCommand !== null;
    const busyReason = buildPaperSessionBusyReason(busyCommand);
    const statusLabel = getPaperSessionStatus(session);
    const restoreDisabledReason = anyBusy ? busyReason : null;
    const verifyDisabledReason = anyBusy ? busyReason : null;
    const closeDisabledReason = !session.isActive
      ? "Only active paper sessions can be closed."
      : anyBusy
        ? busyReason
        : null;

    return {
      sessionId: session.sessionId,
      strategyId: session.strategyId,
      initialCashText: formatCurrency(session.initialCash),
      statusLabel,
      isActive: session.isActive,
      isSelected: selectedSessionId === session.sessionId,
      ariaLabel: `${session.sessionId}, ${session.strategyId}, ${statusLabel}, ${formatCurrency(session.initialCash)} initial cash`,
      restoreButtonLabel: rowBusy && busyCommand?.kind === "restoring" ? "Restoring…" : "Restore",
      verifyButtonLabel: rowBusy && busyCommand?.kind === "verifying" ? "Verifying…" : "Verify replay",
      closeButtonLabel: rowBusy && busyCommand?.kind === "closing" ? "Closing…" : "Close",
      restoreAriaLabel: rowBusy && busyCommand?.kind === "restoring"
        ? `Restoring paper session ${session.sessionId}`
        : `Restore paper session ${session.sessionId}`,
      verifyAriaLabel: rowBusy && busyCommand?.kind === "verifying"
        ? `Verifying replay for paper session ${session.sessionId}`
        : `Verify replay for paper session ${session.sessionId}`,
      closeAriaLabel: rowBusy && busyCommand?.kind === "closing"
        ? `Closing paper session ${session.sessionId}`
        : `Close paper session ${session.sessionId}`,
      canRestore: !anyBusy,
      canVerify: !anyBusy,
      canClose: session.isActive && !anyBusy,
      restoreDisabledReason,
      verifyDisabledReason,
      closeDisabledReason
    };
  });
}

function buildPaperSessionBusyReason(busyCommand: PaperSessionBusyCommand | null): string | null {
  if (!busyCommand) {
    return null;
  }

  switch (busyCommand.kind) {
    case "loading":
      return "Paper sessions are still loading.";
    case "creating":
      return "Paper session creation is in progress.";
    case "restoring":
      return `Paper session ${busyCommand.sessionId ?? "restore"} is restoring.`;
    case "verifying":
      return `Paper session ${busyCommand.sessionId ?? "replay"} verification is running.`;
    case "closing":
      return `Paper session ${busyCommand.sessionId ?? "close"} is closing.`;
  }
}

function buildPaperSessionDetailPanel(
  detail: PaperSessionDetail,
  replayVerification: PaperSessionReplayVerification | null
): PaperSessionDetailPanel {
  const replay = replayVerification?.summary.sessionId === detail.summary.sessionId
    ? buildPaperSessionReplayPanel(replayVerification)
    : null;

  return {
    sessionId: detail.summary.sessionId,
    statusLabel: getPaperSessionStatus(detail.summary),
    statusTone: detail.summary.isActive ? "ready" : "review",
    ariaLabel: `Paper session detail for ${detail.summary.sessionId}`,
    infoRows: [
      { label: "Strategy", value: detail.summary.strategyId },
      { label: "Initial cash", value: formatCurrency(detail.summary.initialCash) },
      { label: "Tracked symbols", value: detail.symbols.length > 0 ? detail.symbols.join(", ") : "None" },
      { label: "Orders retained", value: String(detail.orderHistory?.length ?? 0) }
    ],
    metricRows: detail.portfolio
      ? [
          { label: "Cash", value: formatCurrency(detail.portfolio.cash) },
          { label: "Portfolio value", value: formatCurrency(detail.portfolio.portfolioValue) },
          { label: "Open positions", value: String(detail.portfolio.positions.length) }
        ]
      : [],
    replay
  };
}

function buildPaperSessionReplayPanel(verification: PaperSessionReplayVerification): PaperSessionReplayPanel {
  return {
    tone: verification.isConsistent ? "success" : "warning",
    statusLabel: verification.isConsistent ? "Matched current state" : "Mismatch detected",
    ariaLabel: verification.isConsistent
      ? `Replay verification matched current state for ${verification.summary.sessionId}`
      : `Replay verification mismatch detected for ${verification.summary.sessionId}`,
    metadataText: `Source: ${verification.replaySource} · Verified at ${verification.verifiedAt}`,
    rows: [
      { label: "Compared fills", value: String(verification.comparedFillCount) },
      { label: "Compared orders", value: String(verification.comparedOrderCount) },
      { label: "Compared ledger entries", value: String(verification.comparedLedgerEntryCount) },
      { label: "Verification audit", value: verification.verificationAuditId ?? VALUE_STATE_LABELS.unavailable },
      { label: "Last persisted fill", value: verification.lastPersistedFillAt ?? "N/A" },
      { label: "Last persisted order update", value: verification.lastPersistedOrderUpdateAt ?? "N/A" }
    ],
    mismatchReasons: verification.mismatchReasons.slice(0, 3)
  };
}

function buildPaperSessionAnnouncement({
  sessions,
  selectedSessionDetail,
  sessionReplayVerification,
  busyCommand,
  errorText
}: {
  sessions: PaperSessionSummary[];
  selectedSessionDetail: PaperSessionDetail | null;
  sessionReplayVerification: PaperSessionReplayVerification | null;
  busyCommand: PaperSessionBusyCommand | null;
  errorText: string | null;
}): string {
  if (busyCommand) {
    if (busyCommand.kind === "loading") {
      return "Loading paper sessions.";
    }

    if (busyCommand.kind === "creating") {
      return "Creating paper session.";
    }

    if (busyCommand.sessionId) {
      return `${capitalizeWord(busyCommand.kind)} paper session ${busyCommand.sessionId}.`;
    }
  }

  if (errorText) {
    return `Paper session workflow failed: ${errorText}`;
  }

  if (sessionReplayVerification) {
    return sessionReplayVerification.isConsistent
      ? `Replay verification matched current state for ${sessionReplayVerification.summary.sessionId}.`
      : `Replay verification mismatch detected for ${sessionReplayVerification.summary.sessionId}.`;
  }

  if (selectedSessionDetail) {
    return `Paper session ${selectedSessionDetail.summary.sessionId} restored.`;
  }

  return `${sessions.length} paper session${sessions.length === 1 ? "" : "s"} loaded.`;
}

function parsePaperSessionCash(value: string): number | null {
  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed : null;
}

function getPaperSessionStatus(session: PaperSessionSummary): string {
  return session.isActive ? "Active" : "Closed";
}

export type SessionReplayCommandKind =
  | "loading"
  | "starting"
  | "pausing"
  | "resuming"
  | "stopping"
  | "seeking"
  | "applying-speed";

export interface SessionReplayFileOption {
  path: string;
  name: string;
  ariaLabel: string;
  metadataText: string;
}

export interface SessionReplayStatusPanel {
  role: "status" | "alert";
  ariaLive: "polite" | "assertive";
  ariaLabel: string;
  tone: "default" | "warning" | "danger" | "success";
  title: string;
  detail: string;
}

export interface SessionReplayControlsState {
  files: ReplayFileRecord[];
  fileOptions: SessionReplayFileOption[];
  selectedFilePath: string;
  replayStatus: ReplayStatus | null;
  replaySpeed: string;
  seekMs: string;
  loadingFiles: boolean;
  activeCommand: SessionReplayCommandKind | null;
  errorText: string | null;
  isBusy: boolean;
  sectionTitleId: string;
  sectionDescriptionId: string;
  sectionTitle: string;
  sectionDescription: string;
  fileSelectId: string;
  fileSelectLabel: string;
  fileSelectAriaLabel: string;
  fileSelectDescribedBy: string;
  fileEmptyOptionText: string;
  speedInputId: string;
  speedLabel: string;
  speedAriaLabel: string;
  speedHelpId: string;
  speedHelpText: string;
  speedDescribedBy: string;
  seekInputId: string;
  seekLabel: string;
  seekAriaLabel: string;
  seekHelpId: string;
  seekHelpText: string;
  seekDescribedBy: string;
  statusId: string;
  errorId: string;
  speedValidationText: string | null;
  seekValidationText: string | null;
  activeErrorText: string | null;
  statusPanel: SessionReplayStatusPanel;
  canStart: boolean;
  canPause: boolean;
  canResume: boolean;
  canStop: boolean;
  canSeek: boolean;
  canApplySpeed: boolean;
  startDisabledReason: string | null;
  pauseDisabledReason: string | null;
  resumeDisabledReason: string | null;
  stopDisabledReason: string | null;
  seekDisabledReason: string | null;
  applySpeedDisabledReason: string | null;
  startButtonLabel: string;
  pauseButtonLabel: string;
  resumeButtonLabel: string;
  stopButtonLabel: string;
  seekButtonLabel: string;
  applySpeedButtonLabel: string;
  statusText: string;
  statusAnnouncement: string;
}

export interface SessionReplayControlsViewModel extends SessionReplayControlsState {
  selectReplayFile: (path: string) => void;
  updateReplaySpeed: (value: string) => void;
  updateSeekMs: (value: string) => void;
  startReplay: () => Promise<void>;
  pauseReplay: () => Promise<void>;
  resumeReplay: () => Promise<void>;
  stopReplay: () => Promise<void>;
  seekReplay: () => Promise<void>;
  applyReplaySpeed: () => Promise<void>;
}

export interface SessionReplayControlsServices {
  getReplayFiles: () => Promise<{ files: ReplayFileRecord[]; total: number; timestamp: string }>;
  startReplay: (filePath: string, speedMultiplier?: number) => Promise<{ sessionId: string }>;
  getReplayStatus: (sessionId: string) => Promise<ReplayStatus>;
  pauseReplay: (sessionId: string) => Promise<unknown>;
  resumeReplay: (sessionId: string) => Promise<unknown>;
  stopReplay: (sessionId: string) => Promise<unknown>;
  seekReplay: (sessionId: string, positionMs: number) => Promise<unknown>;
  setReplaySpeed: (sessionId: string, speedMultiplier: number) => Promise<unknown>;
}

export interface BuildSessionReplayControlsStateOptions {
  files: ReplayFileRecord[];
  selectedFilePath: string;
  replayStatus: ReplayStatus | null;
  replaySpeed: string;
  seekMs: string;
  loadingFiles: boolean;
  activeCommand: SessionReplayCommandKind | null;
  errorText: string | null;
}

const defaultSessionReplayControlsServices: SessionReplayControlsServices = {
  getReplayFiles: () => workstationApi.getReplayFiles(),
  startReplay: (filePath, speedMultiplier) => workstationApi.startReplay(filePath, speedMultiplier),
  getReplayStatus: (sessionId) => workstationApi.getReplayStatus(sessionId),
  pauseReplay: (sessionId) => workstationApi.pauseReplay(sessionId),
  resumeReplay: (sessionId) => workstationApi.resumeReplay(sessionId),
  stopReplay: (sessionId) => workstationApi.stopReplay(sessionId),
  seekReplay: (sessionId, positionMs) => workstationApi.seekReplay(sessionId, positionMs),
  setReplaySpeed: (sessionId, speedMultiplier) => workstationApi.setReplaySpeed(sessionId, speedMultiplier)
};

export function useSessionReplayControlsViewModel(
  services: SessionReplayControlsServices = defaultSessionReplayControlsServices
): SessionReplayControlsViewModel {
  const [files, setFiles] = useState<ReplayFileRecord[]>([]);
  const [selectedFilePath, setSelectedFilePath] = useState("");
  const [replayStatus, setReplayStatus] = useState<ReplayStatus | null>(null);
  const [replaySpeed, setReplaySpeed] = useState("1");
  const [seekMs, setSeekMs] = useState("0");
  const [loadingFiles, setLoadingFiles] = useState(true);
  const [activeCommand, setActiveCommand] = useState<SessionReplayCommandKind | null>("loading");
  const [errorText, setErrorText] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;

    setLoadingFiles(true);
    setActiveCommand("loading");
    setErrorText(null);

    services.getReplayFiles()
      .then((result) => {
        if (cancelled) {
          return;
        }

        setFiles(result.files);
        setSelectedFilePath((current) => current || result.files[0]?.path || "");
      })
      .catch((err) => {
        if (cancelled) {
          return;
        }

        setFiles([]);
        setSelectedFilePath("");
        setErrorText(toErrorMessage(err, "Failed to load replay files."));
      })
      .finally(() => {
        if (!cancelled) {
          setLoadingFiles(false);
          setActiveCommand(null);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [services]);

  const state = useMemo(
    () => buildSessionReplayControlsState({
      files,
      selectedFilePath,
      replayStatus,
      replaySpeed,
      seekMs,
      loadingFiles,
      activeCommand,
      errorText
    }),
    [activeCommand, errorText, files, loadingFiles, replaySpeed, replayStatus, seekMs, selectedFilePath]
  );

  const selectReplayFile = useCallback((path: string) => {
    setSelectedFilePath(path);
    setErrorText(null);
  }, []);

  const updateReplaySpeed = useCallback((value: string) => {
    setReplaySpeed(value);
    setErrorText(null);
  }, []);

  const updateSeekMs = useCallback((value: string) => {
    setSeekMs(value);
    setErrorText(null);
  }, []);

  const startReplayCommand = useCallback(async () => {
    const speed = parseReplaySpeed(replaySpeed);

    if (!selectedFilePath) {
      setErrorText("Select a replay file before starting replay.");
      return;
    }

    if (speed === null) {
      setErrorText(validateReplaySpeed(replaySpeed));
      return;
    }

    setActiveCommand("starting");
    setErrorText(null);

    try {
      const started = await services.startReplay(selectedFilePath, speed);
      setReplayStatus(await services.getReplayStatus(started.sessionId));
    } catch (err) {
      setErrorText(toErrorMessage(err, "Failed to start replay."));
    } finally {
      setActiveCommand(null);
    }
  }, [replaySpeed, selectedFilePath, services]);

  const runReplayCommand = useCallback(async (
    command: Exclude<SessionReplayCommandKind, "loading" | "starting">,
    action: (sessionId: string) => Promise<unknown>,
    fallback: string,
    options: { clearStatus?: boolean } = {}
  ) => {
    const status = replayStatus;

    if (!status) {
      setErrorText("Start a replay before using controls.");
      return;
    }

    setActiveCommand(command);
    setErrorText(null);

    try {
      await action(status.sessionId);
      if (options.clearStatus) {
        setReplayStatus(null);
      } else {
        setReplayStatus(await services.getReplayStatus(status.sessionId));
      }
    } catch (err) {
      setErrorText(toErrorMessage(err, fallback));
    } finally {
      setActiveCommand(null);
    }
  }, [replayStatus, services]);

  const seekReplayCommand = useCallback(async () => {
    const positionMs = parseReplaySeekMs(seekMs);

    if (positionMs === null) {
      setErrorText(validateReplaySeekMs(seekMs));
      return;
    }

    await runReplayCommand(
      "seeking",
      (sessionId) => services.seekReplay(sessionId, positionMs),
      "Replay seek failed."
    );
  }, [runReplayCommand, seekMs, services]);

  const applyReplaySpeedCommand = useCallback(async () => {
    const speed = parseReplaySpeed(replaySpeed);

    if (speed === null) {
      setErrorText(validateReplaySpeed(replaySpeed));
      return;
    }

    await runReplayCommand(
      "applying-speed",
      (sessionId) => services.setReplaySpeed(sessionId, speed),
      "Replay speed update failed."
    );
  }, [replaySpeed, runReplayCommand, services]);

  return {
    ...state,
    selectReplayFile,
    updateReplaySpeed,
    updateSeekMs,
    startReplay: startReplayCommand,
    pauseReplay: () => runReplayCommand(
      "pausing",
      (sessionId) => services.pauseReplay(sessionId),
      "Replay pause failed."
    ),
    resumeReplay: () => runReplayCommand(
      "resuming",
      (sessionId) => services.resumeReplay(sessionId),
      "Replay resume failed."
    ),
    stopReplay: () => runReplayCommand(
      "stopping",
      (sessionId) => services.stopReplay(sessionId),
      "Replay stop failed.",
      { clearStatus: true }
    ),
    seekReplay: seekReplayCommand,
    applyReplaySpeed: applyReplaySpeedCommand
  };
}

export function buildSessionReplayControlsState({
  files,
  selectedFilePath,
  replayStatus,
  replaySpeed,
  seekMs,
  loadingFiles,
  activeCommand,
  errorText
}: BuildSessionReplayControlsStateOptions): SessionReplayControlsState {
  const speedValidationText = validateReplaySpeed(replaySpeed);
  const seekValidationText = validateReplaySeekMs(seekMs);
  const isBusy = loadingFiles || activeCommand !== null;
  const hasReplayStatus = replayStatus !== null;
  const statusId = "session-replay-status";
  const errorId = "session-replay-error";
  const speedHelpId = "session-replay-speed-help";
  const seekHelpId = "session-replay-seek-help";
  const activeErrorText = errorText ?? speedValidationText ?? seekValidationText;
  const fileSelectDescribedBy = [statusId, activeErrorText ? errorId : null].filter(Boolean).join(" ");
  const speedDescribedBy = [statusId, speedHelpId, activeErrorText ? errorId : null]
    .filter(Boolean)
    .join(" ");
  const seekDescribedBy = [statusId, seekHelpId, activeErrorText ? errorId : null]
    .filter(Boolean)
    .join(" ");
  const selectedFileName = files.find((file) => file.path === selectedFilePath)?.name ?? null;
  const statusPanel = buildSessionReplayStatusPanel({
    files,
    selectedFilePath,
    selectedFileName,
    replayStatus,
    loadingFiles,
    activeCommand,
    activeErrorText
  });
  const baseDisabledReason = buildSessionReplayBaseDisabledReason({
    loadingFiles,
    activeCommand,
    hasReplayStatus,
    selectedFilePath,
    speedValidationText,
    seekValidationText
  });

  return {
    files,
    fileOptions: files.map(buildSessionReplayFileOption),
    selectedFilePath,
    replayStatus,
    replaySpeed,
    seekMs,
    loadingFiles,
    activeCommand,
    errorText,
    isBusy,
    sectionTitleId: "session-replay-title",
    sectionDescriptionId: "session-replay-description",
    sectionTitle: "Session replay controls",
    sectionDescription: "Start and control replay for reconnect/resume validation.",
    fileSelectId: "session-replay-file",
    fileSelectLabel: "Replay file",
    fileSelectAriaLabel: loadingFiles ? "Replay file, loading files" : "Replay file",
    fileSelectDescribedBy,
    fileEmptyOptionText: loadingFiles ? "Loading replay files..." : "No replay files available",
    speedInputId: "session-replay-speed",
    speedLabel: "Replay speed",
    speedAriaLabel: "Replay speed multiplier",
    speedHelpId,
    speedHelpText: "Multiplier greater than 0.",
    speedDescribedBy,
    seekInputId: "session-replay-seek",
    seekLabel: "Seek position",
    seekAriaLabel: "Seek position in milliseconds",
    seekHelpId,
    seekHelpText: "Position in milliseconds from replay start.",
    seekDescribedBy,
    statusId,
    errorId,
    speedValidationText,
    seekValidationText,
    activeErrorText,
    statusPanel,
    canStart: !isBusy && selectedFilePath.trim().length > 0 && speedValidationText === null,
    canPause: !isBusy && hasReplayStatus,
    canResume: !isBusy && hasReplayStatus,
    canStop: !isBusy && hasReplayStatus,
    canSeek: !isBusy && hasReplayStatus && seekValidationText === null,
    canApplySpeed: !isBusy && hasReplayStatus && speedValidationText === null,
    startDisabledReason: !isBusy && selectedFilePath.trim().length === 0
      ? "Select a replay file before starting replay."
      : !isBusy && speedValidationText
        ? speedValidationText
        : baseDisabledReason,
    pauseDisabledReason: baseDisabledReason,
    resumeDisabledReason: baseDisabledReason,
    stopDisabledReason: baseDisabledReason,
    seekDisabledReason: !isBusy && seekValidationText ? seekValidationText : baseDisabledReason,
    applySpeedDisabledReason: !isBusy && speedValidationText ? speedValidationText : baseDisabledReason,
    startButtonLabel: activeCommand === "starting" ? "Starting..." : "Start",
    pauseButtonLabel: activeCommand === "pausing" ? "Pausing..." : "Pause",
    resumeButtonLabel: activeCommand === "resuming" ? "Resuming..." : "Resume",
    stopButtonLabel: activeCommand === "stopping" ? "Stopping..." : "Stop",
    seekButtonLabel: activeCommand === "seeking" ? "Seeking..." : "Seek",
    applySpeedButtonLabel: activeCommand === "applying-speed" ? "Applying speed..." : "Apply speed",
    statusText: buildSessionReplayStatusText({ files, selectedFilePath, replayStatus, loadingFiles }),
    statusAnnouncement: buildSessionReplayAnnouncement({
      files,
      selectedFilePath,
      replayStatus,
      loadingFiles,
      activeCommand,
      errorText
    })
  };
}

function buildSessionReplayFileOption(file: ReplayFileRecord): SessionReplayFileOption {
  const metadata = formatReplayFileMetadata(file);

  return {
    path: file.path,
    name: file.name,
    metadataText: metadata,
    ariaLabel: metadata ? `${file.name}, ${metadata}` : file.name
  };
}

function formatReplayFileMetadata(file: ReplayFileRecord): string {
  const details = [
    file.symbol,
    file.eventType,
    file.isCompressed ? "compressed" : null,
    file.lastModified
  ].filter(Boolean);

  return details.length > 0 ? details.join(" / ") : "";
}

function buildSessionReplayStatusText({
  files,
  selectedFilePath,
  replayStatus,
  loadingFiles
}: {
  files: ReplayFileRecord[];
  selectedFilePath: string;
  replayStatus: ReplayStatus | null;
  loadingFiles: boolean;
}): string {
  if (replayStatus) {
    return `Replay ${replayStatus.status} · ${replayStatus.eventsProcessed}/${replayStatus.totalEvents} (${replayStatus.progressPercent}%)`;
  }

  if (loadingFiles) {
    return "Loading replay files.";
  }

  if (files.length === 0) {
    return "No replay files available.";
  }

  const selectedFileName = files.find((file) => file.path === selectedFilePath)?.name ?? "selected file";
  return `Ready to replay ${selectedFileName}.`;
}

function buildSessionReplayAnnouncement({
  files,
  selectedFilePath,
  replayStatus,
  loadingFiles,
  activeCommand,
  errorText
}: {
  files: ReplayFileRecord[];
  selectedFilePath: string;
  replayStatus: ReplayStatus | null;
  loadingFiles: boolean;
  activeCommand: SessionReplayCommandKind | null;
  errorText: string | null;
}): string {
  if (activeCommand) {
    return formatSessionReplayCommandAnnouncement(activeCommand);
  }

  if (errorText) {
    return `Session replay failed: ${errorText}`;
  }

  if (replayStatus) {
    return `Replay ${replayStatus.status} for ${replayStatus.sessionId} at ${replayStatus.progressPercent} percent.`;
  }

  if (loadingFiles) {
    return "Loading replay files.";
  }

  if (files.length === 0) {
    return "No replay files available.";
  }

  const selectedFileName = files.find((file) => file.path === selectedFilePath)?.name ?? "selected file";
  return `Replay file ${selectedFileName} selected.`;
}

function formatSessionReplayCommandAnnouncement(command: SessionReplayCommandKind): string {
  const announcements: Record<SessionReplayCommandKind, string> = {
    loading: "Loading replay files.",
    starting: "Starting session replay.",
    pausing: "Pausing session replay.",
    resuming: "Resuming session replay.",
    stopping: "Stopping session replay.",
    seeking: "Seeking session replay.",
    "applying-speed": "Applying replay speed."
  };

  return announcements[command];
}

function validateReplaySpeed(value: string): string | null {
  return parseReplaySpeed(value) === null
    ? "Enter a replay speed greater than 0."
    : null;
}

function validateReplaySeekMs(value: string): string | null {
  return parseReplaySeekMs(value) === null
    ? "Enter a seek position of 0 ms or greater."
    : null;
}

function parseReplaySpeed(value: string): number | null {
  const parsed = Number(value);
  return Number.isFinite(parsed) && parsed > 0 ? parsed : null;
}

function parseReplaySeekMs(value: string): number | null {
  const parsed = Number(value);
  return Number.isFinite(parsed) && parsed >= 0 ? parsed : null;
}

export type TradingConfirmAction =
  | { kind: "cancel-order"; orderId: string }
  | { kind: "cancel-all" }
  | { kind: "close-position"; positionKey: string; symbol: string; side?: string; quantity?: string }
  | { kind: "pause-strategy"; strategyId: string }
  | { kind: "stop-strategy"; strategyId: string }
  | { kind: "open-circuit-breaker" }
  | { kind: "close-circuit-breaker" };

export interface StrategyLifecycleControlsState {
  strategyId: string;
  strategyIdValue: string;
  strategyIdInputId: string;
  strategyIdHelpId: string;
  strategyIdStatusId: string;
  titleId: string;
  title: string;
  description: string;
  strategyIdLabel: string;
  strategyIdPlaceholder: string;
  helpText: string;
  statusText: string;
  statusAnnouncement: string;
  canPause: boolean;
  canStop: boolean;
  pauseButtonLabel: string;
  stopButtonLabel: string;
  pauseAriaLabel: string;
  stopAriaLabel: string;
  pauseDisabledReason: string | null;
  stopDisabledReason: string | null;
  pauseAction: TradingConfirmAction | null;
  stopAction: TradingConfirmAction | null;
}

export interface StrategyLifecycleControlsViewModel extends StrategyLifecycleControlsState {
  updateStrategyId: (value: string) => void;
  openPauseConfirm: () => void;
  openStopConfirm: () => void;
}

export function useStrategyLifecycleControlsViewModel({
  openConfirm
}: {
  openConfirm: (action: TradingConfirmAction) => void;
}): StrategyLifecycleControlsViewModel {
  const [strategyId, setStrategyId] = useState("");
  const state = useMemo(() => buildStrategyLifecycleControlsState(strategyId), [strategyId]);

  const openPauseConfirm = useCallback(() => {
    if (state.pauseAction) {
      openConfirm(state.pauseAction);
    }
  }, [openConfirm, state.pauseAction]);

  const openStopConfirm = useCallback(() => {
    if (state.stopAction) {
      openConfirm(state.stopAction);
    }
  }, [openConfirm, state.stopAction]);

  return {
    ...state,
    updateStrategyId: setStrategyId,
    openPauseConfirm,
    openStopConfirm
  };
}

export function buildStrategyLifecycleControlsState(strategyId: string): StrategyLifecycleControlsState {
  const strategyIdValue = strategyId.trim();
  const hasStrategyId = strategyIdValue.length > 0;
  const missingStrategyReason = "Enter a registered strategy ID before using lifecycle actions.";
  const pauseAction: TradingConfirmAction | null = hasStrategyId
    ? { kind: "pause-strategy", strategyId: strategyIdValue }
    : null;
  const stopAction: TradingConfirmAction | null = hasStrategyId
    ? { kind: "stop-strategy", strategyId: strategyIdValue }
    : null;
  const statusText = hasStrategyId
    ? `Ready to open lifecycle confirmation for ${strategyIdValue}.`
    : "Enter a registered strategy ID to enable lifecycle actions.";

  return {
    strategyId,
    strategyIdValue,
    strategyIdInputId: "trading-strategy-lifecycle-id",
    strategyIdHelpId: "trading-strategy-lifecycle-help",
    strategyIdStatusId: "trading-strategy-lifecycle-status",
    titleId: "trading-strategy-lifecycle-title",
    title: "Strategy lifecycle",
    description: "Pause or stop a running strategy by its registered ID. Changes open a confirmation before execution.",
    strategyIdLabel: "Strategy ID",
    strategyIdPlaceholder: "e.g. mean-reversion-fx-01",
    helpText: "Use the registered strategy ID from the active paper session or Strategy run record.",
    statusText,
    statusAnnouncement: hasStrategyId
      ? `Strategy lifecycle controls ready for ${strategyIdValue}.`
      : "Strategy lifecycle controls are waiting for a strategy ID.",
    canPause: hasStrategyId,
    canStop: hasStrategyId,
    pauseButtonLabel: "Pause",
    stopButtonLabel: "Stop",
    pauseAriaLabel: hasStrategyId
      ? `Open pause confirmation for strategy ${strategyIdValue}`
      : "Enter a strategy ID before pausing a strategy",
    stopAriaLabel: hasStrategyId
      ? `Open stop confirmation for strategy ${strategyIdValue}`
      : "Enter a strategy ID before stopping a strategy",
    pauseDisabledReason: hasStrategyId ? null : missingStrategyReason,
    stopDisabledReason: hasStrategyId ? null : missingStrategyReason,
    pauseAction,
    stopAction
  };
}

export interface TradingConfirmState {
  action: TradingConfirmAction | null;
  busy: boolean;
  result: TradingActionResult | null;
  error: string | null;
  acknowledged: boolean;
  cancelAllPreview?: CancelAllPreview | null;
  previewLoading?: boolean;
  /** What a pause or stop would affect. Advisory: a failed load leaves the command available. */
  interventionPreview?: InterventionPreviewLoad | null;
}

export interface TradingConfirmResultPanel {
  status: string;
  message: string;
  actionId: string;
  tone: "success" | "warning";
  ariaLabel: string;
}

export interface TradingConfirmErrorPanel {
  text: string;
  ariaLabel: string;
}

export interface TradingConfirmAcknowledgementState {
  id: string;
  label: string;
  description: string;
  checked: boolean;
  disabled: boolean;
  disabledReason: string | null;
}

export interface TradingConfirmDialogState {
  open: boolean;
  title: string;
  description: string;
  dialogTitleId: string;
  dialogDescriptionId: string;
  statusAnnouncement: string;
  cancelButtonLabel: string;
  confirmButtonLabel: string;
  confirmButtonVariant: "default" | "destructive";
  closeButtonLabel: string;
  confirmAriaLabel: string;
  closeAriaLabel: string;
  confirmDisabledReason: string | null;
  acknowledgement: TradingConfirmAcknowledgementState;
  canClose: boolean;
  canConfirm: boolean;
  isCompleted: boolean;
  resultPanel: TradingConfirmResultPanel | null;
  errorPanel: TradingConfirmErrorPanel | null;
}

export interface TradingConfirmServices {
  getCancelAllPreview?: () => Promise<CancelAllPreview>;
  cancelOrder: (orderId: string) => Promise<TradingActionResult>;
  cancelAllOrders: () => Promise<TradingActionResult>;
  closePosition: (positionKey: string, fundAccountId?: string | null) => Promise<TradingActionResult>;
  getStrategyInterventionPreview?: (strategyId: string, action: "pause" | "stop") => Promise<StrategyInterventionPreview>;
  pauseStrategy: (strategyId: string) => Promise<VerifiedOperationOutcome>;
  stopStrategy: (strategyId: string) => Promise<VerifiedOperationOutcome>;
  updateExecutionCircuitBreaker: (
    request: UpdateExecutionCircuitBreakerRequest
  ) => Promise<ExecutionCircuitBreakerActivationResponse>;
}

export interface TradingConfirmViewModel extends TradingConfirmDialogState {
  state: TradingConfirmState;
  openConfirm: (action: TradingConfirmAction) => void;
  closeConfirm: () => void;
  setReviewAcknowledged: (value: boolean) => void;
  executeConfirm: () => Promise<void>;
}

const defaultTradingConfirmServices: TradingConfirmServices = {
  getCancelAllPreview: readCancelAllPreview,
  getStrategyInterventionPreview: readStrategyInterventionPreview,
  cancelOrder: (orderId) => workstationApi.cancelOrder(orderId),
  cancelAllOrders: () => workstationApi.cancelAllOrders(),
  closePosition: (positionKey, fundAccountId) => workstationApi.closePosition(positionKey, fundAccountId),
  pauseStrategy: (strategyId) => workstationApi.pauseStrategy(strategyId),
  stopStrategy: (strategyId) => workstationApi.stopStrategy(strategyId),
  updateExecutionCircuitBreaker: (request) => workstationApi.updateExecutionCircuitBreaker(request)
};

export function useTradingConfirmViewModel({
  services = defaultTradingConfirmServices,
  onActionSettled,
  positionsAvailable = true,
  blotter,
  fundAccountId
}: {
  services?: TradingConfirmServices;
  positionsAvailable?: boolean;
  blotter?: Pick<TradingBlotterViewModel, "positionRows" | "orderRows" | "ordersAvailable">;
  onActionSettled?: () => Promise<void> | void;
  fundAccountId?: string | null;
} = {}): TradingConfirmViewModel {
  const [state, setState] = useState<TradingConfirmState>(() => createTradingConfirmState());
  const executingRef = useRef(false);
  const previewRevisionRef = useRef(0);

  const [scope, setScope] = useState(fundAccountId);
  const targetAvailable = useCallback((action: TradingConfirmAction) => {
    if (action.kind === "close-position") {
      return positionsAvailable && (!blotter || blotter.positionRows.filter(
        (row) => row.positionKey === action.positionKey && row.symbol === action.symbol
          && (action.side === undefined || row.side === action.side)
          && (action.quantity === undefined || row.quantity === action.quantity)
      ).length === 1);
    }
    if (action.kind === "cancel-order" && blotter) {
      return blotter.ordersAvailable && blotter.orderRows.filter((row) => row.orderId === action.orderId).length === 1;
    }
    return action.kind !== "cancel-all" || !blotter || blotter.ordersAvailable;
  }, [blotter, positionsAvailable]);

  // An unsubmitted action belongs to exactly one account and visible record.
  // Keep the receipt for a completed command in its own scope even if the row has gone.
  if (scope !== fundAccountId) {
    setScope(fundAccountId);
    setState(createTradingConfirmState());
  } else if (state.action && !state.busy && !state.result && !targetAvailable(state.action)) {
    setState(createTradingConfirmState());
  }

  // A callback retained by a dialog cannot execute a review that has since been revoked.
  const reviewedAction = useRef<TradingConfirmAction | null>(null);
  useLayoutEffect(() => {
    reviewedAction.current = state.acknowledged && !state.busy && !state.result ? state.action : null;
    return () => { reviewedAction.current = null; };
  }, [state]);

  const openConfirm = useCallback((action: TradingConfirmAction) => {
    if (executingRef.current || !targetAvailable(action)) return;
    const revision = ++previewRevisionRef.current;
    setState((current) => current.busy ? current : createTradingConfirmState(action));
    if (action.kind === "cancel-all") {
      setState((current) => ({ ...current, previewLoading: true }));
      (services.getCancelAllPreview ? services.getCancelAllPreview() : Promise.reject(new Error("OMS preview service is unavailable."))).then((preview) => {
        if (revision !== previewRevisionRef.current) return;
        setState((current) => current.action?.kind === "cancel-all" ? { ...current, cancelAllPreview: preview, previewLoading: false } : current);
      }).catch((failure: unknown) => {
        if (revision !== previewRevisionRef.current) return;
        setState((current) => ({ ...current, previewLoading: false, error: failure instanceof Error ? failure.message : "The OMS open-order population could not be verified." }));
      });
    }
    const readIntervention = services.getStrategyInterventionPreview;
    if ((action.kind === "pause-strategy" || action.kind === "stop-strategy") && readIntervention) {
      const command = action.kind === "pause-strategy" ? "pause" : "stop";
      setState((current) => current.action === action ? { ...current, interventionPreview: { status: "loading" } } : current);
      void loadInterventionPreview(() => readIntervention(action.strategyId, command)).then((load) => {
        if (revision !== previewRevisionRef.current) return;
        setState((current) => current.action === action ? { ...current, interventionPreview: load } : current);
      });
    }
  }, [targetAvailable, services]);

  const closeConfirm = useCallback(() => {
    if (executingRef.current) return;
    previewRevisionRef.current += 1;
    setState((current) => current.busy ? current : createTradingConfirmState());
  }, []);

  const setReviewAcknowledged = useCallback((value: boolean) => {
    setState((current) => {
      if (!current.action || current.busy || current.result) {
        return current;
      }

      return { ...current, acknowledged: value };
    });
  }, []);

  const executeConfirm = useCallback(async () => {
    const action = state.action;
    if (!action || action !== reviewedAction.current || !targetAvailable(action) || !state.acknowledged || state.busy || state.result || executingRef.current || (action.kind === "cancel-all" && (!state.cancelAllPreview || state.previewLoading)) || interventionConfirmBlock(state.interventionPreview)) {
      return;
    }

    executingRef.current = true;
    setState((current) => ({ ...current, busy: true, result: null, error: null }));

    try {
      const result = await executeTradingConfirmAction(action, services, fundAccountId);
      await onActionSettled?.();
      setState((current) => current.action === action ? { ...current, busy: false, result } : current);
    } catch (err) {
      setState((current) => current.action === action ? {
        ...current,
        busy: false,
        error: toErrorMessage(err, "Action failed.")
      } : current);
    } finally {
      executingRef.current = false;
    }
  }, [fundAccountId, onActionSettled, services, state, targetAvailable]);

  const dialogState = useMemo(() => buildTradingConfirmDialogState(state), [state]);

  return {
    ...dialogState,
    state,
    openConfirm,
    closeConfirm,
    setReviewAcknowledged,
    executeConfirm
  };
}

export function createTradingConfirmState(action: TradingConfirmAction | null = null, acknowledged = false): TradingConfirmState {
  return {
    action,
    busy: false,
    result: null,
    error: null,
    acknowledged
  };
}

export function buildTradingConfirmDialogState(state: TradingConfirmState): TradingConfirmDialogState {
  const title = state.action ? tradingConfirmActionLabel(state.action) : "";
  const description = state.action?.kind === "cancel-all"
    ? `${tradingConfirmActionDescription(state.action)} ${state.cancelAllPreview ? `OMS snapshot: ${state.cancelAllPreview.orderIds.length} open order(s), received in the browser at ${state.cancelAllPreview.observedAt}. The open book can change before execution; the result reports surviving orders.` : "The current OMS population must be verified before confirmation."}`
    : state.action ? tradingConfirmActionDescription(state.action) : "";
  const isCompleted = state.result !== null;
  const actionId = state.action ? sanitizeDomId(tradingConfirmActionDomKey(state.action)) : "none";
  const resultPanel = state.result ? buildTradingConfirmResultPanel(state.result) : null;
  const errorPanel = state.error ? { text: state.error, ariaLabel: `Confirmation action failed: ${state.error}` } : null;
  const confirmDisabledReason = buildTradingConfirmDisabledReason(state, isCompleted);
  const acknowledgementDisabledReason = buildTradingConfirmAcknowledgementDisabledReason(state, isCompleted);
  const canConfirm = Boolean(state.action) && !state.busy && !isCompleted && state.acknowledged && !(state.action?.kind === "cancel-all" && (!state.cancelAllPreview || state.previewLoading)) && !interventionConfirmBlock(state.interventionPreview);

  return {
    open: state.action !== null,
    title,
    description,
    dialogTitleId: `trading-confirm-${actionId}-title`,
    dialogDescriptionId: `trading-confirm-${actionId}-description`,
    statusAnnouncement: buildTradingConfirmStatusAnnouncement({ title, busy: state.busy, result: state.result, error: state.error }),
    cancelButtonLabel: "Cancel",
    confirmButtonLabel: state.busy ? "Processing..." : "Confirm",
    confirmButtonVariant: isDestructiveTradingAction(state.action) ? "destructive" : "default",
    closeButtonLabel: "Close",
    confirmAriaLabel: title ? `Confirm ${title.toLowerCase()}` : "Confirm trading action",
    closeAriaLabel: title ? `Close ${title.toLowerCase()} confirmation` : "Close trading action confirmation",
    confirmDisabledReason,
    acknowledgement: {
      id: `trading-confirm-${actionId}-acknowledgement`,
      label: "I reviewed this trading action",
      description: state.action ? tradingConfirmAcknowledgementDescription(state.action) : "Review the trading action before confirming.",
      checked: state.acknowledged,
      disabled: acknowledgementDisabledReason !== null,
      disabledReason: acknowledgementDisabledReason
    },
    canClose: !state.busy,
    canConfirm,
    isCompleted,
    resultPanel,
    errorPanel
  };
}

function isDestructiveTradingAction(action: TradingConfirmAction | null): boolean {
  return action?.kind === "cancel-order"
    || action?.kind === "cancel-all"
    || action?.kind === "close-position"
    || action?.kind === "stop-strategy"
    || action?.kind === "open-circuit-breaker";
}

function buildTradingConfirmDisabledReason(state: TradingConfirmState, isCompleted: boolean): string | null {
  if (!state.action) {
    return "Open a trading action before confirming.";
  }

  if (state.busy) {
    return "Wait for this trading action to finish.";
  }

  if (state.action.kind === "cancel-all" && (!state.cancelAllPreview || state.previewLoading)) {
    return state.previewLoading ? "Loading the current OMS open-order population." : "Verify the current OMS open-order population before confirming.";
  }

  if (isCompleted) {
    return "This trading action already has a result.";
  }

  const interventionBlock = interventionConfirmBlock(state.interventionPreview);
  if (interventionBlock) {
    return interventionBlock;
  }

  if (!state.acknowledged) {
    return "Review and acknowledge the trading action before confirming.";
  }

  return null;
}

function buildTradingConfirmAcknowledgementDisabledReason(state: TradingConfirmState, isCompleted: boolean): string | null {
  if (!state.action) {
    return "Open a trading action before acknowledging.";
  }

  if (state.busy) {
    return "Wait for this trading action to finish.";
  }

  if (isCompleted) {
    return "This trading action already has a result.";
  }

  return null;
}

function buildTradingConfirmResultPanel(result: TradingActionResult): TradingConfirmResultPanel {
  const isSuccess = result.status === "Accepted" || result.status === "Completed";

  return {
    status: result.status,
    message: result.message,
    actionId: result.actionId,
    tone: isSuccess ? "success" : "warning",
    ariaLabel: `Action ${result.status.toLowerCase()}: ${result.message}`
  };
}

async function executeTradingConfirmAction(
  action: TradingConfirmAction,
  services: TradingConfirmServices,
  fundAccountId?: string | null
): Promise<TradingActionResult> {
  if (action.kind === "cancel-order") {
    return services.cancelOrder(action.orderId);
  }

  if (action.kind === "cancel-all") {
    return services.cancelAllOrders();
  }

  if (action.kind === "close-position") {
    return services.closePosition(action.positionKey, fundAccountId);
  }

  if (action.kind === "open-circuit-breaker" || action.kind === "close-circuit-breaker") {
    const shouldOpen = action.kind === "open-circuit-breaker";
    const response = await services.updateExecutionCircuitBreaker({
      isOpen: shouldOpen,
      reason: shouldOpen
        ? "Kill switch pulled from the browser workstation."
        : "Circuit breaker reset from the browser workstation."
    });
    return buildCircuitBreakerActionResult(shouldOpen, response);
  }

  return action.kind === "pause-strategy"
    ? strategyLifecycleActionResult("pause", await services.pauseStrategy(action.strategyId))
    : strategyLifecycleActionResult("stop", await services.stopStrategy(action.strategyId));
}

function tradingConfirmActionLabel(action: TradingConfirmAction): string {
  switch (action.kind) {
    case "cancel-order": return `Cancel order ${action.orderId}`;
    case "cancel-all": return "Cancel all open orders";
    case "close-position": return `Close position - ${action.symbol}`;
    case "pause-strategy": return `Pause strategy - ${action.strategyId}`;
    case "stop-strategy": return `Stop strategy - ${action.strategyId}`;
    case "open-circuit-breaker": return "Open execution circuit breaker";
    case "close-circuit-breaker": return "Reset execution circuit breaker";
  }
}

function tradingConfirmActionDescription(action: TradingConfirmAction): string {
  switch (action.kind) {
    case "cancel-order":
      return "This will request cancellation of the selected order. Partial fills that already occurred are not reversed.";
    case "cancel-all":
      return "This requests cancellation across the entire active OMS open book, including other accounts and strategies. The selected account and table filters do not limit this action. Partial fills that already occurred are not reversed.";
    case "close-position":
      return "A market order will be submitted to flatten the full position at the next available price. You will remain responsible for the resulting fill.";
    case "pause-strategy":
      return "Pausing stops the strategy from acting on new market events until an operator resumes it. What it does and does not do to open orders and positions is listed below when it can be read.";
    case "stop-strategy":
      return "Stopping ends the strategy's current run. What it does and does not do to open orders and positions is listed below when it can be read.";
    case "open-circuit-breaker":
      return "This halts new order submission across gateways and immediately sweeps every open order for cancellation. Partial fills that already occurred are not reversed, and positions remain until manually flattened.";
    case "close-circuit-breaker":
      return "This resets the breaker and allows order submission to resume. Orders cancelled by the halt are not restored.";
  }
}

function tradingConfirmAcknowledgementDescription(action: TradingConfirmAction): string {
  switch (action.kind) {
    case "cancel-order":
      return `Cancel order ${action.orderId} after reviewing partial-fill risk.`;
    case "cancel-all":
      return "Cancel the entire OMS open book across accounts and strategies after reviewing the affected identities and partial-fill risk.";
    case "close-position":
      return `Flatten ${action.symbol} with a market order after reviewing fill risk.`;
    case "pause-strategy":
      return `Pause strategy ${action.strategyId} after reviewing what it does to open orders and positions.`;
    case "stop-strategy":
      return `Stop strategy ${action.strategyId} after reviewing what it does to open orders and positions.`;
    case "open-circuit-breaker":
      return "Halt order submission and cancel every open order after reviewing partial-fill risk.";
    case "close-circuit-breaker":
      return "Allow order submission to resume after confirming the book is in a state the desk accepts.";
  }
}

function tradingConfirmActionDomKey(action: TradingConfirmAction): string {
  switch (action.kind) {
    case "cancel-order": return `${action.kind}-${action.orderId}`;
    case "cancel-all": return action.kind;
    case "close-position": return `${action.kind}-${action.positionKey}`;
    case "pause-strategy":
    case "stop-strategy":
      return `${action.kind}-${action.strategyId}`;
    case "open-circuit-breaker":
    case "close-circuit-breaker":
      return action.kind;
  }
}

function buildTradingConfirmStatusAnnouncement({
  title,
  busy,
  result,
  error
}: {
  title: string;
  busy: boolean;
  result: TradingActionResult | null;
  error: string | null;
}): string {
  if (!title) {
    return "";
  }

  if (busy) {
    return `${title} processing.`;
  }

  if (error) {
    return `${title} failed: ${error}`;
  }

  if (result) {
    return `${title} ${result.status.toLowerCase()}: ${result.message}`;
  }

  return `${title} confirmation open.`;
}

function sanitizeDomId(value: string): string {
  const normalized = value.trim().toLowerCase().replace(/[^a-z0-9_-]+/g, "-").replace(/^-+|-+$/g, "");
  return normalized || "action";
}

function capitalizeWord(value: string): string {
  return value.charAt(0).toUpperCase() + value.slice(1);
}

export interface OrderTicketServices {
  submitOrder: (request: OrderSubmitRequest) => Promise<OrderResult>;
  previewOrder?: (request: OrderSubmitRequest, signal?: AbortSignal) => Promise<ServerOrderPreview>;
}

export type OrderSubmissionIdentity = { account: string; id: string };
export type OrderRecovery = { scopeKey: string; pending: Map<string, OrderSubmissionIdentity> };

const defaultOrderTicketServices: OrderTicketServices = {
  previewOrder: previewExecutionOrder,
  submitOrder: (request) => workstationApi.submitOrder(request)
};

export function useOrderTicketViewModel({
  services = defaultOrderTicketServices,
  onOrderAccepted,
  fundAccountId,
  scopedPaperIntentKey,
  recovery,
  positions = null,
  positionsAvailable,
  ordersAvailable,
  risk = null,
  manualOrderEntry = null
}: {
  services?: OrderTicketServices;
  onOrderAccepted?: () => Promise<void> | void;
  fundAccountId?: string | null;
  scopedPaperIntentKey?: string | null;
  recovery?: OrderRecovery;
  positions?: TradingPosition[] | null;
  positionsAvailable?: boolean;
  ordersAvailable?: boolean;
  risk?: TradingRiskState | null;
  /** The server's verdict on manual orders for the active routing path (refused live). */
  manualOrderEntry?: TradingManualOrderEntry | null;
} = {}) {
  const normalizedAccountScope = normalizeFundAccountGuid(fundAccountId) ?? null;
  const paperIntentStorageKey = scopedPaperIntentKey && normalizedAccountScope
    ? `meridian.workstation.paper-order-intent.v1.${scopedPaperIntentKey}.${normalizedAccountScope}`
    : null;
  const [restoredRequest] = useState(() => readPendingPaperIntent(paperIntentStorageKey, normalizedAccountScope));
  const pendingPaperIntent = useRef<OrderSubmitRequest | null>(restoredRequest);
  const [form, setForm] = useState<OrderSubmitRequest>(restoredRequest ?? emptyOrderTicketForm);
  const [open, setOpen] = useState(restoredRequest !== null);
  const [phase, setPhase] = useState<OrderTicketPhase>(restoredRequest ? "reconciliation" : "idle");
  const [escalationId, setEscalationId] = useState<string | null>(null);
  const [riskWarnings, setRiskWarnings] = useState<string[]>([]);
  const [orderId, setOrderId] = useState<string | null>(null);
  const [errorText, setErrorText] = useState<string | null>(restoredRequest ? unresolvedPaperIntentMessage : null);
  const [editor, setEditor] = useState<{
    scope: string | null;
    values: Partial<Record<"quantity" | "limitPrice", string>>;
    acknowledged: boolean;
  }>(() => ({ scope: normalizedAccountScope, values: {}, acknowledged: false }));
  const editorMatchesScope = editor.scope === normalizedAccountScope;
  const acknowledged = editorMatchesScope && editor.acknowledged;
  const editorValues = editorMatchesScope ? editor.values : {};
  // Scope-bound derivation withholds the old text and acknowledgement in the first render.
  // Discard the stored session too, so returning to that account cannot revive its review.
  if (!editorMatchesScope) {
    setEditor({ scope: normalizedAccountScope, values: {}, acknowledged: false });
  }
  const submittingRef = useRef(false);
  const [unconfirmedSubmission, setUnconfirmedSubmission] = useState<OrderSubmissionIdentity | null>(
    () => recovery?.pending.get(recovery.scopeKey) ?? null
  );
  const unconfirmedSubmissionRef = useRef(unconfirmedSubmission);
  const [serverPreview, setServerPreview] = useState<ServerOrderPreview | null>(null);
  const [serverPreviewError, setServerPreviewError] = useState<string | null>(null);
  const [serverPreviewLoading, setServerPreviewLoading] = useState(false);
  const [sessionIntent, setSessionIntent] = useState<SessionIntent>("RegularOnly");
  const [previewRevision, setPreviewRevision] = useState(0);
  const [previewNow, setPreviewNow] = useState(Date.now());
  const draftClientId = useRef<string | null>(null);
  const serverPreviewExpired = serverPreview !== null && Date.parse(serverPreview.expiresAt) <= previewNow;
  const serverPreviewBlocked = unconfirmedSubmission !== null
    || (Boolean(services.previewOrder) && (serverPreviewLoading || !serverPreview?.canSubmit || serverPreviewExpired));
  const bookUnavailable = positionsAvailable === false || ordersAvailable === false;
  const manualEntryDisabledReason = manualOrderEntryDisabledReason(manualOrderEntry)
    ?? (bookUnavailable ? "Current positions and open orders must be verified before submission." : null)
    ?? (services.previewOrder && !normalizedAccountScope ? "Select a fund account before submitting a Paper ticket." : null);
  const scopedTermsBlocker = paperIntentStorageKey &&
    (form.type !== "Market" || !Number.isSafeInteger(form.quantity) || sessionIntent !== "RegularOnly")
    ? "This paper book supports regular-session market orders in whole shares."
    : null;
  const setAcknowledged = useCallback((next: SetStateAction<boolean>) => {
    setEditor((current) => {
      const sameScope = current.scope === normalizedAccountScope;
      const previous = sameScope && current.acknowledged;
      return {
        scope: normalizedAccountScope,
        values: sameScope ? current.values : {},
        acknowledged: typeof next === "function" ? next(previous) : next
      };
    });
  }, [normalizedAccountScope]);

  useEffect(() => {
    setServerPreview(null); setServerPreviewError(null);
    if (bookUnavailable) setServerPreviewLoading(false);
    if (services.previewOrder || bookUnavailable) setAcknowledged(false);
    draftClientId.current = null;
  }, [form, fundAccountId, sessionIntent, services.previewOrder, bookUnavailable, setAcknowledged]);
  useEffect(() => {
    if (!open || bookUnavailable || pendingPaperIntent.current || !services.previewOrder || validateOrderTicketForm(form) || !normalizeFundAccountGuid(fundAccountId)) return;
    const controller = new AbortController();
    setServerPreviewLoading(true); setServerPreviewError(null);
    const timer = window.setTimeout(() => {
      draftClientId.current ??= `meridian-${crypto.randomUUID()}`;
      void services.previewOrder!({ ...buildOrderSubmitRequest(form, fundAccountId), sessionIntent, clientOrderId: draftClientId.current }, controller.signal)
        .then((result) => { if (!controller.signal.aborted) { setServerPreview(result); setAcknowledged(false); setPreviewNow(Date.now()); } })
        .catch((error: unknown) => { if (!controller.signal.aborted) { setServerPreview(null); setServerPreviewError(toErrorMessage(error, "Authoritative preview is unavailable.")); } })
        .finally(() => { if (!controller.signal.aborted) setServerPreviewLoading(false); });
    }, 250);
    return () => { controller.abort(); window.clearTimeout(timer); };
  }, [form, fundAccountId, open, services, sessionIntent, previewRevision, bookUnavailable, setAcknowledged]);
  useEffect(() => {
    if (!open || !services.previewOrder) return;
    const timer = window.setInterval(() => setPreviewNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [open, services.previewOrder]);

  const resetEditor = useCallback(() => {
    setEditor({ scope: normalizedAccountScope, values: {}, acknowledged: false });
  }, [normalizedAccountScope]);

  const state = useMemo(
    () => buildOrderTicketState({ form, open, phase, orderId, errorText, escalationId, riskWarnings, acknowledged }),
    [acknowledged, errorText, escalationId, form, open, orderId, phase, riskWarnings]
  );

  const preview = useMemo(
    () => buildOrderPreview({ form, positions, positionsAvailable, risk }),
    [form, positions, positionsAvailable, risk]
  );

  const openTicket = useCallback(() => {
    setOpen(true);
    if (phase === "reconciliation") return;
    setErrorText(null);
    if (phase !== "submitted") {
      return;
    }

    setPhase("idle");
    setOrderId(null);
  }, [phase]);

  const closeTicket = useCallback(() => {
    if (phase === "submitting") {
      return;
    }

    setOpen(false);
    if (phase === "reconciliation") return;
    setPhase("idle");
    setOrderId(null);
    setErrorText(null);
    resetEditor();
  }, [phase, resetEditor]);

  const toggleTicket = useCallback(() => {
    if (open) {
      closeTicket();
      return;
    }

    openTicket();
  }, [closeTicket, open, openTicket]);

  const updateField = useCallback((field: OrderTicketField, value: string) => {
    if (pendingPaperIntent.current) return;
    setForm((current) => updateOrderTicketForm(current, field, value));
    // Keep local editor text such as "188.0" while the existing model parses it as 188.
    // Rendering String(188) after that keystroke would make the next "5" become 1885.
    setEditor((current) => {
      const values = current.scope === normalizedAccountScope ? current.values : {};
      return {
        scope: normalizedAccountScope,
        values: field === "quantity" || field === "limitPrice"
          ? { ...values, [field]: value }
          : field === "symbol" || field === "type" ? {} : values,
        acknowledged: false
      };
    });
    setPhase((current) => current === "submitted" ? "idle" : current);
    setOrderId(null);
    setErrorText(null);
  }, [normalizedAccountScope]);

  const normalizeSymbol = useCallback(() => {
    if (pendingPaperIntent.current) return;
    setForm((current) => ({
      ...current,
      symbol: normalizeOrderSymbol(current.symbol)
    }));
  }, []);

  // The post-submit refresh must never rewrite the submission outcome. By the time it runs
  // the server has already accepted or durably parked the order, so a failed refresh is a
  // stale-screen problem, not a submission failure. Letting it fall into the submit catch
  // replaced "parked for governed approval — do not resubmit" with a generic error, and an
  // operator acting on that retries and creates a second independently releasable order.
  const refreshAfterSettledOutcome = useCallback(async () => {
    try {
      await onOrderAccepted?.();
    } catch {
      // Intentionally swallowed: the order's fate is already decided and displayed. The
      // surfaces this refreshes carry their own loading and error state.
    }
  }, [onOrderAccepted]);

  const currentSubmission = useRef<(() => Promise<void>) | null>(null);
  const submitOrderTicket = useCallback(async function submit() {
    if (currentSubmission.current !== submit || phase === "submitting" || submittingRef.current || unconfirmedSubmissionRef.current || manualEntryDisabledReason) {
      return;
    }

    const pending = pendingPaperIntent.current;
    const validationError = pending ? null : scopedTermsBlocker ?? validateOrderTicketForm(form);
    if (validationError) {
      setPhase("error");
      setOrderId(null);
      setErrorText(validationError);
      return;
    }

    if (!pending && !acknowledged) {
      setPhase("error");
      setOrderId(null);
      setErrorText("Review the order preview and acknowledge before submitting.");
      return;
    }

    const draft = buildOrderSubmitRequest(form, fundAccountId);
    const clientOrderId = services.previewOrder ? draftClientId.current : null;
    const submission = clientOrderId && draft.fundAccountId ? { account: draft.fundAccountId, id: clientOrderId } : null;
    if (!pending && services.previewOrder && (!submission || serverPreviewBlocked || !serverPreview || Date.parse(serverPreview.expiresAt) <= Date.now())) {
      setErrorText("Run checks again and review the authoritative order checks before submitting.");
      setAcknowledged(false);
      return;
    }
    submittingRef.current = true;
    setPhase("submitting");
    setOrderId(null);
    setEscalationId(null);
    setRiskWarnings([]);
    setErrorText(null);

    const request = pending ?? (submission ? { ...draft, sessionIntent, clientOrderId: submission.id } : draft);
    let refusal: string;
    let submitted = false;
    try {
      if (!pending && paperIntentStorageKey) {
        request.intentId = crypto.randomUUID();
        window.sessionStorage.setItem(paperIntentStorageKey, JSON.stringify(request));
        pendingPaperIntent.current = request;
      }
      // The read boundary can unmount this ticket before the response arrives.
      // Scoped intents have their own durable recovery path.
      if (submission && !request.intentId && recovery) recovery.pending.set(recovery.scopeKey, submission);
      submitted = true;
      const result = await services.submitOrder(request);
      if (typeof result?.success !== "boolean") {
        throw new Error("Meridian did not confirm the order submission outcome.");
      }
      if (result.requiresOrderReconciliation) {
        throw new Error(result.errorMessage ?? "Order submission requires reconciliation.");
      }
      if (recovery && recovery.pending.get(recovery.scopeKey) === submission) recovery.pending.delete(recovery.scopeKey);
      if (request.intentId) {
        const resolved = result.intentStatus === "Retained" || (!pending && result.intentStatus === "Blocked");
        if (!resolved) {
          setPhase("reconciliation");
          setOrderId(result.orderId);
          setErrorText(result.errorMessage ?? unresolvedPaperIntentMessage);
          await refreshAfterSettledOutcome();
          return;
        }
        clearPendingPaperIntent(paperIntentStorageKey);
        pendingPaperIntent.current = null;
      }
      if (result.success) {
        setPhase("submitted");
        setOrderId(result.orderId);
        setEscalationId(null);
        // Non-blocking warnings the rails raised while approving describe exposure the
        // operator now holds. An unqualified success banner would drop them.
        setRiskWarnings(result.riskWarnings ?? []);
        setErrorText(null);
        setOpen(false);
        resetEditor();
        setForm(emptyOrderTicketForm);
        await refreshAfterSettledOutcome();
        return;
      }

      if (result.requiresApproval) {
        // Parked for governed approval: nothing routed, but a live queue entry can still
        // execute this order. Treating it as a submission failure would tell the operator
        // the opposite of what happened.
        setPhase("parked");
        setOrderId(result.orderId);
        setEscalationId(result.escalationId ?? null);
        setRiskWarnings(result.riskWarnings ?? []);
        setErrorText(null);
        setOpen(false);
        resetEditor();
        setForm(emptyOrderTicketForm);
        await refreshAfterSettledOutcome();
        return;
      }

      refusal = formatAuthorityRefusal(result.authorityDecision) ?? result.errorMessage ?? result.reason ?? "Order failed.";
    } catch (err) {
      if (pendingPaperIntent.current) {
        setPhase("reconciliation");
        setErrorText(unresolvedPaperIntentMessage);
        return;
      }
      const confirmedRefusal = workstationApi.readOrderSubmissionRefusal(err);
      if (submitted && submission && confirmedRefusal === null) {
        unconfirmedSubmissionRef.current = submission;
        setUnconfirmedSubmission(submission);
        setPhase("error");
        setErrorText(`Submission outcome is unconfirmed for ${submission.id}. Inspect the journal and use Run checks again before another submission.`);
        return;
      }
      if (recovery && recovery.pending.get(recovery.scopeKey) === submission) recovery.pending.delete(recovery.scopeKey);
      refusal = !submitted && paperIntentStorageKey ? "The browser could not save the paper intent. Enable session storage to submit it."
        : confirmedRefusal ?? toErrorMessage(err, "Order submission failed.");
    } finally {
      submittingRef.current = false;
    }

    if (submission && draftClientId.current === submission.id) {
      // Retire the refused identity so its journal evidence cannot settle a later attempt.
      draftClientId.current = null;
      setServerPreview(null);
      setAcknowledged(false);
      setPreviewRevision((value) => value + 1);
    }
    setPhase("error");
    setErrorText(refusal);
  }, [acknowledged, form, fundAccountId, manualEntryDisabledReason, paperIntentStorageKey, recovery, refreshAfterSettledOutcome, phase, resetEditor, scopedTermsBlocker, services, serverPreviewBlocked, serverPreview, sessionIntent, setAcknowledged]);

  // A delayed handler from the previous account or a revoked review must not send a ticket.
  useLayoutEffect(() => {
    currentSubmission.current = submitOrderTicket;
    return () => { currentSubmission.current = null; };
  }, [submitOrderTicket]);

  return {
    ...state,
    controls: {
      ...state.controls,
      quantity: { ...state.controls.quantity, value: editorValues.quantity ?? state.controls.quantity.value },
      limitPrice: state.controls.limitPrice
        ? { ...state.controls.limitPrice, value: editorValues.limitPrice ?? state.controls.limitPrice.value }
        : null
    },
    preview,
    ticketAccountId: normalizedAccountScope,
    serverPreview, serverPreviewError: unconfirmedSubmission ? `Submission ${unconfirmedSubmission.id} is unconfirmed. Run checks again to inspect its retained outcome; do not resubmit.` : serverPreviewError,
    serverPreviewLoading, serverPreviewExpired, sessionIntent,
    setSessionIntent,
    refreshServerPreview: () => {
      const submission = unconfirmedSubmissionRef.current;
      if (!submission) { setPreviewRevision((value) => value + 1); return; }
      void getJournalOrder(submission.account, submission.id).then((order) => {
        if (unconfirmedSubmissionRef.current !== submission || order.orderId !== submission.id
          || !["Filled", "Cancelled", "Rejected", "Expired"].includes(order.status)) return;
        if (recovery && recovery.pending.get(recovery.scopeKey) === submission) recovery.pending.delete(recovery.scopeKey);
        unconfirmedSubmissionRef.current = null;
        setUnconfirmedSubmission(null); setForm(emptyOrderTicketForm); setAcknowledged(false);
        setOrderId(order.orderId); setPhase(order.status === "Filled" ? "submitted" : "error");
        setErrorText(`Retained outcome for ${order.orderId}: ${order.status}. Review its journal before creating a new order.`);
        void refreshAfterSettledOutcome();
      }).catch(() => { /* Absence is not proof that nothing reached the broker. */ });
    },
    canSubmit: manualEntryDisabledReason === null && (phase === "reconciliation" ||
      (state.canSubmit && !serverPreviewBlocked && scopedTermsBlocker === null)),
    // The manual-entry verdict comes first: on a live routing path no check the operator can run
    // makes a manual order routable.
    submitDisabledReason: manualEntryDisabledReason ?? (phase === "reconciliation" ? null : scopedTermsBlocker
      ?? (serverPreviewBlocked ? "Current authoritative order checks are required." : state.submitDisabledReason)),
    manualEntryDisabledReason,
    openTicket,
    closeTicket,
    toggleTicket,
    updateField,
    normalizeSymbol,
    setAcknowledged,
    submitOrder: submitOrderTicket
  };
}

export type OrderPreviewLevel = "info" | "warning" | "danger";
export type OrderPreviewPriceSource = "limit" | "stop" | "mark" | "average" | "none";
export type OrderPreviewEffect =
  | "open-long"
  | "open-short"
  | "add-long"
  | "add-short"
  | "reduce-long"
  | "reduce-short"
  | "close-long"
  | "close-short"
  | "flip-to-short"
  | "flip-to-long";

export interface OrderPreviewWarning {
  id: string;
  level: OrderPreviewLevel;
  message: string;
}

export interface OrderPreviewExistingPosition {
  symbol: string;
  side: TradingPosition["side"];
  signedQuantity: number;
  averagePrice: number | null;
  markPrice: number | null;
}

export interface OrderPreview {
  available: boolean;
  symbol: string;
  side: OrderSubmitRequest["side"];
  type: OrderSubmitRequest["type"];
  quantity: number;
  referencePrice: number | null;
  referencePriceLabel: string;
  priceSource: OrderPreviewPriceSource;
  priceSourceLabel: string;
  notional: number | null;
  notionalLabel: string;
  existing: OrderPreviewExistingPosition | null;
  effect: OrderPreviewEffect | null;
  effectLabel: string;
  effectDetail: string;
  resultingSignedQuantity: number | null;
  resultingPositionLabel: string;
  warnings: OrderPreviewWarning[];
  riskNote: string | null;
  summaryLine: string;
  ariaSummary: string;
}

export interface BuildOrderPreviewOptions extends TradingPositionSource {
  form: OrderSubmitRequest;
  risk: TradingRiskState | null;
}

export function buildOrderPreview(options: BuildOrderPreviewOptions): OrderPreview {
  const { form, risk } = options;
  const positions = readTradingPositions(options);
  const symbol = normalizeOrderSymbol(form.symbol);
  const quantity = Number.isFinite(form.quantity) && form.quantity > 0 ? form.quantity : 0;
  if (!positions) {
    const detail = "Position impact is unavailable because the position book could not be verified.";
    return {
      available: false, symbol, side: form.side, type: form.type, quantity,
      referencePrice: null, referencePriceLabel: VALUE_STATE_LABELS.unavailable,
      priceSource: "none", priceSourceLabel: describePriceSourceLabel("none"),
      notional: null, notionalLabel: VALUE_STATE_LABELS.unavailable,
      existing: null, effect: null, effectLabel: "Position impact unavailable", effectDetail: detail,
      resultingSignedQuantity: null, resultingPositionLabel: VALUE_STATE_LABELS.unavailable,
      warnings: [], riskNote: risk?.state === "Constrained" || risk?.state === "Observe" ? risk.summary : null,
      summaryLine: detail, ariaSummary: detail
    };
  }
  const existing = symbol ? findExistingPosition(positions, symbol) : null;
  const referencePriceInfo = pickReferencePrice(form, existing);
  const referencePrice = referencePriceInfo.price;
  const priceSource = referencePriceInfo.source;
  const notional = referencePrice !== null && quantity > 0 ? referencePrice * quantity : null;
  const available = symbol.length > 0 && quantity > 0;

  const signedDelta = form.side === "Buy" ? quantity : -quantity;
  const existingSigned = existing?.signedQuantity ?? 0;
  const resultingSignedQuantity = available ? existingSigned + signedDelta : existingSigned;
  const effect = available ? deriveOrderEffect(existingSigned, signedDelta) : null;
  const effectLabel = effect ? describeOrderEffectLabel(effect) : "Awaiting symbol and quantity";
  const effectDetail = available
    ? describeOrderEffectDetail(effect, existingSigned, signedDelta, resultingSignedQuantity, symbol)
    : "Enter a symbol and quantity to preview the position impact.";

  const warnings = available
    ? collectOrderPreviewWarnings({ form, quantity, referencePrice, priceSource, existing, effect, risk })
    : [];

  const riskNote = buildOrderPreviewRiskNote(risk);
  const referencePriceLabel = referencePrice === null ? VALUE_STATE_LABELS.unavailable : formatPrice(referencePrice);
  const notionalLabel = notional === null ? VALUE_STATE_LABELS.unavailable : formatMoneyValue(notional, { context: "trading", decimals: 2 });
  const resultingPositionLabel = available
    ? describeResultingPosition(resultingSignedQuantity, symbol)
    : VALUE_STATE_LABELS.unavailable;
  const summaryLine = available
    ? buildOrderPreviewSummary({ symbol, side: form.side, type: form.type, quantity, referencePrice, priceSource })
    : "Order preview will appear once a symbol and quantity are entered.";
  const ariaSummary = available
    ? `${summaryLine}. ${effectLabel}.${warnings.length > 0 ? ` ${warnings.length} warning${warnings.length === 1 ? "" : "s"}.` : ""}`
    : summaryLine;

  return {
    available,
    symbol,
    side: form.side,
    type: form.type,
    quantity,
    referencePrice,
    referencePriceLabel,
    priceSource,
    priceSourceLabel: describePriceSourceLabel(priceSource),
    notional,
    notionalLabel,
    existing,
    effect,
    effectLabel,
    effectDetail,
    resultingSignedQuantity,
    resultingPositionLabel,
    warnings,
    riskNote,
    summaryLine,
    ariaSummary
  };
}

function findExistingPosition(positions: TradingPosition[], symbol: string): OrderPreviewExistingPosition | null {
  const match = positions.find((position) => normalizeOrderSymbol(position.symbol) === symbol);
  if (!match) {
    return null;
  }

  const magnitude = parseLooseNumber(match.quantity) ?? 0;
  const signedQuantity = match.side === "Short" ? -magnitude : magnitude;
  return {
    symbol: match.symbol,
    side: match.side,
    signedQuantity,
    averagePrice: parseLooseNumber(match.averagePrice),
    markPrice: parseLooseNumber(match.markPrice)
  };
}

function pickReferencePrice(
  form: OrderSubmitRequest,
  existing: OrderPreviewExistingPosition | null
): { price: number | null; source: OrderPreviewPriceSource } {
  if (form.type === "Limit" && form.limitPrice && form.limitPrice > 0) {
    return { price: form.limitPrice, source: "limit" };
  }

  if (form.type === "Stop" && form.limitPrice && form.limitPrice > 0) {
    return { price: form.limitPrice, source: "stop" };
  }

  if (existing?.markPrice && existing.markPrice > 0) {
    return { price: existing.markPrice, source: "mark" };
  }

  if (existing?.averagePrice && existing.averagePrice > 0) {
    return { price: existing.averagePrice, source: "average" };
  }

  return { price: null, source: "none" };
}

function deriveOrderEffect(existingSigned: number, delta: number): OrderPreviewEffect {
  if (existingSigned === 0) {
    return delta > 0 ? "open-long" : "open-short";
  }

  const target = existingSigned + delta;
  if (target === 0) {
    return existingSigned > 0 ? "close-long" : "close-short";
  }

  const sameSign = (existingSigned > 0 && target > 0) || (existingSigned < 0 && target < 0);
  if (sameSign) {
    const grew = Math.abs(target) > Math.abs(existingSigned);
    if (existingSigned > 0) {
      return grew ? "add-long" : "reduce-long";
    }
    return grew ? "add-short" : "reduce-short";
  }

  return existingSigned > 0 ? "flip-to-short" : "flip-to-long";
}

function describeOrderEffectLabel(effect: OrderPreviewEffect): string {
  switch (effect) {
    case "open-long":
      return "Opens new long position";
    case "open-short":
      return "Opens new short position";
    case "add-long":
      return "Adds to existing long position";
    case "add-short":
      return "Adds to existing short position";
    case "reduce-long":
      return "Reduces existing long position";
    case "reduce-short":
      return "Reduces existing short position";
    case "close-long":
      return "Closes existing long position";
    case "close-short":
      return "Closes existing short position";
    case "flip-to-short":
      return "Flips long position to short";
    case "flip-to-long":
      return "Flips short position to long";
  }
}

function describeOrderEffectDetail(
  effect: OrderPreviewEffect | null,
  existingSigned: number,
  delta: number,
  resultingSigned: number,
  symbol: string
): string {
  if (!effect) {
    return "";
  }

  const before = describePositionLine(existingSigned, symbol);
  const after = describePositionLine(resultingSigned, symbol);
  const deltaLabel = `${delta > 0 ? "+" : ""}${formatQuantity(delta)} units`;
  return `${before} → ${after} (${deltaLabel}).`;
}

function describePositionLine(signedQuantity: number, symbol: string): string {
  if (signedQuantity === 0) {
    return `flat ${symbol}`;
  }
  const direction = signedQuantity > 0 ? "long" : "short";
  return `${formatQuantity(Math.abs(signedQuantity))} ${symbol} ${direction}`;
}

function describeResultingPosition(signedQuantity: number, symbol: string): string {
  if (signedQuantity === 0) {
    return `Flat ${symbol}`;
  }
  const direction = signedQuantity > 0 ? "Long" : "Short";
  return `${direction} ${formatQuantity(Math.abs(signedQuantity))} ${symbol}`;
}

function describePriceSourceLabel(source: OrderPreviewPriceSource): string {
  switch (source) {
    case "limit":
      return "Limit price";
    case "stop":
      return "Stop trigger";
    case "mark":
      return "Last mark";
    case "average":
      return "Position avg";
    case "none":
      return "No reference price";
  }
}

function collectOrderPreviewWarnings({
  form,
  quantity,
  referencePrice,
  priceSource,
  existing,
  effect,
  risk
}: {
  form: OrderSubmitRequest;
  quantity: number;
  referencePrice: number | null;
  priceSource: OrderPreviewPriceSource;
  existing: OrderPreviewExistingPosition | null;
  effect: OrderPreviewEffect | null;
  risk: TradingRiskState | null;
}): OrderPreviewWarning[] {
  const warnings: OrderPreviewWarning[] = [];

  if (form.type === "Market" && referencePrice === null) {
    warnings.push({
      id: "no-reference-price",
      level: "warning",
      message: "No mark or limit price available — notional cannot be estimated before fills."
    });
  }

  if (priceSource === "average" && form.type === "Market") {
    warnings.push({
      id: "stale-reference-price",
      level: "info",
      message: "Reference price is the position average; live mark is not available."
    });
  }

  if (effect && effect.startsWith("flip-")) {
    const existingMagnitude = existing ? Math.abs(existing.signedQuantity) : 0;
    const overshoot = quantity - existingMagnitude;
    warnings.push({
      id: "position-flip",
      level: "danger",
      message: existingMagnitude > 0
        ? `Quantity exceeds open position by ${formatQuantity(overshoot)} — this order will reverse the position.`
        : "Order will open a new opposite-side position."
    });
  }

  if (effect === "open-short" || effect === "add-short") {
    warnings.push({
      id: "short-exposure",
      level: "info",
      message: "Order increases short exposure — confirm the strategy permits short selling."
    });
  }

  if (risk?.state === "Constrained") {
    warnings.push({
      id: "risk-constrained",
      level: "danger",
      message: `Risk state is Constrained: ${risk.summary || "guardrails are blocking new exposure"}.`
    });
  } else if (risk?.state === "Observe") {
    warnings.push({
      id: "risk-observe",
      level: "warning",
      message: `Risk state is Observe: ${risk.summary || "review guardrails before submitting"}.`
    });
  }

  return warnings;
}

function buildOrderPreviewRiskNote(risk: TradingRiskState | null): string | null {
  if (!risk) {
    return null;
  }
  const buyingPower = risk.buyingPowerUsed ? `Buying power used ${risk.buyingPowerUsed}` : null;
  const state = `Risk ${risk.state}`;
  return [state, buyingPower].filter(Boolean).join(" • ");
}

function buildOrderPreviewSummary({
  symbol,
  side,
  type,
  quantity,
  referencePrice,
  priceSource
}: {
  symbol: string;
  side: OrderSubmitRequest["side"];
  type: OrderSubmitRequest["type"];
  quantity: number;
  referencePrice: number | null;
  priceSource: OrderPreviewPriceSource;
}): string {
  const qtyText = formatQuantity(quantity);
  const priceText = referencePrice !== null
    ? ` ≈ ${formatMoneyValue(referencePrice * quantity, { context: "trading", decimals: 2 })} @ ${formatPrice(referencePrice)}${priceSource === "limit" || priceSource === "stop" ? "" : " (" + describePriceSourceLabel(priceSource).toLowerCase() + ")"}`
    : "";
  return `${side} ${qtyText} ${symbol} ${type.toLowerCase()}${priceText}`;
}

function parseLooseNumber(value: string | null | undefined): number | null {
  if (value === null || value === undefined) {
    return null;
  }
  const stripped = String(value).replace(/[\s,$%]/g, "");
  if (isUnavailableLabel(stripped) || stripped === "-") {
    return null;
  }
  const parsed = Number(stripped);
  return Number.isFinite(parsed) ? parsed : null;
}

function formatPrice(value: number): string {
  return formatQuantityValue(value, { minDecimals: 2, maxDecimals: 2 });
}

function formatQuantity(value: number): string {
  if (!Number.isFinite(value)) {
    return "0";
  }
  return formatQuantityValue(Math.abs(value), { maxDecimals: 4 });
}

export type PromotionGatePhase = "idle" | "evaluating" | "approving" | "rejecting";
export type PromotionOutcomeLevel = "success" | "warning" | "danger";

export interface PromotionOutcome {
  level: PromotionOutcomeLevel;
  message: string;
}

export interface PromotionGateCommandState {
  label: string;
  ariaLabel: string;
  disabled: boolean;
  disabledReason: string | null;
  busy: boolean;
  busyLabel: string | null;
}

export interface PromotionGateFieldState {
  field: PromotionGateField;
  id: string;
  label: string;
  ariaLabel: string;
  placeholder: string;
  describedBy: string | null;
  helpText: string | null;
  helpId: string | null;
  required: boolean;
}

export interface PromotionEvaluationMetricRow {
  id: string;
  label: string;
  value: string;
}

export interface PromotionEvaluationWarningRow {
  id: string;
  text: string;
}

export interface PromotionEvaluationPanelState {
  ariaLabel: string;
  role: "status" | "alert";
  ariaLive: "polite" | "assertive";
  tone: "success" | "warning" | "danger";
  title: string;
  eligibleLabel: string;
  eligibleTone: "success" | "warning";
  metrics: PromotionEvaluationMetricRow[];
  reason: string | null;
  warnings: PromotionEvaluationWarningRow[];
  blockingReasons: PromotionEvaluationWarningRow[];
  blockingListLabel: string | null;
}

export interface PromotionGateServices {
  evaluatePromotion: (runId: string) => Promise<PromotionEvaluationResult>;
  approvePromotion: (request: ApprovePromotionRequest) => Promise<PromotionDecisionResult>;
  rejectPromotion: (request: RejectPromotionRequest) => Promise<PromotionDecisionResult>;
  getPromotionHistory: () => Promise<PromotionRecord[]>;
  revokeLiveAuthorization?: typeof workstationApi.revokeLiveAuthorization;
}

export interface PromotionGateState {
  form: PromotionGateForm;
  trimmedForm: PromotionGateForm;
  evaluation: PromotionEvaluationResult | null;
  history: PromotionRecord[];
  busy: boolean;
  phase: PromotionGatePhase;
  errorText: string | null;
  outcome: PromotionOutcome | null;
  canEvaluate: boolean;
  canPromote: boolean;
  canReject: boolean;
  evaluateButtonLabel: string;
  promoteButtonLabel: string;
  rejectButtonLabel: string;
  evaluateCommand: PromotionGateCommandState;
  promoteCommand: PromotionGateCommandState;
  rejectCommand: PromotionGateCommandState;
  fields: Record<PromotionGateField, PromotionGateFieldState>;
  nextActionText: string;
  approvalRequirementText: string;
  rejectionRequirementText: string;
  historyEmptyText: string;
  statusAnnouncement: string;
  approvalChecklist: PromotionApprovalChecklistItem[];
  evaluationPanel: PromotionEvaluationPanelState | null;
  historyRows: PromotionHistoryRow[];
}

export interface BuildPromotionGateStateOptions {
  form: PromotionGateForm;
  busy: boolean;
  phase: PromotionGatePhase;
  errorText: string | null;
  outcome: PromotionOutcome | null;
  evaluation: PromotionEvaluationResult | null;
  history: PromotionRecord[];
}

const defaultPromotionServices: PromotionGateServices = {
  evaluatePromotion: (runId) => workstationApi.evaluatePromotion(runId),
  approvePromotion: (request) => workstationApi.approvePromotion(request),
  rejectPromotion: (request) => workstationApi.rejectPromotion(request),
  getPromotionHistory: () => workstationApi.getPromotionHistory(),
  revokeLiveAuthorization: (id, reason) => workstationApi.revokeLiveAuthorization(id, reason)
};

export function usePromotionGateViewModel(
  services: PromotionGateServices = defaultPromotionServices
) {
  const [form, setForm] = useState<PromotionGateForm>(emptyPromotionGateForm);
  const [evaluation, setEvaluation] = useState<PromotionEvaluationResult | null>(null);
  const [history, setHistory] = useState<PromotionRecord[]>([]);
  const [errorText, setErrorText] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [phase, setPhase] = useState<PromotionGatePhase>("idle");
  const [outcome, setOutcome] = useState<PromotionOutcome | null>(null);
  const commandRevisionRef = useRef(0);
  const mountedRef = useRef(true);

  const nextCommandRevision = useCallback(() => {
    commandRevisionRef.current += 1;
    return commandRevisionRef.current;
  }, []);

  const isCurrentCommandRevision = useCallback((revision: number) => (
    mountedRef.current && commandRevisionRef.current === revision
  ), []);

  useEffect(() => {
    let cancelled = false;

    services.getPromotionHistory()
      .then((rows) => {
        if (!cancelled) {
          setHistory(rows);
        }
      })
      .catch(() => {
        if (!cancelled) {
          setHistory([]);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [services]);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      commandRevisionRef.current += 1;
    };
  }, []);

  const state = useMemo(
    () => buildPromotionGateState({ form, busy, phase, errorText, outcome, evaluation, history }),
    [busy, errorText, evaluation, form, history, outcome, phase]
  );

  const refreshHistory = useCallback(async (commandRevision?: number) => {
    const rows = await services.getPromotionHistory();
    if (commandRevision === undefined || isCurrentCommandRevision(commandRevision)) {
      setHistory(rows);
    }
  }, [isCurrentCommandRevision, services]);

  const updateField = useCallback((field: PromotionGateField | import("./trading-screen.promotion-evidence").LiveAuthorizationField, value: string) => {
    commandRevisionRef.current += 1;
    setForm((current) => ({ ...current, [field]: value }));
    setErrorText(null);
    setOutcome(null);
    setBusy(false);
    setPhase("idle");

    if (field === "runId") {
      setEvaluation(null);
      setForm((current) => ({ ...current, approvalChecklist: [], liveSymbols: "", liveNotional: "", liveExpiry: "" }));
    }
  }, []);

  const evaluateGateChecks = useCallback(async () => {
    const runId = form.runId.trim();
    if (!runId) {
      setErrorText("Run id is required before evaluating gate checks.");
      return;
    }

    const commandRevision = nextCommandRevision();
    setBusy(true);
    setPhase("evaluating");
    setErrorText(null);
    setOutcome(null);

    try {
      const result = await services.evaluatePromotion(runId);
      if (!isCurrentCommandRevision(commandRevision)) {
        return;
      }

      if (!isPromotionEvaluationForRun(result, runId)) {
        setEvaluation(null);
        setErrorText(`Promotion evaluation returned results for ${result.runId || "another run"} while ${runId} is selected. Evaluate the selected run again.`);
        return;
      }

      setEvaluation(result);
      setForm((current) => ({
        ...current,
        approvalChecklist: []
      }));
    } catch (err) {
      if (isCurrentCommandRevision(commandRevision)) {
        setErrorText(toErrorMessage(err, "Evaluation failed."));
      }
    } finally {
      if (isCurrentCommandRevision(commandRevision)) {
        setBusy(false);
        setPhase("idle");
      }
    }
  }, [form.runId, isCurrentCommandRevision, nextCommandRevision, services]);

  const promoteToPaper = useCallback(async () => {
    const validationError = validatePromotionApproval(form, evaluation);
    if (validationError) {
      setErrorText(validationError);
      setOutcome(null);
      return;
    }

    const commandRevision = nextCommandRevision();
    setBusy(true);
    setPhase("approving");
    setErrorText(null);
    setOutcome(null);

    try {
      const result = await services.approvePromotion(buildPromotionApprovalRequest(form, evaluation));
      if (!isCurrentCommandRevision(commandRevision)) {
        return;
      }

      setOutcome(buildApprovalOutcome(result));
      await refreshHistory(commandRevision);
    } catch (err) {
      if (isCurrentCommandRevision(commandRevision)) {
        setErrorText(toErrorMessage(err, "Promotion approval failed."));
      }
    } finally {
      if (isCurrentCommandRevision(commandRevision)) {
        setBusy(false);
        setPhase("idle");
      }
    }
  }, [evaluation, form, isCurrentCommandRevision, nextCommandRevision, refreshHistory, services]);

  const rejectPromotionDecision = useCallback(async () => {
    const validationError = validatePromotionRejection(form);
    if (validationError) {
      setErrorText(validationError);
      setOutcome(null);
      return;
    }

    const commandRevision = nextCommandRevision();
    setBusy(true);
    setPhase("rejecting");
    setErrorText(null);
    setOutcome(null);

    try {
      const result = await services.rejectPromotion(buildPromotionRejectionRequest(form));
      if (!isCurrentCommandRevision(commandRevision)) {
        return;
      }

      setOutcome(buildRejectionOutcome(result));
      await refreshHistory(commandRevision);

      if (result.success && isCurrentCommandRevision(commandRevision)) {
        setForm((current) => ({ ...current, rejectionReason: "" }));
      }
    } catch (err) {
      if (isCurrentCommandRevision(commandRevision)) {
        setErrorText(toErrorMessage(err, "Promotion rejection failed."));
      }
    } finally {
      if (isCurrentCommandRevision(commandRevision)) {
        setBusy(false);
        setPhase("idle");
      }
    }
  }, [form, isCurrentCommandRevision, nextCommandRevision, refreshHistory, services]);

  const revokeLiveAuthorization = useCallback(async (id: string, reason: string) => {
    if (!services.revokeLiveAuthorization) throw new Error("Live authorization revocation is unavailable.");
    const receipt = await services.revokeLiveAuthorization(id, reason);
    setHistory((rows) => rows.map((row) => row.promotionId === receipt.authorizationId
      ? { ...row, liveAuthorizationStatus: { state: "Revoked", reason: receipt.reason } }
      : row));
    setOutcome({ level: "success", message: `Live authorization revoked by ${receipt.actor}.` });
  }, [services]);

  return {
    ...state,
    updateField,
    evaluateGateChecks,
    promoteToPaper,
    rejectPromotion: rejectPromotionDecision,
    revokeLiveAuthorization
  };
}

export function buildPromotionGateState({
  form,
  busy,
  phase,
  errorText,
  outcome,
  evaluation,
  history
}: BuildPromotionGateStateOptions): PromotionGateState {
  const trimmedForm = trimPromotionGateForm(form);
  const effectiveEvaluation = selectPromotionEvaluationForRun(evaluation, trimmedForm.runId);
  const canEvaluate = !busy && Boolean(trimmedForm.runId);
  const canPromote = !busy && validatePromotionApproval(trimmedForm, effectiveEvaluation) === null;
  const canReject = !busy && validatePromotionRejection(trimmedForm) === null;
  const evaluationPanel = buildPromotionEvaluationPanel(effectiveEvaluation);
  const approvalRequirementText = buildApprovalRequirementText(trimmedForm, effectiveEvaluation);
  const rejectionRequirementText = buildRejectionRequirementText(trimmedForm);
  const evaluateButtonLabel = phase === "evaluating" ? "Evaluating..." : "Evaluate gate checks";
  const promoteButtonLabel = phase === "approving" ? "Promoting..." : "Confirm promote";
  const rejectButtonLabel = phase === "rejecting" ? "Rejecting..." : "Reject promotion";

  return {
    form,
    trimmedForm,
    evaluation: effectiveEvaluation,
    history,
    busy,
    phase,
    errorText,
    outcome,
    canEvaluate,
    canPromote,
    canReject,
    evaluateButtonLabel,
    promoteButtonLabel,
    rejectButtonLabel,
    evaluateCommand: {
      label: evaluateButtonLabel,
      ariaLabel: phase === "evaluating" ? "Evaluating gate checks" : "Evaluate gate checks",
      disabled: !canEvaluate,
      disabledReason: buildEvaluateDisabledReason(trimmedForm, busy, phase),
      busy: phase === "evaluating",
      busyLabel: "Evaluating..."
    },
    promoteCommand: {
      label: promoteButtonLabel,
      ariaLabel: phase === "approving" ? "Writing promotion decision" : "Confirm promote",
      disabled: !canPromote,
      disabledReason: canPromote ? null : validatePromotionApproval(trimmedForm, effectiveEvaluation),
      busy: phase === "approving",
      busyLabel: "Promoting..."
    },
    rejectCommand: {
      label: rejectButtonLabel,
      ariaLabel: phase === "rejecting" ? "Writing promotion rejection" : "Reject promotion",
      disabled: !canReject,
      disabledReason: canReject ? null : validatePromotionRejection(trimmedForm),
      busy: phase === "rejecting",
      busyLabel: "Rejecting..."
    },
    fields: buildPromotionGateFields(),
    nextActionText: buildNextActionText({ trimmedForm, evaluation: effectiveEvaluation, busy, phase }),
    approvalRequirementText,
    rejectionRequirementText,
    historyEmptyText: "No promotion decisions recorded.",
    statusAnnouncement: buildPromotionStatusAnnouncement({ phase, errorText, outcome, evaluation: effectiveEvaluation, history }),
    approvalChecklist: buildPromotionApprovalChecklist(effectiveEvaluation, trimmedForm.evidenceReferences),
    evaluationPanel,
    historyRows: buildPromotionHistoryRows(history)
  };
}

function buildSessionReplayStatusPanel({
  files,
  selectedFilePath,
  selectedFileName,
  replayStatus,
  loadingFiles,
  activeCommand,
  activeErrorText
}: {
  files: ReplayFileRecord[];
  selectedFilePath: string;
  selectedFileName: string | null;
  replayStatus: ReplayStatus | null;
  loadingFiles: boolean;
  activeCommand: SessionReplayCommandKind | null;
  activeErrorText: string | null;
}): SessionReplayStatusPanel {
  if (activeErrorText) {
    return {
      role: "alert",
      ariaLive: "assertive",
      ariaLabel: `Session replay error: ${activeErrorText}`,
      tone: "danger",
      title: "Replay blocked",
      detail: activeErrorText
    };
  }

  if (activeCommand) {
    return {
      role: "status",
      ariaLive: "polite",
      ariaLabel: formatSessionReplayCommandAnnouncement(activeCommand),
      tone: "warning",
      title: "Replay command running",
      detail: formatSessionReplayCommandAnnouncement(activeCommand)
    };
  }

  if (replayStatus) {
    return {
      role: "status",
      ariaLive: "polite",
      ariaLabel: `Replay ${replayStatus.status} for ${replayStatus.sessionId}`,
      tone: "success",
      title: `Replay ${replayStatus.status}`,
      detail: `Processed ${replayStatus.eventsProcessed}/${replayStatus.totalEvents} events at ${replayStatus.progressPercent}%.`
    };
  }

  if (loadingFiles) {
    return {
      role: "status",
      ariaLive: "polite",
      ariaLabel: "Loading replay files",
      tone: "warning",
      title: "Loading replay files",
      detail: "Fetching available JSONL replay files."
    };
  }

  if (files.length === 0) {
    return {
      role: "status",
      ariaLive: "polite",
      ariaLabel: "No replay files available",
      tone: "default",
      title: "No replay files available",
      detail: "Generate or import replay evidence before starting session replay."
    };
  }

  return {
    role: "status",
    ariaLive: "polite",
    ariaLabel: `Ready to replay ${selectedFileName ?? "selected file"}`,
    tone: selectedFilePath.trim().length > 0 ? "success" : "default",
    title: selectedFilePath.trim().length > 0 ? "Replay file selected" : "Select replay file",
    detail: selectedFilePath.trim().length > 0
      ? `Ready to replay ${selectedFileName ?? "selected file"}.`
      : "Select a replay file to enable replay controls."
  };
}

function buildPromotionGateFields(): Record<PromotionGateField, PromotionGateFieldState> {
  return {
    runId: {
      field: "runId",
      id: "promotion-run-id",
      label: "Run id",
      ariaLabel: "Run id",
      placeholder: "backtest run id",
      describedBy: "promotion-run-help promotion-action-state",
      helpText: "Evaluate this run before writing a promotion decision.",
      helpId: "promotion-run-help",
      required: false
    },
    approvedBy: {
      field: "approvedBy",
      id: "promotion-operator-id",
      label: "Operator id",
      ariaLabel: "Operator id",
      placeholder: "operator id",
      describedBy: "promotion-action-state",
      helpText: null,
      helpId: null,
      required: true
    },
    approvalReason: {
      field: "approvalReason",
      id: "promotion-approval-reason",
      label: "Approval reason",
      ariaLabel: "Approval reason",
      placeholder: "why this promotion is approved",
      describedBy: "promotion-action-state",
      helpText: null,
      helpId: null,
      required: true
    },
    rejectionReason: {
      field: "rejectionReason",
      id: "promotion-rejection-reason",
      label: "Rejection reason",
      ariaLabel: "Rejection reason",
      placeholder: "why this promotion is rejected",
      describedBy: "promotion-action-state",
      helpText: null,
      helpId: null,
      required: false
    },
    reviewNotes: {
      field: "reviewNotes",
      id: "promotion-review-notes",
      label: "Review notes",
      ariaLabel: "Review notes",
      placeholder: "optional review notes",
      describedBy: null,
      helpText: null,
      helpId: null,
      required: false
    },
    manualOverrideId: {
      field: "manualOverrideId",
      id: "promotion-manual-override",
      label: "Manual override id",
      ariaLabel: "Manual override id",
      placeholder: "optional manual override id",
      describedBy: null,
      helpText: null,
      helpId: null,
      required: false
    },
    evidenceReferences: {
      field: "evidenceReferences",
      id: "promotion-evidence-references",
      label: "Evidence references",
      ariaLabel: "Promotion evidence references",
      placeholder: "TOKEN:evidence-path, one per line",
      describedBy: "promotion-evidence-references-help",
      helpText: "Paper and live approvals require one CHECKLIST_ID:<retained-reference> entry for every canonical checklist item. Gate eligibility does not record acceptance.",
      helpId: "promotion-evidence-references-help",
      required: true
    }
  };
}

function buildSessionReplayBaseDisabledReason({
  loadingFiles,
  activeCommand,
  hasReplayStatus,
  selectedFilePath,
  speedValidationText,
  seekValidationText
}: {
  loadingFiles: boolean;
  activeCommand: SessionReplayCommandKind | null;
  hasReplayStatus: boolean;
  selectedFilePath: string;
  speedValidationText: string | null;
  seekValidationText: string | null;
}): string | null {
  if (loadingFiles) {
    return "Replay files are still loading.";
  }

  if (activeCommand) {
    return formatSessionReplayCommandAnnouncement(activeCommand);
  }

  if (selectedFilePath.trim().length === 0) {
    return "Select a replay file before using replay controls.";
  }

  if (speedValidationText) {
    return speedValidationText;
  }

  if (seekValidationText) {
    return seekValidationText;
  }

  if (!hasReplayStatus) {
    return "Start a replay before using this control.";
  }

  return null;
}

function buildEvaluateDisabledReason(
  trimmedForm: PromotionGateForm,
  busy: boolean,
  phase: PromotionGatePhase
): string | null {
  if (phase === "evaluating") {
    return "Promotion gate checks are already evaluating.";
  }

  if (busy) {
    return "Wait for the current promotion command to finish.";
  }

  if (!trimmedForm.runId) {
    return "Enter a backtest run id before evaluating gate checks.";
  }

  return null;
}

function buildPromotionEvaluationPanel(
  evaluation: PromotionEvaluationResult | null
): PromotionEvaluationPanelState | null {
  if (!evaluation) {
    return null;
  }

  const warnings: PromotionEvaluationWarningRow[] = [];
  if (evaluation.requiresHumanApproval) {
    warnings.push({
      id: "human-approval",
      text: "Human approval required"
    });
  }

  if (evaluation.requiresManualOverride) {
    warnings.push({
      id: "manual-override",
      text: `Manual override required${evaluation.requiredManualOverrideKind ? `: ${evaluation.requiredManualOverrideKind}` : ""}`
    });
  }

  const blockingReasons = (evaluation.blockingReasons ?? [])
    .filter((reason) => reason.trim().length > 0)
    .map((reason, index) => ({
      id: `blocking-${index}`,
      text: reason
    }));

  return {
    ariaLabel: evaluation.isEligible ? "Promotion evaluation eligible" : "Promotion evaluation blocked",
    role: evaluation.isEligible ? "status" : "alert",
    ariaLive: evaluation.isEligible ? "polite" : "assertive",
    tone: evaluation.isEligible ? "success" : blockingReasons.length > 0 ? "danger" : "warning",
    title: "Evaluation results",
    eligibleLabel: evaluation.isEligible ? "Eligible: Yes" : "Eligible: No",
    eligibleTone: evaluation.isEligible ? "success" : "warning",
    metrics: [
      { id: "sharpe", label: "Sharpe", value: formatDecimal(evaluation.sharpeRatio, 2) },
      { id: "max-drawdown", label: "Max DD", value: formatPercent(evaluation.maxDrawdownPercent, { minimumFractionDigits: 1, maximumFractionDigits: 1 }) },
      { id: "total-return", label: "Return", value: formatPercent(evaluation.totalReturn, { minimumFractionDigits: 1, maximumFractionDigits: 1 }) }
    ],
    reason: evaluation.reason?.trim() ? evaluation.reason : null,
    warnings,
    blockingReasons,
    blockingListLabel: blockingReasons.length > 0 ? "Promotion blocking reasons" : null
  };
}

function buildPromotionHistoryRows(history: PromotionRecord[]): PromotionHistoryRow[] {
  return history.filter((record, index) => index < 4 || Boolean(record.liveAuthorization)).map((record) => {
    const parts = [
      record.promotedAt,
      record.strategyId,
      `${record.sourceRunType}->${record.targetRunType}`
    ];

    if (record.decision) parts.push(record.decision);
    if (record.sourceRunId) parts.push(`source: ${record.sourceRunId}`);
    else if (record.runId) parts.push(`source: ${record.runId}`);
    if (record.targetRunId) parts.push(`target: ${record.targetRunId}`);
    if (record.approvedBy) parts.push(`by ${record.approvedBy}`);
    if (record.approvalReason) parts.push(`reason: ${record.approvalReason}`);
    if (record.auditReference) parts.push(`audit: ${record.auditReference}`);
    if (record.manualOverrideId) parts.push(`override: ${record.manualOverrideId}`);
    if (record.reviewNotes) parts.push(`notes: ${record.reviewNotes}`);
    if (record.liveAuthorizationStatus) {
      parts.push(`Live authorization ${record.liveAuthorizationStatus.state}`);
      if (record.liveAuthorizationStatus.reason) parts.push(record.liveAuthorizationStatus.reason);
    }
    if (record.liveAuthorization) {
      const grant = record.liveAuthorization;
      parts.push(`${grant.allowedSymbols.join(", ")} · ${grant.currency} ${grant.maxOrderNotional} per order · expires ${grant.expiresAt}`);
    }

    const label = parts.join(" | ");
    return {
      id: record.promotionId,
      label,
      ariaLabel: `Promotion ${record.promotionId}: ${label}`,
      canRevoke: canRevokeLiveAuthorization(record)
    };
  });
}

function canRevokeLiveAuthorization(record: PromotionRecord): boolean {
  const state = record.liveAuthorizationStatus?.state;
  return Boolean(record.liveAuthorization) && (state === "Active" || state === "Blocked");
}

function buildApprovalOutcome(result: PromotionDecisionResult): PromotionOutcome {
  return {
    level: result.success ? "success" : "danger",
    message: result.success
      ? `Promoted. Promotion ID: ${result.promotionId ?? "n/a"}${result.auditReference ? ` · Audit reference ${result.auditReference}` : ""}`
      : result.reason
  };
}

function buildRejectionOutcome(result: PromotionDecisionResult): PromotionOutcome {
  return {
    level: result.success ? "warning" : "danger",
    message: `${result.reason}${result.auditReference ? ` · Audit reference ${result.auditReference}` : ""}`
  };
}

function buildNextActionText({
  trimmedForm,
  evaluation,
  busy,
  phase
}: {
  trimmedForm: PromotionGateForm;
  evaluation: PromotionEvaluationResult | null;
  busy: boolean;
  phase: PromotionGatePhase;
}): string {
  if (busy) {
    if (phase === "evaluating") {
      return "Evaluating promotion gate checks.";
    }

    if (phase === "approving") {
      return "Writing promotion decision and refreshing audit trail.";
    }

    if (phase === "rejecting") {
      return "Writing rejection decision and refreshing audit trail.";
    }
  }

  if (!trimmedForm.runId) {
    return "Enter a backtest run id to evaluate promotion readiness.";
  }

  if (!evaluation) {
    return "Evaluate gate checks before approving or rejecting this run.";
  }

  if (!evaluation.isEligible) {
    return "Gate is blocked. Reject with rationale or review the blocking reason.";
  }

  if (!trimmedForm.approvedBy || !trimmedForm.approvalReason) {
    return "Add operator and approval reason before confirming promotion.";
  }

  return "Promotion trace is ready for confirmation.";
}

function buildApprovalRequirementText(
  trimmedForm: PromotionGateForm,
  evaluation: PromotionEvaluationResult | null
): string {
  if (!evaluation) {
    return "Approval remains disabled until gate checks return an eligible result.";
  }

  if (!evaluation.isEligible) {
    return evaluation.blockingReasons?.[0] ?? evaluation.reason ?? "Gate checks did not return eligible.";
  }

  if (!trimmedForm.approvedBy || !trimmedForm.approvalReason) {
    return "Approval requires an operator id and approval reason.";
  }

  const validationError = validatePromotionApproval(trimmedForm, evaluation);
  if (validationError) {
    return validationError;
  }

  return "Approval request includes run id, operator, rationale, and keyed retained evidence for every canonical checklist requirement.";
}

function buildRejectionRequirementText(trimmedForm: PromotionGateForm): string {
  if (!trimmedForm.runId || !trimmedForm.approvedBy || !trimmedForm.rejectionReason) {
    return "Rejection requires run id, operator id, and rejection reason.";
  }

  return "Rejection request is ready to write an audit-linked decision.";
}

function buildPromotionStatusAnnouncement({
  phase,
  errorText,
  outcome,
  evaluation,
  history
}: {
  phase: PromotionGatePhase;
  errorText: string | null;
  outcome: PromotionOutcome | null;
  evaluation: PromotionEvaluationResult | null;
  history: PromotionRecord[];
}): string {
  if (phase === "evaluating") {
    return "Evaluating promotion gate checks.";
  }

  if (phase === "approving") {
    return "Writing promotion approval.";
  }

  if (phase === "rejecting") {
    return "Writing promotion rejection.";
  }

  if (errorText) {
    return `Promotion gate failed: ${errorText}`;
  }

  if (outcome) {
    return "Promotion gate command completed.";
  }

  if (evaluation) {
    return evaluation.isEligible
      ? "Promotion gate checks returned eligible."
      : "Promotion gate checks returned blocked.";
  }

  if (history.length > 0) {
    return `${history.length} promotion decision ${history.length === 1 ? "record" : "records"} loaded.`;
  }

  return "";
}

export interface PromotionHistoryRow {
  id: string;
  label: string;
  ariaLabel: string;
  canRevoke: boolean;
}

function toErrorMessage(err: unknown, fallback: string): string {
  if (err instanceof Error && err.message.trim()) {
    return err.message;
  }

  return fallback;
}
