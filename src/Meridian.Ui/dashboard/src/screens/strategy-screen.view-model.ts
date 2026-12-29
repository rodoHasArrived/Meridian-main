import { restoreCandidates } from "./strategy-screen.candidates";
import { compareExactDecimals, retainedSharpe, runMoney, runReturn, strategyPerformance } from "@/lib/strategy-performance";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { isApiError } from "@/lib/api-errors";
import * as workstationApi from "@/lib/api";
import type { ApprovePromotionRequest } from "@/lib/api";
import { appendRouteQuery, evidenceWorkbenchPath, workspacePath } from "@/lib/workspace";
import {
  countBy,
  distinctFormattedValues,
  formatNullableNumber,
  formatOptionalNotes,
  formatPromotionState,
  formatText,
  isLiveAdjacentMode
} from "@/screens/strategy-screen.formatters";
import { buildPositionDiffDetail, formatPositionEvidence, formatPositionQuantity } from "./strategy-screen.position-evidence";
export { formatPositionObservation } from "./strategy-screen.position-evidence";
import { humanizePromotionItem } from "@/screens/trading-screen.promotion-readiness";
import { buildStrategyStatusAnnouncement } from "@/screens/strategy-screen.status-announcement";
import type {
  EquityCurveSummary,
  MetricSnapshot,
  MetricsDiff,
  ParameterDiff,
  PositionDiffEntry,
  PromotionDecisionResult,
  PromotionEvaluationResult,
  PromotionRecord,
  StrategyRunAcceptanceChecklistItem,
  StrategyRunEvidenceLoop,
  StrategyRunRecord,
  StrategyRunExecutionAssumptions,
  StrategyRunReplayProvenance,
  StrategyRunReviewPacket,
  StrategyPlotToolPayload,
  StrategyWorkspaceResponse,
  RunComparisonRow,
  RunDiff
} from "@/types";
import { formatCount as formatCountValue, formatNumber, formatRatioAsPercent as formatRatioAsPercentValue, VALUE_STATE_LABELS, isUnavailableLabel } from "@/lib/format";
import { buildStrategyEquityPathCompareItem, defaultGetRunEquityCurve } from "@/screens/strategy-screen.equity-paths.view-model";
import {
  buildComparisonEvidenceText, buildRunComparisonOverlay, buildSelectionText, buildStrategyCommandStates, comparisonItems, describeLinkedComparison,
  describeCompatibilityLevel, describeRunSelectionRefusal, formatArtifactCompleteness, formatCompatibilityWarnings, parseLinkedComparisonRunIds, RUN_COMPARE_MAX,
  toggleRunSelection, type RunCurveInput
} from "@/screens/strategy-screen.comparison.view-model";

import {
  buildPaperPromotionApprovalRequest, buildPromotionApprovalForm, buildPromotionReviewBlockers, emptyPromotionReviewDraft,
  findIncompletePromotionReview, startPromotionReview,
  type PromoteState, type PromotionReviewBlocker, type PromotionReviewDraft, type StrategyPromotionApprovalFormState
} from "@/screens/strategy-screen.promotion-review";

export type StrategyCommand = "compare" | "diff" | "history";
export type StrategyPlotToolView = "workspace" | "statistics";

export interface StrategyRunLibraryServices {
  compareRuns: (runIds: string[]) => Promise<RunComparisonRow[]>;
  diffRuns: (baseRunId: string, targetRunId: string) => Promise<RunDiff>;
  getPromotionHistory: () => Promise<PromotionRecord[]>;
  evaluatePromotion: (runId: string) => Promise<PromotionEvaluationResult>;
  approvePromotion: (request: ApprovePromotionRequest) => Promise<PromotionDecisionResult>;
  getRunReviewPacket: (runId: string, fundAccountId?: string) => Promise<StrategyRunReviewPacket>;
  /**
   * Published equity curve of one run, read on chart or comparison requests. Optional
   * so callers that inject the run-library commands keep working; the existing workstation
   * client is used when it is left out.
   */
  getRunEquityCurve?: (runId: string, signal?: AbortSignal) => Promise<EquityCurveSummary>;
}

export const STRATEGY_RUN_DETAIL_PANEL_ID = "strategy-run-library-selected-run-detail";
export const STRATEGY_COMPARISON_DETAIL_PANEL_ID = "strategy-run-comparison-selected-detail";
export const STRATEGY_PROMOTION_HISTORY_DETAIL_PANEL_ID = "strategy-promotion-history-selected-detail";
export const STRATEGY_PLOT_STUDY_DETAIL_PANEL_ID = "plottool-selected-study-detail";
export const STRATEGY_DIFF_POSITION_DETAIL_PANEL_ID = "strategy-run-diff-selected-position-detail";
export const STRATEGY_DIFF_PARAMETER_DETAIL_PANEL_ID = "strategy-run-diff-selected-parameter-detail";

export interface StrategyRunLibraryState {
  loadingState: StrategyLoadingState;
  runs: StrategyRunRecord[];
  runTable: StrategyResultTableState<StrategyRunTableRow>;
  runHistorySummary: StrategyRunHistorySummaryState;
  plotTool: StrategyPlotToolState;
  activePlotToolView: StrategyPlotToolView;
  plotToolTabs: StrategyPlotToolTab[];
  selectedPlotStudyId: string | null;
  selectedPlotStudyDetailPanelId: string;
  selectedPlotStudyDetail: StrategyPlotStudyDetailState | null;
  selectedIds: string[];
  selectedRuns: StrategyRunRecord[];
  comparisonSelection: ReturnType<typeof comparisonItems>;
  selectedRunDetailPanelId: string;
  inspectedRunId: string | null;
  inspectedRunDetail: StrategyRunInlineDetailState | null;
  selectedRun: StrategyRunRecord | null;
  selectedRunDetail: StrategyRunDetailState | null;
  comparison: RunComparisonRow[];
  comparisonTable: StrategyResultTableState<StrategyComparisonTableRow>;
  selectedComparisonRowId: string | null;
  selectedComparisonDetailPanelId: string;
  selectedComparisonDetail: StrategyComparisonDetailState | null;
  runDiff: RunDiff | null;
  diffPanel: StrategyDiffPanelState;
  promotionHistory: PromotionRecord[];
  promotionHistoryTable: StrategyResultTableState<StrategyPromotionHistoryRow>;
  selectedPromotionHistoryId: string | null;
  selectedPromotionHistoryDetailPanelId: string;
  selectedPromotionHistoryDetail: StrategyPromotionHistoryDetailState | null;
  showComparisonPanel: boolean;
  showDiffPanel: boolean;
  showPromotionHistoryPanel: boolean;
  activeCommand: StrategyCommand | null;
  actionError: string | null;
  canCompare: boolean;
  canDiff: boolean;
  canLoadPromotionHistory: boolean;
  canPromote: boolean;
  promotionHistoryCommand: StrategyCommandState;
  compareCommand: StrategyCommandState;
  diffCommand: StrategyCommandState;
  promoteCommand: StrategyCommandState;
  promoteState: PromoteState;
  promotionEval: PromotionEvaluationResult | null;
  promotionPanel: StrategyPromotionPanelState;
  promotionDecision: PromotionDecisionResult | null;
  showPromotePanel: boolean;
  promoteError: string | null;
  promotionApprovalForm: StrategyPromotionApprovalFormState;
  selectionText: string;
  selectionDetail: string;
  evidenceAction: StrategyEvidenceAction | null;
  compareButtonLabel: string;
  diffButtonLabel: string;
  promotionHistoryButtonLabel: string;
  promoteButtonLabel: string;
  statusAnnouncement: string;
  selectPlotStudy: (id: string) => void;
}

export interface StrategyLoadingState {
  role: "status";
  ariaBusy: boolean;
  ariaLive: "polite";
  titleId: string;
  detailId: string;
  title: string;
  detail: string;
  badgeLabel: string;
  routeLabel: string;
}

export interface StrategyCommandState {
  label: string;
  ariaLabel: string;
  disabled: boolean;
  disabledReason: string | null;
  busy: boolean;
}

export interface StrategyPromotionPanelState {
  panelLabel: string;
  statusRole: "status" | "alert";
  statusLive: "polite" | "assertive";
  evaluation: StrategyPromotionEvaluationState | null;
  approval: StrategyPromotionDecisionState | null;
  /** Known at evaluation; when there are any the review form is not offered. */
  reviewBlockers: PromotionReviewBlocker[];
  showApprovalForm: boolean;
  showIneligibleDismiss: boolean;
}

export interface StrategyEvidenceAction {
  label: string;
  href: string;
  ariaLabel: string;
}

export interface StrategyPromotionEvaluationState {
  title: string;
  titleTone: "success" | "danger";
  reason: string;
  metricRows: StrategyPromotionMetricRow[];
  blockingReasons: StrategyPromotionBlockingReason[];
  hasBlockingReasons: boolean;
  blockingListLabel: string;
}

export interface StrategyPromotionMetricRow {
  id: string;
  label: string;
  value: string;
}

export interface StrategyPromotionBlockingReason {
  id: string;
  text: string;
}

export interface StrategyPromotionDecisionState {
  title: string;
  targetRunId: string;
  detail: string;
  actionLabel: string;
  actionAriaLabel: string;
  actionHref: string;
}

export interface StrategyPlotToolTab {
  id: StrategyPlotToolView;
  label: string;
  tabId: string;
  panelId: string;
  selected: boolean;
  buttonVariant: "secondary" | "ghost";
  tabIndex: 0 | -1;
  ariaLabel: string;
}

export interface StrategyResultTableState<T> {
  rows: T[];
  hasRows: boolean;
  caption: string;
  emptyText: string;
}

export interface StrategyRunMarketData {
  label: string;
  explanation: string;
}

/** Describes whether a backtest's input hash fixes its market data; null when that does not apply. */
export function strategyRunMarketData(value: StrategyRunRecord["reproducibility"]): StrategyRunMarketData | null {
  if (value === "sealed") {
    return {
      label: "Sealed",
      explanation: "The run's input hash includes the identity of sealed market data. Security Master and corporate-action inputs are not sealed."
    };
  }
  if (value === "mutable") {
    return {
      label: "Mutable",
      explanation: "Not reproducible by construction: the run read stored market data that can change afterwards."
    };
  }
  return null;
}

export interface StrategyRunTableRow {
  id: string;
  strategyName: string;
  engineText: string;
  marketData: StrategyRunMarketData | null;
  mode: StrategyRunRecord["mode"];
  modeBadgeVariant: StrategyRunDetailBadgeVariant;
  modeLabel: string;
  statusText: string;
  pnlText: string;
  returnText: string;
  sharpeText: string;
  lastUpdatedText: string;
  selectedForComparison: boolean;
  detailPanelId: string;
  detailExpanded: boolean;
  rowAriaLabel: string;
  rowSelectAriaLabel: string;
  selectAriaLabel: string;
  openDetailLabel: string;
  raw: StrategyRunRecord;
}

export interface StrategyRunHistorySummaryState {
  ariaLabel: string;
  normalizedResultText: string;
  modeCoverageText: string;
  liveAdjacentText: string;
  engineCoverageText: string;
  cards: StrategyRunHistorySummaryCard[];
}

export interface StrategyRunHistorySummaryCard {
  id: string;
  label: string;
  value: string;
  detail: string;
  badgeLabel: string;
  badgeVariant: StrategyComparisonBadgeVariant;
}

export interface StrategyRunInlineDetailState {
  id: string;
  panelId: string;
  ariaLabel: string;
  eyebrow: string;
  title: string;
  subtitle: string;
  description: string;
  statusLabel: string;
  statusVariant: StrategyRunDetailBadgeVariant;
  evidenceAction: StrategyEvidenceAction;
  openDetailLabel: string;
  fields: StrategyRunDetailSummaryRow[];
  technicalFields: StrategyRunDetailSummaryRow[];
}

export interface StrategyRunDetailState {
  runId: string;
  dialogTitleId: string;
  dialogDescriptionId: string;
  description: string;
  eyebrow: string;
  title: string;
  subtitle: string;
  modeBadgeLabel: string;
  modeBadgeVariant: StrategyRunDetailBadgeVariant;
  summaryLabel: string;
  summaryRows: StrategyRunDetailSummaryRow[];
  technicalRows: StrategyRunDetailSummaryRow[];
  notesLabel: string;
  notesText: string;
  closeButtonLabel: string;
  closeButtonAriaLabel: string;
  biasDisclosure: import("@/types/workstation-6").BiasDisclosure | null;
  replayProvenance: StrategyRunReplayProvenance | null;
  executionAssumptions: StrategyRunExecutionAssumptions | null;
  replayEvidenceLoading: boolean;
  acceptanceCriteriaLabel: string;
  acceptanceCriteria: string[];
  acceptanceCriteriaStatus: StrategyRunEvidenceLoadStatus;
  acceptanceCriteriaMessage: string;
  acceptanceChecklistLabel: string;
  acceptanceChecklist: StrategyRunAcceptanceChecklistItem[];
  acceptanceChecklistStatus: StrategyRunEvidenceLoadStatus;
  acceptanceChecklistMessage: string;
  evidenceAction: StrategyEvidenceAction;
}

export type StrategyRunEvidenceLoadStatus = "idle" | "loading" | "ready" | "unavailable";

export type StrategyRunDetailBadgeVariant = "research" | "paper" | "live";

export interface StrategyRunDetailSummaryRow {
  id: string;
  label: string;
  value: string;
}

export interface StrategyComparisonTableRow {
  runId: string;
  strategyName: string;
  equityText: string;
  modeText: string;
  modeBadgeVariant: StrategyComparisonBadgeVariant;
  statusText: string;
  statusBadgeVariant: StrategyComparisonBadgeVariant;
  netPnlText: string;
  netPnlTone: StrategyComparisonValueTone;
  totalReturnText: string;
  totalReturnTone: StrategyComparisonValueTone;
  maxDrawdownText: string;
  maxDrawdownTone: StrategyComparisonValueTone;
  sharpeRatioText: string;
  sharpeMethodology?: string;
  fillCountText: string;
  promotionStateText: string;
  evidenceText: string;
  artifactCompletenessText: string;
  warningText: string;
  detailPanelId: string;
  detailExpanded: boolean;
  rowSelectAriaLabel: string;
  ariaLabel: string;
}

export type StrategyComparisonBadgeVariant = "outline" | "success" | "warning" | "danger" | "paper" | "live" | "research";
export type StrategyComparisonValueTone = "success" | "danger" | "muted";

export interface StrategyComparisonDetailState {
  id: string;
  panelId: string;
  ariaLabel: string;
  eyebrow: string;
  title: string;
  subtitle: string;
  description: string;
  statusLabel: string;
  statusVariant: StrategyComparisonBadgeVariant;
  fields: Array<{ label: string; value: string }>;
}

export interface StrategyDiffChangeRow {
  key: string;
  symbolText: string;
  changeTypeText: string;
  evidence: PositionDiffEntry;
  baseQuantityText: string;
  targetQuantityText: string;
  quantityText: string;
  basePnlText: string;
  targetPnlText: string;
  pnlText: string;
  text: string;
  badgeVariant: StrategyDiffBadgeVariant;
  ariaLabel: string;
  rowSelectAriaLabel: string;
  detailPanelId: string;
  detailExpanded: boolean;
}

export interface StrategyParameterChangeRow {
  key: string;
  baseValueText: string;
  targetValueText: string;
  valueText: string;
  ariaLabel: string;
  rowSelectAriaLabel: string;
  detailPanelId: string;
  detailExpanded: boolean;
}

export interface StrategyDiffDetailState {
  observations?: Array<{ label: string; base: string; target: string }>;
  id: string;
  panelId: string;
  ariaLabel: string;
  eyebrow: string;
  title: string;
  subtitle: string;
  description: string;
  statusLabel: string;
  statusVariant: StrategyDiffBadgeVariant;
  fields: Array<{ label: string; value: string }>;
}

export interface StrategyDiffMetricRow {
  id: string;
  label: string;
  value: string;
  tone: StrategyDiffMetricTone;
  ariaLabel: string;
}

export interface StrategyDiffPanelState {
  title: string;
  description: string;
  ariaLabel: string;
  summaryLabel: string;
  metadataSummary: string;
  compatibilityLevel: string;
  lineageRelation: string;
  metrics: StrategyDiffMetricRow[];
  compatibilityWarnings: string[];
  artifactCompletenessSummary: string;
  unresolvedPositions: NonNullable<RunDiff["unresolvedPositions"]>;
  positionChanges: StrategyDiffChangeRow[];
  parameterChanges: StrategyParameterChangeRow[];
  positionTable: StrategyResultTableState<StrategyDiffChangeRow>;
  parameterTable: StrategyResultTableState<StrategyParameterChangeRow>;
  selectedPositionKey: string | null;
  selectedParameterKey: string | null;
  selectedPositionDetailPanelId: string;
  selectedParameterDetailPanelId: string;
  selectedPositionDetail: StrategyDiffDetailState | null;
  selectedParameterDetail: StrategyDiffDetailState | null;
  positionsComparable: boolean;
  positionSectionLabel: string;
  parameterSectionLabel: string;
  positionListLabel: string;
  parameterListLabel: string;
  hasPositionChanges: boolean;
  hasParameterChanges: boolean;
  positionEmptyText: string;
  parameterEmptyText: string;
  assumptionChanges: StrategyAssumptionChangeRow[];
  assumptionSummary: string;
}

export interface StrategyAssumptionChangeRow {
  key: string;
  label: string;
  baseValue: string;
  targetValue: string;
}

export type StrategyDiffBadgeVariant = "outline" | "success" | "warning" | "danger";
export type StrategyDiffMetricTone = "success" | "danger" | "muted";

export interface StrategyPromotionHistoryRow {
  promotionId: string;
  strategyIdText: string;
  strategyName: string;
  qualifyingSharpeText: string;
  qualifyingMaxDrawdownText: string;
  qualifyingTotalReturnText: string;
  routeText: string;
  decisionText: string;
  promotedAtText: string;
  detailPanelId: string;
  detailExpanded: boolean;
  ariaLabel: string;
  rowSelectAriaLabel: string;
  raw: PromotionRecord;
}

export type StrategyPromotionHistoryBadgeVariant = "outline" | "success" | "warning" | "danger" | "paper" | "live" | "research";

export interface StrategyPromotionHistoryDetailState {
  id: string;
  panelId: string;
  ariaLabel: string;
  eyebrow: string;
  title: string;
  subtitle: string;
  description: string;
  statusLabel: string;
  statusVariant: StrategyPromotionHistoryBadgeVariant;
  fields: Array<{ label: string; value: string }>;
}

export interface StrategyPlotToolState {
  analyticsEvidenceStatus: NonNullable<StrategyPlotToolPayload["analyticsEvidenceStatus"]>;
  studies: StrategyPlotStudyItem[];
  workspace: StrategyPlotWorkspaceState;
  statistics: StrategyPlotStatisticsState;
}

interface PlotStudy {
  id: string;
  title: string;
  subtitle: string;
  statusText: string;
  statusBadgeLabel: string;
  statusBadgeVariant: StrategyComparisonBadgeVariant;
  metricText: string;
  noteText: string;
  isActive: boolean;
}

export interface StrategyPlotStudyItem extends PlotStudy {
  detailPanelId: string;
  detailExpanded: boolean;
  ariaLabel: string;
  rowSelectAriaLabel: string;
}

export interface StrategyPlotStudyDetailState {
  id: string;
  panelId: string;
  ariaLabel: string;
  eyebrow: string;
  title: string;
  subtitle: string;
  description: string;
  statusLabel: string;
  statusVariant: StrategyComparisonBadgeVariant;
  fields: Array<{ label: string; value: string }>;
}

export interface StrategyPlotWorkspaceState {
  statusBadgeLabel: string;
  statusBadgeVariant: StrategyComparisonBadgeVariant;
  notebookToolbarItems: StrategyToolbarItem[];
}

export interface StrategyToolbarItem {
  id: string;
  label: string;
  value?: string;
  active?: boolean;
}

export interface StrategyPlotStatisticsState {
  summaryTiles: StrategyPlotSummaryTile[];
  distributionBars: number[];
  distributionSummary: string;
  distributionFootnote: string;
  momentsTable: StrategyResultTableState<StrategyPlotMomentRow>;
  regression: StrategyPlotRegressionState | null;
  sampleTable: StrategyResultTableState<StrategyPlotSampleRow>;
}

export interface StrategyPlotSummaryTile {
  id: string;
  label: string;
  value: string;
  detail: string;
  tone: "default" | "success" | "warning" | "danger";
}

export interface StrategyPlotMomentRow {
  id: string;
  label: string;
  value: string;
  benchmark: string;
}

export interface StrategyPlotRegressionState {
  equation: string;
  detailItems: string[];
}

export interface StrategyPlotSampleRow {
  id: string;
  timestamp: string;
  spreadText: string;
  impliedVolText: string;
  zScoreText: string;
  signalText: string;
  tone: "default" | "success" | "warning" | "danger";
}

const defaultStrategyServices: StrategyRunLibraryServices = {
  compareRuns: (runIds) => workstationApi.compareRuns(runIds),
  diffRuns: (baseRunId, targetRunId) => workstationApi.diffRuns(baseRunId, targetRunId),
  getPromotionHistory: () => workstationApi.getPromotionHistory(),
  evaluatePromotion: (runId) => workstationApi.evaluatePromotion(runId),
  approvePromotion: (request) => workstationApi.approvePromotion(request),
  getRunReviewPacket: (...args) => workstationApi.getRunReviewPacket(...args),
  getRunEquityCurve: defaultGetRunEquityCurve
};

export function useStrategyRunLibraryViewModel(
  data: StrategyWorkspaceResponse | null,
  services: StrategyRunLibraryServices = defaultStrategyServices,
  sessionKey?: string
) {
  const [selection, setSelection] = useState<{ id: string; accountId?: string } | null>(null);
  const selectedRun = data?.runs.find(run => run.id === selection?.id) ?? null;
  // A refresh can revise metrics or revoke a run while its review dialog is open.
  // Scope both the packet and its pending request to this exact library record.
  const [review, setReview] = useState<{
    selection: NonNullable<typeof selection>;
    run: StrategyRunRecord;
    packet: StrategyRunReviewPacket | null;
  } | null>(null);
  const currentReview = review && review.selection === selection && review.run === selectedRun ? review : null;
  const selectedReviewPacket = currentReview?.packet ?? null;
  const selectedRunEvidenceStatus: StrategyRunEvidenceLoadStatus = !selectedRun
    ? "idle" : !currentReview ? "loading" : selectedReviewPacket ? "ready" : "unavailable";
  const selectedRunEvidenceLoop = selectedReviewPacket?.run.evidenceLoop;
  const selectedRunReplayProvenance = selectedReviewPacket?.run.replayProvenance;
  const selectedRunExecutionAssumptions = selectedReviewPacket?.run.executionAssumptions;
  const selectedRunAcceptanceChecklist = selectedReviewPacket?.run.acceptanceChecklist ?? undefined;
  const [inspectedRunId, setInspectedRunId] = useState<string | null>(null);
  const [saved] = useState(() => restoreCandidates(sessionKey));
  const [selectedIds, setSelectedIds] = useState<string[]>(saved.ids);
  const [preferredBaseline, setPreferredBaseline] = useState(saved.baseline);
  const [preferredFocus, setPreferredFocus] = useState(saved.focus);
  const baseline = preferredBaseline && selectedIds.includes(preferredBaseline) ? preferredBaseline : selectedIds[0];
  const focus = preferredFocus && selectedIds.includes(preferredFocus) ? preferredFocus : selectedIds[0];
  useEffect(() => {
    if (!sessionKey) return;
    try {
      sessionStorage.setItem(sessionKey, JSON.stringify({ ids: selectedIds, baseline, focus }));
    } catch { /* Keep the in-memory selection when session storage is unavailable. */ }
  }, [sessionKey, selectedIds, baseline, focus]);
  // Why the last run was not added to the comparison (the selection is full), until it changes.
  const [selectionNotice, setSelectionNotice] = useState<string | null>(null);
  // True while the selection came from a `?compare=` link: those runs may be older than the recent
  // runs this library loads, so they must not be dropped for being absent from it.
  const linkedSelection = useRef(false);
  const linkedRows = useRef(new Set<string>());
  // The selected runs' equity curves, loaded after a compare, for the overlay charts (UX Phase E).
  const [comparisonCurves, setComparisonCurves] = useState<RunCurveInput[] | null>(null);
  const [comparisonCurvesLoading, setComparisonCurvesLoading] = useState(false);
  const [comparison, setComparison] = useState<RunComparisonRow[]>([]);
  const [runDiff, setRunDiff] = useState<RunDiff | null>(null);
  const [selectedDiffPositionKey, setSelectedDiffPositionKey] = useState<string | null>(null);
  const [selectedDiffParameterKey, setSelectedDiffParameterKey] = useState<string | null>(null);
  const [promotionHistory, setPromotionHistory] = useState<PromotionRecord[]>([]);
  const [selectedPromotionHistoryId, setSelectedPromotionHistoryId] = useState<string | null>(null);
  const [comparisonLoaded, setComparisonLoaded] = useState(false);
  const [runDiffLoaded, setRunDiffLoaded] = useState(false);
  const [promotionHistoryLoaded, setPromotionHistoryLoaded] = useState(false);
  const [activeCommand, setActiveCommand] = useState<StrategyCommand | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [activePlotToolView, setActivePlotToolView] = useState<StrategyPlotToolView>("workspace");
  const [selectedPlotStudyId, setSelectedPlotStudyId] = useState<string | null>(null);
  const [promoteState, setPromoteState] = useState<PromoteState>("idle");
  const [promotionEval, setPromotionEval] = useState<PromotionEvaluationResult | null>(null);
  const [promotionDecision, setPromotionDecision] = useState<PromotionDecisionResult | null>(null);
  const [promoteError, setPromoteError] = useState<string | null>(null);
  const [promotionReview, setPromotionReview] = useState<PromotionReviewDraft>(emptyPromotionReviewDraft);
  const runScopedCommandRequestId = useRef(0);
  const comparisonReads = useRef<AbortController | null>(null);
  const promotionRequestId = useRef(0);
  const promotionApprovalInFlightRef = useRef(false);

  const metrics = useMemo(() => data?.metrics ?? [], [data?.metrics]);
  // Stable while the payload is unchanged, so the callbacks that read it are not rebuilt each render.
  const runs = useMemo(() => data?.runs ?? [], [data?.runs]);

  const state = useMemo(
    () => buildStrategyRunLibraryState({
      metrics,
      runs,
      plotToolFromApi: data?.plotTool ?? null,
      selectedIds,
      inspectedRunId: inspectedRunId ?? focus,
      selectedRun,
      selectedRunEvidenceLoop,
      selectedRunReplayProvenance,
      selectedRunExecutionAssumptions,
      selectedRunAcceptanceChecklist,
      selectedRunEvidenceStatus,
      comparison,
      selectedComparisonRowId: focus,
      runDiff,
      selectedDiffPositionKey,
      selectedDiffParameterKey,
      promotionHistory,
      selectedPromotionHistoryId,
      comparisonLoaded,
      runDiffLoaded,
      promotionHistoryLoaded,
      activeCommand,
      actionError,
      activePlotToolView,
      selectedPlotStudyId,
      promoteState,
      promotionEval,
      promotionDecision,
      promoteError,
      promotionReview
    }),
    [
      actionError,
      activeCommand,
      comparison,
      focus,
      comparisonLoaded,
      promotionHistory,
      selectedPromotionHistoryId,
      promotionHistoryLoaded,
      runDiff,
      selectedDiffPositionKey,
      selectedDiffParameterKey,
      runDiffLoaded,
      metrics,
      data?.plotTool,
      runs,
      selectedIds,
      inspectedRunId,
      selectedRun,
      selectedRunEvidenceLoop,
      selectedRunReplayProvenance,
      selectedRunExecutionAssumptions,
      selectedRunAcceptanceChecklist,
      selectedRunEvidenceStatus,
      activePlotToolView,
      selectedPlotStudyId,
      promoteState,
      promotionEval,
      promotionDecision,
      promoteError,
      promotionReview
    ]
  );

  // A comparison can still be reading its curves after the summary command finishes.
  // Invalidate both phases even when a transport ignores the abort signal.
  const invalidateRunReads = useCallback(() => {
    runScopedCommandRequestId.current += 1;
    comparisonReads.current?.abort();
    comparisonReads.current = null;
  }, []);
  useEffect(() => invalidateRunReads, [invalidateRunReads]);

  const resetRunEvidence = useCallback(() => {
    invalidateRunReads();
    setComparisonCurves(null);
    setComparisonCurvesLoading(false);
    setComparison([]);
    setRunDiff(null);
    setSelectedDiffPositionKey(null);
    setSelectedDiffParameterKey(null);
    setComparisonLoaded(false);
    setRunDiffLoaded(false);
    setActionError(null);
  }, [invalidateRunReads]);

  const resetSelectionState = useCallback(() => {
    // Clearing or replacing a selection must never discard a pending approval result.
    if (promotionApprovalInFlightRef.current) return false;
    resetRunEvidence();
    setSelectionNotice(null);
    setActiveCommand((current) => current === "history" ? current : null);
    promotionRequestId.current += 1;
    setPromoteState("idle");
    setPromotionEval(null);
    setPromotionDecision(null);
    setPromoteError(null);
    setPromotionReview(emptyPromotionReviewDraft);
    return true;
  }, [resetRunEvidence]);

  const toggleRun = useCallback((runId: string) => {
    // Removing one linked run retains its companions. A new library pick starts a fresh comparison.
    const keepingLink = linkedSelection.current && selectedIds.includes(runId);
    const current = linkedSelection.current && !keepingLink ? [] : selectedIds;
    const refusal = describeRunSelectionRefusal(current, runId, runs.find((run) => run.id === runId)?.strategyName ?? runId);
    if (refusal) {
      setSelectionNotice(refusal);
      return;
    }
    if (!resetSelectionState()) return;
    setInspectedRunId(runId);
    const next = toggleRunSelection(current, runId);
    linkedSelection.current = keepingLink && next.length > 1;
    setSelectedIds(next);
    if (!next.includes(preferredFocus ?? "")) setPreferredFocus(next[0]);
    if (!next.includes(preferredBaseline ?? "")) setPreferredBaseline(next[0]);
  }, [runs, selectedIds, resetSelectionState, preferredFocus, preferredBaseline]);

  const clearRunSelection = useCallback(() => {
    if (!resetSelectionState()) return;
    linkedSelection.current = false;
    setSelectedIds([]);
    setPreferredFocus(undefined);
    setPreferredBaseline(undefined);
  }, [resetSelectionState]);

  const availability = JSON.stringify(state.selectedRuns.map(run => [run.id, run.mode, run.status]));
  const previous = useRef({ availability, selectedIds });
  useEffect(() => {
    const refreshed = previous.current.selectedIds === selectedIds && previous.current.availability !== availability;
    previous.current = { selectedIds, availability };
    if (refreshed && !linkedSelection.current) resetSelectionState();
  }, [availability, selectedIds, resetSelectionState]);

  useEffect(() => {
    if (!selection || !selectedRun) {
      setSelection(null);
      setReview(null);
      return;
    }
    let current = true;
    const { id, accountId } = selection;
    const read = accountId ? services.getRunReviewPacket(id, accountId) : services.getRunReviewPacket(id);
    void read.then(packet => {
      if (!current) return;
      const matches = packet.runId === id && packet.run.summary.runId === id
        && (!accountId || packet.run.summary.fundAccountId?.toLowerCase() === accountId.toLowerCase());
      setReview({ selection, run: selectedRun, packet: matches ? packet : null });
    }).catch(() => {
      if (current) setReview({ selection, run: selectedRun, packet: null });
    });
    return () => { current = false; };
  }, [selection, selectedRun, services]);

  const openRunDetail = useCallback((run: StrategyRunRecord, evidenceAccountId?: string) => {
    setSelection({ id: run.id, accountId: evidenceAccountId });
  }, []);

  const selectRunDetail = useCallback((runId: string) => {
    setInspectedRunId(runId);
  }, []);

  const openRunDetailById = useCallback((runId: string, evidenceAccountId?: string) => {
    const run = runs.find((candidate) => candidate.id === runId);
    if (run) {
      openRunDetail(run, evidenceAccountId);
    }
  }, [openRunDetail, runs]);

  const closeRunDetail = useCallback(() => {
    setSelection(null);
    setReview(null);
  }, []);

  const closeRunDetailForKey = useCallback((key: string) => {
    if (!shouldCloseRunDetailForKey(key)) {
      return false;
    }
    closeRunDetail();
    return true;
  }, [closeRunDetail]);

  const selectPlotToolViewForKey = useCallback((key: string) => {
    const nextView = nextPlotToolViewForKey(activePlotToolView, key);
    if (!nextView) {
      return null;
    }
    setActivePlotToolView(nextView);
    return plotToolTabIdForView(nextView);
  }, [activePlotToolView]);

  const loadPromotionHistory = useCallback(async () => {
    setActiveCommand("history");
    setActionError(null);

    try {
      const rows = await services.getPromotionHistory();
      setPromotionHistory(rows);
      setSelectedPromotionHistoryId((current) => rows.some((row) => row.promotionId === current)
        ? current
        : rows[0]?.promotionId ?? null);
      setPromotionHistoryLoaded(true);
    } catch (err) {
      setActionError(err instanceof Error ? err.message : "Promotion history failed.");
    } finally {
      setActiveCommand(null);
    }
  }, [services]);

  const compareRunIds = useCallback(async (requestedRunIds: string[]) => {
    resetRunEvidence();
    const requestId = runScopedCommandRequestId.current;
    setActiveCommand("compare");

    try {
      const rows = await services.compareRuns(requestedRunIds);
      if (runScopedCommandRequestId.current !== requestId) {
        return;
      }

      if (rows.some((row) => !requestedRunIds.includes(row.runId)) || new Set(rows.map((row) => row.runId)).size !== rows.length) {
        throw new Error("Comparison returned an unexpected or duplicate run. Refresh the run library and compare again.");
      }
      if (linkedSelection.current) linkedRows.current = new Set(rows.map(row => row.runId));
      setComparison(rows);
      setComparisonLoaded(true);
      // Overlay charts: each selected run's retained equity curve. A run whose curve fails is named
      // beside the charts; the others still draw.
      const getCurve = services.getRunEquityCurve;
      if (getCurve) {
        const controller = new AbortController();
        comparisonReads.current = controller;
        setComparisonCurvesLoading(true);
        void Promise.allSettled(requestedRunIds.map((runId) => getCurve(runId, controller.signal))).then((results) => {
          if (runScopedCommandRequestId.current !== requestId) return;
          comparisonReads.current = null;
          setComparisonCurves(results.map((result, index): RunCurveInput => {
            const runId = requestedRunIds[index]!;
            const run = runs.find((candidate) => candidate.id === runId);
            const compared = rows.find((row) => row.runId === runId);
            const label = run
              ? buildStrategyEquityPathCompareItem(run, runs).title
              : compared?.strategyName?.trim() ? `${compared.strategyName.trim()} (${runId})` : runId;
            const input = { runId, label, comparison: compared };
            if (result.status === "rejected") {
              const denied = isApiError(result.reason) && result.reason.status === 403;
              return { ...input, points: null, error: denied ? "denied" : "unavailable" };
            }
            if (result.value?.runId !== runId) return { ...input, points: null, error: "identity" };
            return Array.isArray(result.value.points)
              ? { ...input, initialEquityValue: result.value.initialEquityValue, points: result.value.points, error: null }
              : { ...input, points: null, error: "unavailable" };
          }));
          setComparisonCurvesLoading(false);
        });
      }
      return rows.length === requestedRunIds.length;
    } catch (err) {
      if (runScopedCommandRequestId.current !== requestId) {
        return;
      }

      setActionError(err instanceof Error ? err.message : "Run comparison failed.");
    } finally {
      if (runScopedCommandRequestId.current === requestId) {
        setActiveCommand(null);
      }
    }
  }, [runs, services, resetRunEvidence]);

  const compareSelectedRuns = useCallback(async () => {
    if (selectedIds.length < 2 || selectedIds.length > RUN_COMPARE_MAX) {
      setActionError(`Select two to ${RUN_COMPARE_MAX} runs before comparing.`);
      return;
    }
    await compareRunIds([...selectedIds]);
  }, [selectedIds, compareRunIds]);

  // A `?compare=` link: same scoped compare read; the runs may be older than this library's recent runs.
  const diffRunIds = useCallback(async (requestedRunIds: string[]) => {
    if (requestedRunIds.length !== 2) {
      setActionError("Select exactly two runs before diffing.");
      return;
    }

    // Retain completed evidence for this pair. Cancel any unfinished overlay reads.
    invalidateRunReads();
    setComparisonCurvesLoading(false);
    setRunDiff(null);
    setRunDiffLoaded(false);
    setSelectedDiffPositionKey(null);
    setSelectedDiffParameterKey(null);
    setActionError(null);
    const requestId = runScopedCommandRequestId.current;
    setActiveCommand("diff");

    try {
      const result = await services.diffRuns(requestedRunIds[0], requestedRunIds[1]);
      if (runScopedCommandRequestId.current !== requestId) {
        return;
      }

      if (result.baseRunId !== requestedRunIds[0] || result.targetRunId !== requestedRunIds[1]) {
        throw new Error("Run difference does not match the selected base and target. Refresh and select the pair again.");
      }
      setRunDiff(result);
      setRunDiffLoaded(true);
    } catch (err) {
      if (runScopedCommandRequestId.current !== requestId) {
        return;
      }

      setActionError(err instanceof Error ? err.message : "Run diff failed.");
    } finally {
      if (runScopedCommandRequestId.current === requestId) {
        setActiveCommand(null);
      }
    }
  }, [services, invalidateRunReads]);

  const orderedPair = useCallback((ids: string[]) => ids[1] === baseline ? [...ids].reverse() : ids, [baseline]);
  const diffSelectedRuns = useCallback(() => diffRunIds(orderedPair(selectedIds)), [selectedIds, diffRunIds, orderedPair]);

  const transferCandidates = useCallback(async (ids: string[]) => {
    if (!ids.length || ids.length > RUN_COMPARE_MAX || new Set(ids).size !== ids.length ||
        !ids.every(id => runs.some(run => run.id === id)) || !resetSelectionState()) return;
    linkedSelection.current = false;
    setSelectedIds(ids);
    setPreferredFocus(ids[0]);
    setPreferredBaseline(ids.find(id => id === baseline) ?? ids[0]);
    setInspectedRunId(ids[0] ?? null);
    if (ids.length >= 2) await compareRunIds(ids);
  }, [runs, baseline, resetSelectionState, compareRunIds]);

  const compareLinkedRuns = useCallback(async (runIds: readonly string[], restoreDiff = false) => {
    const requested = parseLinkedComparisonRunIds(runIds);
    if (!resetSelectionState()) return;
    if ("message" in requested) {
      linkedSelection.current = false;
      setSelectedIds([]);
      setActionError(requested.message);
      return;
    }
    linkedSelection.current = true;
    linkedRows.current.clear();
    setSelectedIds(requested.runIds);
    setInspectedRunId(null);
    setSelectionNotice(describeLinkedComparison(requested.runIds, runs.map((run) => run.id)));
    const read = compareRunIds(requested.runIds);
    const requestId = runScopedCommandRequestId.current;
    const complete = await read;
    if (complete && restoreDiff && requested.runIds.length === 2 && requestId === runScopedCommandRequestId.current) {
      await diffRunIds(orderedPair(requested.runIds));
    }
  }, [runs, resetSelectionState, compareRunIds, diffRunIds, orderedPair]);

  const promoteSelectedRun = useCallback(async () => {
    const run = state.selectedRuns[0];
    if (!run || !state.canPromote) return;
    const requestId = promotionRequestId.current + 1;
    promotionRequestId.current = requestId;
    setPromoteState("evaluating");
    setPromoteError(null);
    setPromotionEval(null);
    setPromotionDecision(null);
    setPromotionReview(emptyPromotionReviewDraft);
    try {
      const result = await services.evaluatePromotion(run.id);
      if (promotionRequestId.current !== requestId) {
        return;
      }

      if (result.runId !== run.id) throw new Error("The evaluation does not match the selected run. Evaluate it again.");
      setPromotionEval(result);
      setPromotionReview(startPromotionReview(result));
      setPromoteState("evaluated");
    } catch (err) {
      if (promotionRequestId.current !== requestId) {
        return;
      }

      setPromoteError(err instanceof Error ? err.message : "Promotion evaluation failed.");
      setPromoteState("idle");
    }
  }, [services, state.selectedRuns, state.canPromote]);

  const confirmPromotion = useCallback(async () => {
    if (promotionApprovalInFlightRef.current || promoteState === "approving") {
      return;
    }

    const run = state.selectedRuns[0];
    if (!run || !state.canPromote || promoteState !== "evaluated" || !promotionEval?.isEligible || promotionEval.runId !== run.id) return;
    const incomplete = findIncompletePromotionReview(promotionEval, promotionReview);
    if (incomplete) {
      setPromoteError(incomplete);
      return;
    }

    const requestId = promotionRequestId.current + 1;
    promotionRequestId.current = requestId;
    promotionApprovalInFlightRef.current = true;
    setPromoteState("approving");
    setPromoteError(null);
    try {
      const request = buildPaperPromotionApprovalRequest(run.id, promotionEval, promotionReview);
      const decision = await services.approvePromotion(request);
      if (promotionRequestId.current !== requestId) {
        return;
      }

      if (!decision.success || !decision.newRunId) {
        throw new Error(decision.reason || "The promotion approval did not retain a Paper target run.");
      }

      setPromotionDecision(decision);
      setPromoteState("done");
    } catch (err) {
      if (promotionRequestId.current !== requestId) {
        return;
      }

      setPromoteError(err instanceof Error ? err.message : "Paper promotion approval failed.");
      setPromoteState("evaluated");
    } finally {
      promotionApprovalInFlightRef.current = false;
    }
  }, [services, state.selectedRuns, state.canPromote, promotionEval, promotionReview, promoteState]);

  const cancelPromotion = useCallback(() => {
    if (promotionApprovalInFlightRef.current || promoteState === "approving") {
      return;
    }

    promotionRequestId.current += 1;
    setPromoteState("idle");
    setPromotionEval(null);
    setPromotionDecision(null);
    setPromoteError(null);
    setPromotionReview(emptyPromotionReviewDraft);
  }, [promoteState]);

  const updatePromotionReview = useCallback((update: (draft: PromotionReviewDraft) => PromotionReviewDraft) => {
    if (promotionApprovalInFlightRef.current) {
      return;
    }

    setPromotionReview(update);
  }, []);

  const comparisonOverlay = useMemo(() => comparisonCurves ? buildRunComparisonOverlay(comparisonCurves) : null, [comparisonCurves]);

  const unavailable = selectedIds.filter(id => !runs.some(run => run.id === id) &&
    !(linkedSelection.current && linkedRows.current.has(id)));
  const reason = "Remove unavailable candidates before continuing.";
  const blocked = (command: StrategyCommandState) => unavailable.length
    ? { ...command, disabled: true, disabledReason: reason } : command;
  const focusRun = (id: string) => {
    setPreferredFocus(id);
    setInspectedRunId(id);
  };
  return {
    ...state,
    baseline,
    focus,
    unavailable,
    comparisonCurves,
    transferCandidates,
    focusRun,
    selectComparisonRow: focusRun,
    setBaseline: (id: string) => {
      if (activeCommand || !selectedIds.includes(id)) return;
      setPreferredBaseline(id);
      setRunDiff(null);
      setRunDiffLoaded(false);
    },
    evidenceAction: focus ? buildStrategyEvidenceAction(runs.find(run => run.id === focus) ?? null) : state.evidenceAction,
    canCompare: !unavailable.length && state.canCompare,
    canDiff: !unavailable.length && state.canDiff,
    compareCommand: blocked(state.compareCommand),
    diffCommand: blocked(state.diffCommand),
    promoteCommand: blocked(state.promoteCommand),
    selectionNotice: unavailable.length && !linkedSelection.current ? "A selected run left the current library. Remove unavailable candidates to continue." : promoteState === "approving" ? "Wait for the Paper promotion decision before changing the selection." : selectionNotice,
    comparisonOverlay,
    comparisonCurvesLoading,
    clearRunSelection,
    selectedReviewPacket,
    selectedRunProvenance: selectedReviewPacket?.run.providerProvenance ?? null,
    toggleRun,
    openRunDetail,
    closeRunDetail,
    closeRunDetailForKey,
    selectPlotToolView: setActivePlotToolView,
    selectPlotToolViewForKey,
    loadPromotionHistory,
    compareSelectedRuns,
    compareLinkedRuns,
    diffSelectedRuns,
    promoteSelectedRun,
    confirmPromotion,
    cancelPromotion,
    selectRunDetail,
    openRunDetailById,
    selectPromotionHistoryRecord: setSelectedPromotionHistoryId,
    selectDiffPositionChange: setSelectedDiffPositionKey,
    selectDiffParameterChange: setSelectedDiffParameterKey,
    selectPlotStudy: setSelectedPlotStudyId,
    updatePromotionReview
  };
}

export * from "@/screens/strategy-screen.equity-paths.view-model";
export { LINKED_COMPARISON_QUERY_KEY, parseLinkedComparisonRunIds } from "@/screens/strategy-screen.comparison.view-model";

export function buildStrategyRunLibraryState({
  runs,
  plotToolFromApi = null,
  selectedIds,
  inspectedRunId,
  selectedRun,
  selectedRunEvidenceLoop = null,
  selectedRunReplayProvenance = null,
  selectedRunExecutionAssumptions = null,
  selectedRunAcceptanceChecklist = [],
  selectedRunEvidenceStatus = "idle",
  comparison,
  selectedComparisonRowId = null,
  runDiff,
  selectedDiffPositionKey = null,
  selectedDiffParameterKey = null,
  promotionHistory,
  selectedPromotionHistoryId = null,
  comparisonLoaded = false,
  runDiffLoaded = false,
  promotionHistoryLoaded = false,
  activeCommand,
  actionError,
  activePlotToolView = "workspace",
  selectedPlotStudyId = null,
  promoteState = "idle",
  promotionEval = null,
  promotionDecision = null,
  promoteError = null,
  promotionReview = emptyPromotionReviewDraft
}: {
  metrics?: MetricSnapshot[];
  runs: StrategyRunRecord[];
  plotToolFromApi?: StrategyPlotToolPayload | null;
  selectedIds: string[];
  inspectedRunId?: string | null;
  selectedRun: StrategyRunRecord | null;
  selectedRunEvidenceLoop?: StrategyRunEvidenceLoop | null;
  selectedRunReplayProvenance?: StrategyRunReplayProvenance | null;
  selectedRunExecutionAssumptions?: StrategyRunExecutionAssumptions | null;
  selectedRunAcceptanceChecklist?: StrategyRunAcceptanceChecklistItem[];
  selectedRunEvidenceStatus?: StrategyRunEvidenceLoadStatus;
  comparison: RunComparisonRow[];
  selectedComparisonRowId?: string | null;
  runDiff: RunDiff | null;
  selectedDiffPositionKey?: string | null;
  selectedDiffParameterKey?: string | null;
  promotionHistory: PromotionRecord[];
  selectedPromotionHistoryId?: string | null;
  comparisonLoaded?: boolean;
  runDiffLoaded?: boolean;
  promotionHistoryLoaded?: boolean;
  activeCommand: StrategyCommand | null;
  actionError: string | null;
  activePlotToolView?: StrategyPlotToolView;
  selectedPlotStudyId?: string | null;
  promoteState?: PromoteState;
  promotionEval?: PromotionEvaluationResult | null;
  promotionDecision?: PromotionDecisionResult | null;
  promoteError?: string | null;
  promotionReview?: PromotionReviewDraft;
}): StrategyRunLibraryState {
  const selectedRuns = selectedIds
    .map((id) => runs.find((run) => run.id === id))
    .filter((run): run is StrategyRunRecord => run !== undefined);
  const resolvedInspectedRunId = resolveInspectedRunId(runs, inspectedRunId ?? null, selectedRuns);
  const inspectedRun = resolvedInspectedRunId
    ? runs.find((run) => run.id === resolvedInspectedRunId) ?? null
    : null;
  const hasTwoRuns = selectedIds.length === 2;
  const canCompareSelection = selectedIds.length >= 2 && selectedIds.length <= RUN_COMPARE_MAX;
  const hasOneBacktestRun = selectedIds.length === 1 &&
    selectedRuns[0]?.mode === "backtest" &&
    selectedRuns[0]?.status === "Completed";
  const busy = activeCommand !== null;
  const promoteBusy = promoteState === "evaluating" || promoteState === "approving";
  const promotionApprovalForm = buildPromotionApprovalForm({
    evaluation: promotionEval,
    promoteState,
    draft: promotionReview
  });
  const promotionPanel = buildPromotionPanelState({
    promoteState,
    promotionEval,
    promotionDecision
  });
  const runTable = buildRunTable(runs, {
    selectedIds,
    inspectedRunId: resolvedInspectedRunId,
    detailPanelId: STRATEGY_RUN_DETAIL_PANEL_ID
  });
  const runHistorySummary = buildRunHistorySummary(runs);
  const resolvedComparisonRowId = selectedComparisonRowId && selectedIds.includes(selectedComparisonRowId)
    && !comparison.some(row => row.runId === selectedComparisonRowId)
    ? null : resolveSelectedComparisonRunId(comparison, selectedComparisonRowId);
  const comparisonTable = buildComparisonTable(comparison, resolvedComparisonRowId);
  const selectedComparisonRow = resolvedComparisonRowId
    ? comparisonTable.rows.find((row) => row.runId === resolvedComparisonRowId) ?? null
    : null;
  const diffPanel = buildDiffPanel(runDiff, {
    selectedPositionKey: selectedDiffPositionKey,
    selectedParameterKey: selectedDiffParameterKey
  });
  const resolvedPromotionHistoryId = resolveSelectedPromotionHistoryId(promotionHistory, selectedPromotionHistoryId);
  const selectedPromotionHistory = resolvedPromotionHistoryId
    ? promotionHistory.find((record) => record.promotionId === resolvedPromotionHistoryId) ?? null
    : null;
  const promotionHistoryTable = buildPromotionHistoryTable(promotionHistory, resolvedPromotionHistoryId);
  const plotTool = buildPlotToolState(plotToolFromApi, selectedPlotStudyId);
  const resolvedPlotStudyId = plotTool.studies.find((study) => study.detailExpanded)?.id ?? null;
  const selectedPlotStudy = resolvedPlotStudyId
    ? plotTool.studies.find((study) => study.id === resolvedPlotStudyId) ?? null
    : null;
  const comparisonSelection = comparisonItems(selectedIds, selectedRuns, comparison);
  const commandStates = buildStrategyCommandStates({
    selectedRuns: comparisonSelection,
    hasTwoRuns,
    hasOneBacktestRun,
    busy,
    activeCommand,
    promoteState,
    promoteBusy
  });

  return {
    loadingState: buildStrategyLoadingState(),
    runs,
    runTable,
    runHistorySummary,
    plotTool,
    activePlotToolView,
    plotToolTabs: buildPlotToolTabs(activePlotToolView),
    selectedPlotStudyId: resolvedPlotStudyId,
    selectedPlotStudyDetailPanelId: STRATEGY_PLOT_STUDY_DETAIL_PANEL_ID,
    selectedPlotStudyDetail: selectedPlotStudy ? buildPlotStudyDetail(selectedPlotStudy) : null,
    selectedIds,
    selectedRuns,
    comparisonSelection,
    selectedRunDetailPanelId: STRATEGY_RUN_DETAIL_PANEL_ID,
    inspectedRunId: resolvedInspectedRunId,
    inspectedRunDetail: inspectedRun ? buildInlineRunDetail(inspectedRun, STRATEGY_RUN_DETAIL_PANEL_ID) : null,
    selectedRun,
    selectedRunDetail: selectedRun
      ? buildRunDetail(
          selectedRun,
          selectedRunEvidenceLoop,
          selectedRunEvidenceStatus,
          selectedRunAcceptanceChecklist,
          selectedRunReplayProvenance,
          selectedRunExecutionAssumptions)
      : null,
    comparison,
    comparisonTable,
    selectedComparisonRowId: resolvedComparisonRowId,
    selectedComparisonDetailPanelId: STRATEGY_COMPARISON_DETAIL_PANEL_ID,
    selectedComparisonDetail: selectedComparisonRow
      ? buildComparisonDetail(selectedComparisonRow, STRATEGY_COMPARISON_DETAIL_PANEL_ID)
      : null,
    runDiff,
    diffPanel,
    promotionHistory,
    promotionHistoryTable,
    selectedPromotionHistoryId: resolvedPromotionHistoryId,
    selectedPromotionHistoryDetailPanelId: STRATEGY_PROMOTION_HISTORY_DETAIL_PANEL_ID,
    selectedPromotionHistoryDetail: selectedPromotionHistory
      ? buildPromotionHistoryDetail(selectedPromotionHistory, STRATEGY_PROMOTION_HISTORY_DETAIL_PANEL_ID)
      : null,
    showComparisonPanel: comparisonLoaded || comparison.length > 0,
    showDiffPanel: runDiffLoaded || runDiff !== null,
    showPromotionHistoryPanel: promotionHistoryLoaded || promotionHistory.length > 0,
    activeCommand,
    actionError,
    canCompare: canCompareSelection && !busy,
    canDiff: hasTwoRuns && !busy,
    canLoadPromotionHistory: !busy,
    canPromote: hasOneBacktestRun && !busy && !promoteBusy && promoteState !== "done",
    promotionHistoryCommand: commandStates.promotionHistory,
    compareCommand: commandStates.compare,
    diffCommand: commandStates.diff,
    promoteCommand: commandStates.promote,
    promoteState,
    promotionEval,
    promotionPanel,
    promotionDecision,
    showPromotePanel: promoteState !== "idle" || !!promoteError,
    promoteError,
    promotionApprovalForm,
    selectionText: buildSelectionText(comparisonSelection),
    selectionDetail: hasTwoRuns
      ? "Ready to compare or diff the selected run pair."
      : canCompareSelection
        ? `Ready to compare ${selectedIds.length} runs. Diff compares exactly two.`
        : hasOneBacktestRun
          ? "Select Review for paper to evaluate this run for paper trading."
          : `Select two to ${RUN_COMPARE_MAX} runs to compare. Inspect differences requires exactly two.`,
    evidenceAction: buildStrategyEvidenceAction(selectedRuns[0] ?? runs[0] ?? null),
    compareButtonLabel: commandStates.compare.label,
    diffButtonLabel: commandStates.diff.label,
    promotionHistoryButtonLabel: commandStates.promotionHistory.label,
    promoteButtonLabel: commandStates.promote.label,
    statusAnnouncement: buildStrategyStatusAnnouncement({
      activeCommand,
      actionError,
      comparison,
      runDiff,
      promotionHistory,
      comparisonLoaded,
      runDiffLoaded,
      promotionHistoryLoaded
    }),
    selectPlotStudy: () => undefined
  };
}

export function buildStrategyLoadingState(): StrategyLoadingState {
  return {
    role: "status",
    ariaBusy: true,
    ariaLive: "polite",
    titleId: "strategy-loading-title",
    detailId: "strategy-loading-detail",
    title: "Loading Strategy",
    detail: "Waiting for run history, PlotTool state, and promotion evidence.",
    badgeLabel: "Loading",
    routeLabel: "Strategy"
  };
}

export function buildRunHistorySummary(runs: StrategyRunRecord[]): StrategyRunHistorySummaryState {
  const modeCounts = countBy(runs, (run) => run.mode.toLowerCase());
  const engines = distinctFormattedValues(runs.map((run) => run.engine));
  const completedCount = runs.filter((run) => run.status === "Completed").length;
  const liveAdjacentCount = runs.filter((run) => isLiveAdjacentMode(run.mode)).length;
  const backtestCount = modeCounts.get("backtest") ?? 0;
  const paperCount = modeCounts.get("paper") ?? 0;
  const liveCount = modeCounts.get("live") ?? 0;
  const modeCoverageText = `Backtest ${backtestCount}; Paper ${paperCount}; Live ${liveCount}`;
  const engineCoverageText = engines.length > 0
    ? `${engines.length} normalized ${engines.length === 1 ? "engine" : "engines"}: ${engines.join(", ")}`
    : "No normalized engines loaded";
  const liveAdjacentText = `${liveAdjacentCount} paper/live-adjacent ${liveAdjacentCount === 1 ? "run" : "runs"}`;
  const normalizedResultText = runs.length > 0
    ? `${runs.length} retained ${runs.length === 1 ? "run" : "runs"} using the shared strategy-run result model.`
    : "No retained strategy runs loaded.";

  return {
    ariaLabel: "Strategy run history coverage",
    normalizedResultText,
    modeCoverageText,
    liveAdjacentText,
    engineCoverageText,
    cards: [
      {
        id: "total-runs",
        label: "Retained runs",
        value: formatCountValue(runs.length),
        detail: `${formatCountValue(completedCount)} completed`,
        badgeLabel: "Common model",
        badgeVariant: "outline"
      },
      {
        id: "mode-coverage",
        label: "Mode coverage",
        value: `${backtestCount}/${paperCount}/${liveCount}`,
        detail: modeCoverageText,
        badgeLabel: liveAdjacentCount > 0 ? "Live-adjacent" : "Backtest only",
        badgeVariant: liveAdjacentCount > 0 ? "paper" : "research"
      },
      {
        id: "engine-coverage",
        label: "Engine coverage",
        value: formatCountValue(engines.length),
        detail: engineCoverageText,
        badgeLabel: engines.length > 1 ? "Cross-engine" : "Single engine",
        badgeVariant: engines.length > 1 ? "warning" : "outline"
      },
      {
        id: "paper-live",
        label: "Paper/live lineage",
        value: formatCountValue(liveAdjacentCount),
        detail: liveAdjacentText,
        badgeLabel: liveAdjacentCount > 0 ? "Operational" : "Pending",
        badgeVariant: liveAdjacentCount > 0 ? "success" : "warning"
      }
    ]
  };
}

export function buildPromotionPanelState({
  promoteState,
  promotionEval,
  promotionDecision
}: {
  promoteState: PromoteState;
  promotionEval: PromotionEvaluationResult | null;
  promotionDecision: PromotionDecisionResult | null;
}): StrategyPromotionPanelState {
  const evaluation = promotionEval ? buildPromotionEvaluationState(promotionEval) : null;
  const reviewBlockers = promotionEval && promoteState !== "done" ? buildPromotionReviewBlockers(promotionEval) : [];
  const approval = promoteState === "done" && promotionDecision?.success && promotionDecision.newRunId
    ? {
      title: `Paper promotion approved - target run ${promotionDecision.newRunId}`,
      targetRunId: promotionDecision.newRunId,
      detail: `${promotionDecision.reason} Durable promotion ${promotionDecision.promotionId ?? "record"} is retained with audit ${promotionDecision.auditReference ?? "pending"}.`,
      actionLabel: "Open Trading record",
      actionAriaLabel: `Open Trading promotion record for target run ${promotionDecision.newRunId}`,
      actionHref: appendRouteQuery(`${workspacePath("trading")}#promotion-gate-panel`, {
        runId: promotionDecision.newRunId
      })
    }
    : null;

  return {
    panelLabel: "Promotion evaluation",
    statusRole: evaluation?.titleTone === "danger" ? "alert" : "status",
    statusLive: evaluation?.titleTone === "danger" ? "assertive" : "polite",
    evaluation,
    approval,
    reviewBlockers,
    showApprovalForm: (promoteState === "evaluated" || promoteState === "approving") && promotionEval?.isEligible === true
      && reviewBlockers.length === 0,
    showIneligibleDismiss: promoteState === "evaluated" && promotionEval !== null
      && (!promotionEval.isEligible || reviewBlockers.length > 0)
  };
}

/** Input is a fraction of 1 (0.425 -> "42.5%"), not percent units; VALUE_STATE_LABELS.unavailable when missing. */
function formatRatioAsPercent(value: number | null | undefined, digits: number): string {
  return formatRatioAsPercentValue(value, { minimumFractionDigits: digits, maximumFractionDigits: digits, fallback: VALUE_STATE_LABELS.unavailable });
}

export function buildPromotionEvaluationState(
  promotionEval: PromotionEvaluationResult
): StrategyPromotionEvaluationState {
  const title = promotionEval.isEligible ? "Eligible for paper trading" : "Not eligible";
  const selection = promotionEval.selection;
  const blockingReasons = (promotionEval.blockingReasons ?? [])
    .filter((reason) => reason.trim().length > 0)
    .map((reason, index) => ({
      id: `${promotionEval.runId}-blocker-${index}`,
      text: reason
    }));

  return {
    title,
    titleTone: promotionEval.isEligible ? "success" : "danger",
    reason: promotionEval.reason.trim() || "Promotion evaluation returned no reason.",
    metricRows: [
      { id: "sharpe", label: "Sharpe", value: formatNullableNumber(promotionEval.sharpeRatio, 2) },
      ...(selection && selection.trialCount > 1 ? [
        { id: "variants", label: "Variants tried", value: formatNumber(selection.trialCount) },
        { id: "deflated-sharpe", label: "Deflated Sharpe", value: formatRatioAsPercent(selection.deflatedSharpeProbability, 0) }
      ] : []),
      { id: "drawdown", label: "Max DD", value: formatRatioAsPercent(promotionEval.maxDrawdownPercent, 1) },
      { id: "return", label: "Return", value: formatRatioAsPercent(promotionEval.totalReturn, 1) }
    ],
    blockingReasons,
    hasBlockingReasons: blockingReasons.length > 0,
    blockingListLabel: `${title} blocking reasons`
  };
}

export function buildPlotToolTabs(activeView: StrategyPlotToolView): StrategyPlotToolTab[] {
  const tabs: Array<Pick<StrategyPlotToolTab, "id" | "label" | "tabId" | "panelId">> = [
    {
      id: "workspace",
      label: "Workstation",
      tabId: "plottool-workspace-tab",
      panelId: "plottool-workspace-panel"
    },
    {
      id: "statistics",
      label: "Statistics",
      tabId: "plottool-statistics-tab",
      panelId: "plottool-statistics-panel"
    }
  ];

  return tabs.map((tab) => {
    const selected = tab.id === activeView;

    return {
      ...tab,
      selected,
      buttonVariant: selected ? "secondary" : "ghost",
      tabIndex: selected ? 0 : -1,
      ariaLabel: tab.label
    };
  });
}

export function plotToolTabIdForView(view: StrategyPlotToolView): string {
  return `plottool-${view}-tab`;
}

export function nextPlotToolViewForKey(
  currentView: StrategyPlotToolView,
  key: string
): StrategyPlotToolView | null {
  if (key === "ArrowLeft" || key === "ArrowUp") {
    return currentView === "workspace" ? "statistics" : "workspace";
  }

  if (key === "ArrowRight" || key === "ArrowDown") {
    return currentView === "workspace" ? "statistics" : "workspace";
  }

  if (key === "Home") {
    return "workspace";
  }

  if (key === "End") {
    return "statistics";
  }

  return null;
}

export function buildRunTable(
  runs: StrategyRunRecord[],
  options: {
    selectedIds?: string[];
    inspectedRunId?: string | null;
    detailPanelId?: string;
  } = {}
): StrategyResultTableState<StrategyRunTableRow> {
  const selectedIds = options.selectedIds ?? [];
  const inspectedRunId = options.inspectedRunId ?? resolveInspectedRunId(runs, null, []);
  const detailPanelId = options.detailPanelId ?? STRATEGY_RUN_DETAIL_PANEL_ID;
  const nameCounts = countBy(runs, (run) => formatText(run.strategyName));

  return {
    rows: runs.map((run) => {
      const strategyName = formatText(run.strategyName);
      const modeLabel = formatText(run.mode).toUpperCase();
      const statusText = formatText(run.status);
      const selectedForComparison = selectedIds.includes(run.id);
      const performance = strategyPerformance(run);
      const runLabel = (nameCounts.get(strategyName) ?? 0) > 1 ? `${strategyName} (${run.id})` : strategyName;
      const detailExpanded = run.id === inspectedRunId;

      return {
        id: run.id,
        strategyName,
        engineText: formatText(run.engine),
        marketData: strategyRunMarketData(run.reproducibility),
        mode: run.mode,
        modeBadgeVariant: modeBadgeVariantFor(run.mode),
        modeLabel,
        statusText,
        pnlText: performance.pnl,
        returnText: performance.totalReturn,
        sharpeText: performance.sharpe,
        lastUpdatedText: formatText(run.lastUpdated),
        selectedForComparison,
        detailPanelId,
        detailExpanded,
        rowAriaLabel: `${strategyName}: ${statusText}, ${modeLabel}, P&L ${performance.pnl}, Return ${performance.totalReturn}, Sharpe ${performance.sharpe}.`,
        rowSelectAriaLabel: `Inspect ${runLabel} run detail`,
        selectAriaLabel: `${selectedForComparison ? "Remove" : "Select"} ${runLabel} for compare and diff`,
        openDetailLabel: `Open ${strategyName} run detail`,
        raw: run
      };
    }),
    hasRows: runs.length > 0,
    caption: "Strategy runs available for compare, diff, and detail review.",
    emptyText: "No strategy runs available. Start a backtest or paper session, then refresh Strategy."
  };
}

// PlotTool has one observation sheet for its active study. A different notebook can
// still be inspected, but must never inherit that sheet or any statistics from it.
export function buildPlotToolState(
  payload: StrategyPlotToolPayload | null,
  selectedStudyId: string | null = null
): StrategyPlotToolState {
  const status = payload?.analyticsEvidenceStatus;
  const demo = status === "Illustrative" && import.meta.env.DEV && import.meta.env.VITE_MERIDIAN_DEV_MODE === "fixture-only";
  const trusted = status === "Retained" || demo;
  const catalog = readPlotRows(trusted ? payload?.studies : null,
    ["id", "title", "subtitle", "statusText", "statusBadgeLabel", "metricText", "noteText"]);
  const studies = catalog.map((study) => ({
    ...study,
    isActive: study.isActive === true,
    statusBadgeVariant: badgeVariantForMode(study.statusBadgeLabel)
  }));
  const selected = resolveSelectedPlotStudyId(studies, selectedStudyId);
  const active = studies.filter((study) => study.isActive);
  const scoped = active.length === 1 && active[0].id === selected;
  const statistics = readPlotStatistics(scoped ? payload?.statistics : null);
  const available = statistics.sampleTable.hasRows || statistics.distributionBars.length > 0;
  // placeholder-vocabulary-ignore: server analytics evidence status enum.
  const missingStatus = !payload || status === "Unavailable" || trusted ? "Unavailable" : "Unverified";

  return {
    analyticsEvidenceStatus: demo ? "Illustrative" : available ? "Retained" : missingStatus,
    studies: buildPlotStudyRows(studies, selected),
    workspace: {
      statusBadgeLabel: demo ? "Simulated observations" : available ? "Retained analytics" : VALUE_STATE_LABELS.unavailable,
      statusBadgeVariant: "outline",
      notebookToolbarItems: buildPlotNotebookToolbarItems(studies, selected)
    },
    statistics
  };
}

// Workspace.points only carries SVG positions. Neither position nor array order
// identifies an observation. Only use the timed records on the source sheet.
function readPlotStatistics(input: unknown): StrategyPlotStatisticsState {
  const source = plotRecord(input);
  const rows = readPlotRows(source.sampleRows, ["id", "timestamp", "spreadText", "impliedVolText", "zScoreText", "signalText"]);
  const samples = rows.every((row) => !isUnavailableLabel(row.timestamp.trim()))
    ? rows.map((row) => ({ ...row, tone: plotTone(row.tone) })) : [];
  const bars = source.distributionBars;
  const distributionBars = Array.isArray(bars) && bars.every((bar) => Number.isSafeInteger(bar) && bar >= 0) ? bars : [];
  const regression = plotRecord(source.regression);
  const hasSamples = samples.length > 0;
  const hasDistribution = distributionBars.length > 0;
  return {
    summaryTiles: hasSamples
      ? readPlotRows(source.summaryTiles, ["id", "label", "value", "detail"]).map((tile) => ({ ...tile, tone: plotTone(tile.tone) }))
      : [],
    distributionBars,
    distributionSummary: hasDistribution && typeof source.distributionSummary === "string" ? source.distributionSummary : "",
    distributionFootnote: hasDistribution && typeof source.distributionFootnote === "string" ? source.distributionFootnote : "",
    momentsTable: buildPlotToolMomentsTable(hasSamples ? readPlotRows(source.moments, ["id", "label", "value", "benchmark"]) : []),
    regression: hasSamples && typeof regression.equation === "string" && !isUnavailableLabel(regression.equation.trim())
      ? { equation: regression.equation, detailItems: Array.isArray(regression.detailItems)
        ? regression.detailItems.filter((item) => typeof item === "string") : [] }
      : null,
    sampleTable: buildPlotToolSampleTable(samples)
  };
}

function plotRecord(value: unknown): Record<string, unknown> {
  return value && typeof value === "object" ? value as Record<string, unknown> : {};
}

function plotTone(value: unknown): StrategyPlotSampleRow["tone"] {
  return value === "success" || value === "danger" || value === "warning" ? value : "default";
}

// The API's study and statistics arrays are untyped on the browser boundary.
// Reject an ambiguous set as a whole instead of claiming partial rows are complete.
function readPlotRows<Key extends string>(input: unknown, fields: Key[]) {
  if (!Array.isArray(input)) return [];
  const ids = new Set<string>();
  const rows = input.map(plotRecord);
  const valid = rows.every((row): row is Record<string, unknown> & Record<Key, string> => {
    if (typeof row.id !== "string" || !row.id.trim() || ids.has(row.id)) return false;
    ids.add(row.id);
    return fields.every((key) => typeof row[key] === "string");
  });
  return valid ? rows : [];
}

export function buildPlotStudyRows(
  studies: PlotStudy[],
  selectedStudyId: string | null = resolveSelectedPlotStudyId(studies, null)
): StrategyPlotStudyItem[] {
  return studies.map((study) => {
    const title = formatText(study.title);
    const statusText = formatText(study.statusText);
    const metricText = formatText(study.metricText);
    const detailExpanded = study.id === selectedStudyId;

    return {
      ...study,
      title,
      subtitle: formatText(study.subtitle),
      statusText,
      statusBadgeLabel: formatText(study.statusBadgeLabel).toUpperCase(),
      statusBadgeVariant: study.statusBadgeVariant ?? badgeVariantForMode(study.statusBadgeLabel),
      metricText,
      noteText: formatOptionalNotes(study.noteText),
      detailPanelId: STRATEGY_PLOT_STUDY_DETAIL_PANEL_ID,
      detailExpanded,
      ariaLabel: `${title} PlotTool study. ${statusText}. ${metricText}.`,
      rowSelectAriaLabel: `Inspect ${title} PlotTool study detail`
    };
  });
}

export function buildPlotStudyDetail(study: StrategyPlotStudyItem): StrategyPlotStudyDetailState {
  return {
    id: study.id,
    panelId: STRATEGY_PLOT_STUDY_DETAIL_PANEL_ID,
    ariaLabel: `Selected PlotTool study detail for ${study.title}`,
    eyebrow: "Selected notebook",
    title: study.title,
    subtitle: study.subtitle,
    description: `${study.statusText} study. ${study.noteText}`,
    statusLabel: study.statusBadgeLabel,
    statusVariant: study.statusBadgeVariant,
    fields: [
      { label: "Study ID", value: study.id },
      { label: "Status", value: study.statusText },
      { label: "Metric", value: study.metricText },
      { label: "Notebook", value: study.isActive ? "Active PlotTool notebook" : "Other notebook" },
      { label: "Operator note", value: study.noteText }
    ]
  };
}

export function buildPlotNotebookToolbarItems(
  studies: PlotStudy[],
  selectedStudyId: string | null = resolveSelectedPlotStudyId(studies, null)
): StrategyToolbarItem[] {
  const selectedStudy = selectedStudyId
    ? studies.find((study) => study.id === selectedStudyId) ?? null
    : null;

  return [
    { id: "count", label: "Notebook set", value: formatCountValue(studies.length) },
    { id: "selected", label: "Selected", value: selectedStudy ? formatText(selectedStudy.title) : "None", active: selectedStudy !== null },
    { id: "lane", label: "Workspace", value: "Strategy" }
  ];
}

function resolveSelectedPlotStudyId(
  studies: PlotStudy[],
  selectedStudyId: string | null
): string | null {
  if (studies.length === 0) {
    return null;
  }

  if (selectedStudyId !== null) {
    return studies.some((study) => study.id === selectedStudyId) ? selectedStudyId : null;
  }

  return studies.find((study) => study.isActive)?.id ?? studies[0].id;
}

export function buildPlotToolMomentsTable(
  moments: StrategyPlotMomentRow[]
): StrategyResultTableState<StrategyPlotMomentRow> {
  return {
    rows: moments,
    hasRows: moments.length > 0,
    caption: "PlotTool moments for the selected study.",
    emptyText: "No PlotTool moments are available for the active strategy context."
  };
}

export function buildPlotToolSampleTable(
  samples: StrategyPlotSampleRow[]
): StrategyResultTableState<StrategyPlotSampleRow> {
  return {
    rows: samples,
    hasRows: samples.length > 0,
    caption: "Recent PlotTool observations with spread, implied volatility, z-score, and signal.",
    emptyText: "No PlotTool observation rows are available for the active strategy context."
  };
}

export function buildComparisonTable(
  comparison: RunComparisonRow[],
  selectedRunId: string | null = null
): StrategyResultTableState<StrategyComparisonTableRow> {
  const resolvedSelectedRunId = resolveSelectedComparisonRunId(comparison, selectedRunId);
  const nameCounts = countBy(comparison, (row) => formatText(row.strategyName));
  return {
    rows: comparison.map((row) => {
      const name = formatText(row.strategyName);
      const label = (nameCounts.get(name) ?? 0) > 1 ? `${name} (${row.runId})` : name;
      return buildComparisonRow(row, resolvedSelectedRunId, STRATEGY_COMPARISON_DETAIL_PANEL_ID, label);
    }),
    hasRows: comparison.length > 0,
    caption: "Run comparison evidence returned by the workstation API.",
    emptyText: "No comparison rows returned for the selected runs."
  };
}

export function buildComparisonRow(
  row: RunComparisonRow,
  selectedRunId: string | null = null,
  detailPanelId: string = STRATEGY_COMPARISON_DETAIL_PANEL_ID,
  strategyName = formatText(row.strategyName)
): StrategyComparisonTableRow {
  const modeText = titleCase(formatText(row.mode));
  const statusText = formatText(row.status);
  const { text: netPnlText, exact: pnl } = runMoney(row.netPnlValue);
  const { text: totalReturnText, exact: ratio } = runReturn(row.totalReturnValue, row.totalReturn);
  const maxDrawdownText = formatRunAmount(row.maxDrawdown);
  const { sharpe: sharpeRatioText, sharpeMethodology } = retainedSharpe(row.sharpeRatio, row.sharpeMethodology);
  const fillCountText = Number.isFinite(row.fillCount) ? formatCountValue(row.fillCount) : VALUE_STATE_LABELS.unavailable;
  const promotionStateText = formatPromotionState(row.promotionState);
  const evidenceText = buildComparisonEvidenceText(row);
  const artifactCompletenessText = formatArtifactCompleteness(row.artifactCompleteness);
  const warningText = formatCompatibilityWarnings(row.compatibilityWarnings);

  return {
    runId: row.runId,
    strategyName,
    equityText: `Equity ${formatRunAmount(row.finalEquity)}`,
    modeText,
    modeBadgeVariant: badgeVariantForMode(row.mode),
    statusText,
    statusBadgeVariant: badgeVariantForStatus(row.status),
    netPnlText,
    netPnlTone: toneForExact(pnl),
    totalReturnText,
    totalReturnTone: toneForExact(ratio, row.totalReturnValue === undefined ? row.totalReturn : null),
    maxDrawdownText,
    maxDrawdownTone: "muted",
    sharpeRatioText,
    sharpeMethodology: sharpeMethodology ?? undefined,
    fillCountText,
    promotionStateText,
    evidenceText,
    artifactCompletenessText,
    warningText,
    detailPanelId,
    detailExpanded: selectedRunId === row.runId,
    rowSelectAriaLabel: `Inspect ${strategyName} comparison evidence`,
    ariaLabel: `${strategyName}: ${statusText}; net P&L ${netPnlText}, max drawdown ${maxDrawdownText} in run units; return ${totalReturnText}; Sharpe ${sharpeRatioText}; promotion ${promotionStateText}; ${evidenceText}. ${artifactCompletenessText}. ${warningText}.`
  };
}

export function buildComparisonDetail(
  row: StrategyComparisonTableRow,
  panelId: string = STRATEGY_COMPARISON_DETAIL_PANEL_ID
): StrategyComparisonDetailState {
  return {
    id: row.runId,
    panelId,
    ariaLabel: `Selected comparison evidence for ${row.strategyName}`,
    eyebrow: "Comparison evidence",
    title: row.strategyName,
    subtitle: row.runId,
    description: `${row.statusText} ${row.modeText} run with ${row.promotionStateText.toLowerCase()} promotion status.`,
    statusLabel: row.statusText,
    statusVariant: row.statusBadgeVariant,
    fields: [
      { label: "Mode", value: row.modeText },
      { label: "Final equity (run units)", value: row.equityText.replace(/^Equity\s+/, "") },
      { label: "Net P&L (run units)", value: row.netPnlText },
      { label: "Return", value: row.totalReturnText },
      { label: "Max drawdown (run units)", value: row.maxDrawdownText },
      { label: "Sharpe", value: row.sharpeRatioText },
      ...(row.sharpeMethodology ? [{ label: "Sharpe method", value: row.sharpeMethodology }] : []),
      { label: "Fills", value: row.fillCountText },
      { label: "Promotion", value: row.promotionStateText },
      { label: "Evidence", value: row.evidenceText },
      { label: "Artifacts", value: row.artifactCompletenessText },
      { label: "Warnings", value: row.warningText }
    ]
  };
}

export function buildDiffPanel(
  runDiff: RunDiff | null,
  options: {
    selectedPositionKey?: string | null;
    selectedParameterKey?: string | null;
  } = {}
): StrategyDiffPanelState {
  if (!runDiff) {
    return {
      title: "Position & parameter diff",
      description: "No run diff has been loaded for the selected pair.",
      ariaLabel: "Strategy run diff result is empty",
      summaryLabel: "Run diff metric summary",
      metadataSummary: "No strategy version or engine context loaded.",
      compatibilityLevel: "Unknown",
      lineageRelation: "Unknown",
      metrics: [],
      compatibilityWarnings: [],
      artifactCompletenessSummary: "No artifact completeness loaded.",
      unresolvedPositions: [],
      positionChanges: [],
      parameterChanges: [],
      positionTable: {
        rows: [],
        hasRows: false,
        caption: "Position changes returned by the Strategy diff command.",
        emptyText: "No position diff result is available."
      },
      parameterTable: {
        rows: [],
        hasRows: false,
        caption: "Parameter changes returned by the Strategy diff command.",
        emptyText: "No parameter diff result is available."
      },
      selectedPositionKey: null,
      selectedParameterKey: null,
      selectedPositionDetailPanelId: STRATEGY_DIFF_POSITION_DETAIL_PANEL_ID,
      selectedParameterDetailPanelId: STRATEGY_DIFF_PARAMETER_DETAIL_PANEL_ID,
      selectedPositionDetail: null,
      selectedParameterDetail: null,
      positionsComparable: false,
      positionSectionLabel: "Position changes",
      parameterSectionLabel: "Parameter changes",
      positionListLabel: "No position diff rows",
      parameterListLabel: "No parameter diff rows",
      hasPositionChanges: false,
      hasParameterChanges: false,
      positionEmptyText: "No position diff result is available.",
      parameterEmptyText: "No parameter diff result is available.",
      assumptionChanges: [],
      assumptionSummary: "No run diff has been loaded."
    };
  }

  const positionsComparable = hasBothPortfolioSnapshots(runDiff);
  const positionEmptyText = positionsComparable
    ? runDiff.unresolvedPositions?.length ? "No unambiguous position changes returned." : "No position changes returned for this diff."
    : "Position comparison unavailable. Both runs need a retained portfolio snapshot.";
  const positionChanges = (positionsComparable ? [
    ...runDiff.addedPositions,
    ...runDiff.removedPositions,
    ...runDiff.modifiedPositions
  ] : []).map((item) => buildPositionDiffRow(item, options.selectedPositionKey));
  const parameterChanges = runDiff.parameterChanges.map((item) => buildParameterDiffRow(item, options.selectedParameterKey));
  const selectedPositionKey = resolveSelectedDiffKey(positionChanges, options.selectedPositionKey);
  const selectedParameterKey = resolveSelectedDiffKey(parameterChanges, options.selectedParameterKey);
  const selectedPositionRows = positionChanges.map((row) => ({
    ...row,
    detailExpanded: row.key === selectedPositionKey
  }));
  const selectedParameterRows = parameterChanges.map((row) => ({
    ...row,
    detailExpanded: row.key === selectedParameterKey
  }));
  const selectedPosition = selectedPositionKey
    ? selectedPositionRows.find((row) => row.key === selectedPositionKey) ?? null
    : null;
  const selectedParameter = selectedParameterKey
    ? selectedParameterRows.find((row) => row.key === selectedParameterKey) ?? null
    : null;

  return {
    title: "Position & parameter diff",
    description: `${runDiff.baseStrategyName} compared with ${runDiff.targetStrategyName}. Monetary differences use reported amounts. Verify both runs use the same currency before interpreting them.`,
    ariaLabel: `Strategy run diff for ${runDiff.baseStrategyName} and ${runDiff.targetStrategyName}`,
    summaryLabel: "Run diff metric summary",
    metadataSummary: buildRunDiffMetadataSummary(runDiff),
    compatibilityLevel: formatText(runDiff.compatibilityLevel),
    lineageRelation: formatText(runDiff.lineageRelation),
    metrics: buildDiffMetricRows(runDiff.metrics),
    compatibilityWarnings: runDiff.compatibilityWarnings ?? [],
    artifactCompletenessSummary: buildRunDiffArtifactCompletenessSummary(runDiff),
    unresolvedPositions: runDiff.unresolvedPositions ?? [],
    positionChanges: selectedPositionRows,
    parameterChanges: selectedParameterRows,
    positionTable: {
      rows: selectedPositionRows,
      hasRows: selectedPositionRows.length > 0,
      caption: "Position changes returned by the Strategy diff command. Select a row to inspect base and target exposure.",
      emptyText: positionEmptyText
    },
    parameterTable: {
      rows: selectedParameterRows,
      hasRows: selectedParameterRows.length > 0,
      caption: "Parameter changes returned by the Strategy diff command. Select a row to inspect base and target values.",
      emptyText: "No parameter changes returned for this diff."
    },
    selectedPositionKey,
    selectedParameterKey,
    selectedPositionDetailPanelId: STRATEGY_DIFF_POSITION_DETAIL_PANEL_ID,
    selectedParameterDetailPanelId: STRATEGY_DIFF_PARAMETER_DETAIL_PANEL_ID,
    selectedPositionDetail: selectedPosition ? buildPositionDiffDetail(selectedPosition) : null,
    selectedParameterDetail: selectedParameter ? buildParameterDiffDetail(selectedParameter) : null,
    positionsComparable,
    positionSectionLabel: !positionsComparable ? "Position comparison unavailable" : `${positionChanges.length} position ${positionChanges.length === 1 ? "change" : "changes"} returned`,
    parameterSectionLabel: `${parameterChanges.length} parameter ${parameterChanges.length === 1 ? "change" : "changes"} returned`,
    positionListLabel: "Position diff rows",
    parameterListLabel: "Parameter diff rows",
    hasPositionChanges: positionChanges.length > 0,
    hasParameterChanges: parameterChanges.length > 0,
    positionEmptyText,
    parameterEmptyText: "No parameter changes returned for this diff.",
    assumptionChanges: runDiff.assumptionChanges ?? [],
    assumptionSummary: describeAssumptionChanges(runDiff.assumptionChanges)
  };
}

function hasBothPortfolioSnapshots(diff: RunDiff): boolean {
  return diff.baseArtifactCompleteness?.hasPortfolio === true && diff.targetArtifactCompleteness?.hasPortfolio === true;
}

/** Never reports "same assumptions" unless both runs recorded them and nothing differs. */
export function describeAssumptionChanges(changes: RunDiff["assumptionChanges"]): string {
  if (changes == null) {
    return "Cost and fill assumptions are unavailable for at least one run, so differences cannot be shown or ruled out.";
  }

  if (changes.length === 0) {
    return "Both runs used the same cost and fill assumptions.";
  }

  return `${changes.length} cost and fill ${changes.length === 1 ? "setting differs" : "settings differ"} between the runs.`;
}

function formatRunAmount(value: number | null | undefined, signed = false): string {
  return formatNumber(value, { signed, maximumFractionDigits: 12, fallback: VALUE_STATE_LABELS.unavailable });
}

function buildDiffMetricRows(metrics: MetricsDiff): StrategyDiffMetricRow[] {
  const { text: netPnlValue, exact: pnlDelta } = runMoney(metrics.netPnlDeltaValue, "NetPnlDelta");
  const { text: returnValue, exact: returnDelta } = runReturn(metrics.totalReturnDeltaValue, metrics.totalReturnDelta, "TotalReturnDelta");
  const fillValue = formatCountValue(metrics.fillCountDelta, { signed: true, fallback: VALUE_STATE_LABELS.unavailable });
  const finalEquityValue = formatRunAmount(metrics.finalEquityDelta ?? null, true);
  const drawdownValue = formatRunAmount(metrics.maxDrawdownDelta ?? null, true);
  const sharpeValue = formatNumber(metrics.sharpeRatioDelta ?? null, { signed: true, minimumFractionDigits: 3, maximumFractionDigits: 3, fallback: VALUE_STATE_LABELS.unavailable });

  return [
    {
      id: "net-pnl-delta",
      label: "Net P&L delta",
      value: netPnlValue,
      tone: toneForExact(pnlDelta),
      ariaLabel: `Net P&L delta ${netPnlValue}. Base ${runMoney(metrics.baseNetPnlValue).text}. Target ${runMoney(metrics.targetNetPnlValue).text}.`
    },
    {
      id: "return-delta",
      label: "Return delta",
      value: returnValue,
      tone: toneForExact(returnDelta, metrics.totalReturnDeltaValue === undefined ? metrics.totalReturnDelta : null),
      ariaLabel: `Return delta ${returnValue}. Base ${runReturn(metrics.baseTotalReturnValue, metrics.baseTotalReturn).text}. Target ${runReturn(metrics.targetTotalReturnValue, metrics.targetTotalReturn).text}.`
    },
    {
      id: "fill-delta",
      label: "Fill delta",
      value: fillValue,
      tone: "muted",
      ariaLabel: `Fill count delta ${fillValue}.`
    },
    {
      id: "final-equity-delta",
      label: "Final equity delta",
      value: finalEquityValue,
      tone: toneForSignedValue(metrics.finalEquityDelta ?? null),
      ariaLabel: `Final equity delta ${finalEquityValue}. Base ${formatRunAmount(metrics.baseFinalEquity ?? null)}. Target ${formatRunAmount(metrics.targetFinalEquity ?? null)}.`
    },
    {
      id: "drawdown-delta",
      label: "Drawdown delta",
      value: drawdownValue,
      tone: toneForDrawdownDelta(metrics.maxDrawdownDelta ?? null),
      ariaLabel: `Max drawdown delta ${drawdownValue}. Base ${formatRunAmount(metrics.baseMaxDrawdown ?? null)}. Target ${formatRunAmount(metrics.targetMaxDrawdown ?? null)}.`
    },
    {
      id: "sharpe-delta",
      label: "Sharpe delta",
      value: sharpeValue,
      tone: toneForSignedValue(metrics.sharpeRatioDelta ?? null),
      ariaLabel: `Sharpe ratio delta ${sharpeValue}. Base ${formatNullableNumber(metrics.baseSharpeRatio ?? null, 3)}. Target ${formatNullableNumber(metrics.targetSharpeRatio ?? null, 3)}.`
    }
  ];
}

function buildPositionDiffRow(
  item: PositionDiffEntry,
  selectedKey: string | null | undefined = null
): StrategyDiffChangeRow {
  const symbolText = formatText(item.symbol);
  const changeTypeText = formatText(item.changeType);
  const key = `${symbolText}-${changeTypeText}`;
  const baseQuantity = item.baseObservation?.quantity ?? item.baseQuantity;
  const targetQuantity = item.targetObservation?.quantity ?? item.targetQuantity;
  const baseAbsent = item.changeType === "Added";
  const targetAbsent = item.changeType === "Removed";
  const baseQuantityText = baseAbsent ? "Absent" : formatPositionQuantity(baseQuantity, item.baseObservation?.quantityUnit);
  const targetQuantityText = targetAbsent ? "Absent" : formatPositionQuantity(targetQuantity, item.targetObservation?.quantityUnit);
  const quantityText = `${baseQuantityText} → ${targetQuantityText}`;
  const basePnlText = baseAbsent ? "Absent" : formatPositionEvidence(item.baseObservation?.totalPnl ?? item.basePnl);
  const targetPnlText = targetAbsent ? "Absent" : formatPositionEvidence(item.targetObservation?.totalPnl ?? item.targetPnl);
  const pnlText = `${basePnlText} → ${targetPnlText}`;

  return {
    key,
    evidence: item,
    symbolText,
    changeTypeText,
    baseQuantityText,
    targetQuantityText,
    quantityText,
    basePnlText,
    targetPnlText,
    pnlText,
    text: `${symbolText} ${changeTypeText}`,
    badgeVariant: badgeVariantForPositionChange(item.changeType),
    ariaLabel: `${symbolText} ${changeTypeText}. Quantity ${baseQuantityText} to ${targetQuantityText}. Reported P&L ${basePnlText} to ${targetPnlText}.`,
    rowSelectAriaLabel: `Inspect ${symbolText} ${changeTypeText.toLowerCase()} position diff`,
    detailPanelId: STRATEGY_DIFF_POSITION_DETAIL_PANEL_ID,
    detailExpanded: key === selectedKey
  };
}

function buildParameterDiffRow(
  item: ParameterDiff,
  selectedKey: string | null | undefined = null
): StrategyParameterChangeRow {
  const key = formatText(item.key);
  const baseValueText = formatText(item.baseValue);
  const targetValueText = formatText(item.targetValue);
  const valueText = `${baseValueText} → ${targetValueText}`;

  return {
    key,
    baseValueText,
    targetValueText,
    valueText,
    ariaLabel: `${key} changed from ${baseValueText} to ${targetValueText}.`,
    rowSelectAriaLabel: `Inspect ${key} parameter diff`,
    detailPanelId: STRATEGY_DIFF_PARAMETER_DETAIL_PANEL_ID,
    detailExpanded: key === selectedKey
  };
}

function resolveSelectedDiffKey<T extends { key: string }>(
  rows: T[],
  selectedKey: string | null | undefined
): string | null {
  if (selectedKey && rows.some((row) => row.key === selectedKey)) {
    return selectedKey;
  }

  return rows[0]?.key ?? null;
}

function buildParameterDiffDetail(row: StrategyParameterChangeRow): StrategyDiffDetailState {
  return {
    id: row.key,
    panelId: STRATEGY_DIFF_PARAMETER_DETAIL_PANEL_ID,
    ariaLabel: `Selected parameter diff detail for ${row.key}`,
    eyebrow: "Selected parameter",
    title: row.key,
    subtitle: row.valueText,
    description: `${row.key} changed between the base and target Strategy runs.`,
    statusLabel: "Changed",
    statusVariant: "warning",
    fields: [
      { label: "Base value", value: row.baseValueText },
      { label: "Target value", value: row.targetValueText },
      { label: "Delta", value: row.valueText }
    ]
  };
}

function badgeVariantForPositionChange(changeType: PositionDiffEntry["changeType"]): StrategyDiffBadgeVariant {
  if (changeType === "Added") {
    return "success";
  }

  if (changeType === "Removed") {
    return "danger";
  }

  return "warning";
}

export function buildPromotionHistoryTable(
  promotionHistory: PromotionRecord[],
  selectedPromotionId = resolveSelectedPromotionHistoryId(promotionHistory, null)
): StrategyResultTableState<StrategyPromotionHistoryRow> {
  return {
    rows: promotionHistory.map((record) => buildPromotionHistoryRow(record, selectedPromotionId)),
    hasRows: promotionHistory.length > 0,
    caption: "Promotion history decisions returned for Strategy runs. Select a row to inspect gate evidence.",
    emptyText: "No promotion history records returned."
  };
}

function buildPromotionHistoryRow(
  record: PromotionRecord,
  selectedPromotionId: string | null
): StrategyPromotionHistoryRow {
  const strategyName = formatText(record.strategyName);
  const strategyIdText = formatText(record.strategyId);
  const source = formatText(record.sourceRunType);
  const target = formatText(record.targetRunType);
  const routeText = `${source} to ${target}`;
  const decisionText = formatPromotionDecision(record);
  const qualifyingSharpeText = formatNullableNumber(record.qualifyingSharpe, 3);
  const qualifyingMaxDrawdownText = formatRatioAsPercent(record.qualifyingMaxDrawdownPercent, 1);
  const qualifyingTotalReturnText = formatRatioAsPercent(record.qualifyingTotalReturn, 1);
  const promotedAtText = formatText(record.promotedAt);
  const detailExpanded = record.promotionId === selectedPromotionId;

  return {
    promotionId: record.promotionId,
    strategyIdText,
    strategyName,
    qualifyingSharpeText,
    qualifyingMaxDrawdownText,
    qualifyingTotalReturnText,
    routeText,
    decisionText,
    promotedAtText,
    detailPanelId: STRATEGY_PROMOTION_HISTORY_DETAIL_PANEL_ID,
    detailExpanded,
    ariaLabel: `${strategyName}: ${routeText}; decision ${decisionText}; Sharpe ${qualifyingSharpeText}; max drawdown ${qualifyingMaxDrawdownText}; return ${qualifyingTotalReturnText}; promoted ${promotedAtText}.`,
    rowSelectAriaLabel: `Inspect ${strategyName} promotion decision`,
    raw: record
  };
}

export function buildPromotionHistoryDetail(
  record: PromotionRecord,
  panelId = STRATEGY_PROMOTION_HISTORY_DETAIL_PANEL_ID
): StrategyPromotionHistoryDetailState {
  const strategyName = formatText(record.strategyName);
  const source = formatText(record.sourceRunType);
  const target = formatText(record.targetRunType);
  const decisionText = formatPromotionDecision(record);
  const approvedBy = formatText(record.approvedBy);
  const auditReference = formatText(record.auditReference);
  const reason = formatOptionalPromotionReason(record.approvalReason ?? record.reviewNotes ?? null);

  return {
    id: record.promotionId,
    panelId,
    ariaLabel: `Selected promotion decision detail for ${strategyName}`,
    eyebrow: "Selected promotion",
    title: strategyName,
    subtitle: `${source} to ${target} - ${formatText(record.promotedAt)}`,
    description: `${decisionText} promotion decision with ${reason}`,
    statusLabel: target.toUpperCase(),
    statusVariant: badgeVariantForPromotionTarget(record.targetRunType),
    fields: [
      { label: "Promotion ID", value: formatText(record.promotionId) },
      { label: "Strategy ID", value: formatText(record.strategyId) },
      { label: "Source run", value: formatText(record.sourceRunId ?? record.runId ?? null) },
      { label: "Target run", value: formatText(record.targetRunId ?? null) },
      { label: "Decision", value: decisionText },
      { label: "Sharpe", value: formatNullableNumber(record.qualifyingSharpe, 3) },
      { label: "Max drawdown", value: formatRatioAsPercent(record.qualifyingMaxDrawdownPercent, 1) },
      { label: "Total return", value: formatRatioAsPercent(record.qualifyingTotalReturn, 1) },
      { label: "Approved by", value: approvedBy },
      ...(record.checklistReviews ?? []).map((review) => ({
        label: humanizePromotionItem(review.item),
        value: [review.note, review.evidenceReference].filter(Boolean).join(" · ") || "Confirmed without evidence"
      })),
      ...(record.disclosures ?? []).map((disclosure) => ({
        label: disclosure.title,
        value: `${disclosure.detail}${!disclosure.requiresAcknowledgement ? ""
          : record.acknowledgedDisclosures?.includes(disclosure.id) ? " Acknowledged." : " Not acknowledged."}`
      })),
      { label: "Audit ref", value: auditReference }
    ]
  };
}

function resolveSelectedPromotionHistoryId(
  promotionHistory: PromotionRecord[],
  selectedPromotionId: string | null
): string | null {
  if (promotionHistory.length === 0) {
    return null;
  }

  if (selectedPromotionId && promotionHistory.some((record) => record.promotionId === selectedPromotionId)) {
    return selectedPromotionId;
  }

  return promotionHistory[0].promotionId;
}

function resolveSelectedComparisonRunId(
  comparison: RunComparisonRow[],
  selectedRunId: string | null
): string | null {
  if (comparison.length === 0) {
    return null;
  }

  if (selectedRunId && comparison.some((row) => row.runId === selectedRunId)) {
    return selectedRunId;
  }

  return comparison[0].runId;
}

function formatPromotionDecision(record: PromotionRecord): string {
  const decision = record.decision?.trim();
  if (decision) {
    return decision;
  }

  const target = record.targetRunType.trim().toLowerCase();
  if (target === "live") {
    return "Approved for live";
  }

  if (target === "paper") {
    return "Approved for paper";
  }

  return "Promotion approved";
}

function badgeVariantForPromotionTarget(targetRunType: string): StrategyPromotionHistoryBadgeVariant {
  const target = targetRunType.trim().toLowerCase();
  if (target === "live") {
    return "live";
  }

  if (target === "paper") {
    return "paper";
  }

  if (target === "backtest" || target === "research") {
    return "research";
  }

  return "outline";
}

function formatOptionalPromotionReason(value: string | null | undefined): string {
  const trimmed = value?.trim();
  return trimmed && trimmed.length > 0 ? trimmed : "No approval reason was recorded.";
}

function performanceFields(run: StrategyRunRecord) {
  const performance = strategyPerformance(run);
  return [
    { id: "pnl", label: "P&L", value: performance.pnl },
    { id: "return", label: "Return", value: performance.totalReturn },
    { id: "sharpe", label: "Sharpe", value: performance.sharpe },
    ...(performance.sharpeMethodology ? [{ id: "sharpe-method", label: "Sharpe method", value: performance.sharpeMethodology }] : [])
  ];
}

export function buildRunDetail(
  run: StrategyRunRecord,
  evidenceLoop: StrategyRunEvidenceLoop | null = null,
  evidenceStatus: StrategyRunEvidenceLoadStatus = "idle",
  acceptanceChecklist: StrategyRunAcceptanceChecklistItem[] = [],
  replayProvenance: StrategyRunReplayProvenance | null = null,
  executionAssumptions: StrategyRunExecutionAssumptions | null = null
): StrategyRunDetailState {
  const title = formatText(run.strategyName);
  const modeLabel = formatText(run.mode).toUpperCase();
  const statusText = formatText(run.status);
  const acceptanceCriteria = (evidenceLoop?.operatorAcceptanceCriteria ?? [])
    .map((criterion) => criterion.trim())
    .filter((criterion, index, criteria) => criterion.length > 0 && criteria.indexOf(criterion) === index);
  const acceptanceCriteriaStatus = evidenceStatus === "ready" && acceptanceCriteria.length === 0
    ? "unavailable"
    : evidenceStatus;
  const acceptanceCriteriaMessage = acceptanceCriteriaStatus === "loading"
    ? "Loading operator acceptance criteria."
    : acceptanceCriteriaStatus === "ready"
      ? `${acceptanceCriteria.length} required operator acceptance ${acceptanceCriteria.length === 1 ? "criterion" : "criteria"}. These are requirements, not recorded acceptance decisions.`
      : "No operator acceptance criteria are available for this run.";
  const acceptanceChecklistStatus = evidenceStatus === "ready" && acceptanceChecklist.length === 0
    ? "unavailable"
    : evidenceStatus;
  const readyChecklistCount = acceptanceChecklist.filter((item) => item.status === "Ready").length;
  const acceptanceChecklistMessage = acceptanceChecklistStatus === "loading"
    ? "Loading the durable paper-promotion checklist."
    : acceptanceChecklistStatus === "ready"
      ? `${readyChecklistCount} of ${acceptanceChecklist.length} paper-promotion requirements have a durable decision and keyed evidence. Eligibility alone does not complete this checklist.`
      : "No canonical paper-promotion checklist is available for this run.";

  return {
    runId: run.id,
    dialogTitleId: `strategy-run-detail-${sanitizeDomId(run.id)}-title`,
    dialogDescriptionId: `strategy-run-detail-${sanitizeDomId(run.id)}-description`,
    description: `${title} is ${statusText} in ${modeLabel} mode.`,
    eyebrow: "Run detail",
    title,
    subtitle: `${formatText(run.engine)} - ${formatText(run.dataset)} - ${formatText(run.window)}`,
    modeBadgeLabel: modeLabel,
    modeBadgeVariant: modeBadgeVariantFor(run.mode),
    summaryLabel: "Selected strategy run evidence",
    summaryRows: [
      { id: "status", label: "Status", value: statusText },
      ...performanceFields(run),
      ...marketDataFields(run),
      { id: "updated", label: "Updated", value: formatText(run.lastUpdated) }
    ],
    technicalRows: [
      { id: "run-id", label: "Run ID", value: formatText(run.id) }
    ],
    notesLabel: "Operator notes",
    notesText: formatOptionalNotes(run.notes),
    closeButtonLabel: "Close",
    closeButtonAriaLabel: `Close ${title} run detail`,
    biasDisclosure: run.biasDisclosure ?? null,
    replayProvenance,
    executionAssumptions,
    replayEvidenceLoading: evidenceStatus === "loading",
    acceptanceCriteriaLabel: "Operator acceptance requirements",
    acceptanceCriteria,
    acceptanceCriteriaStatus,
    acceptanceCriteriaMessage,
    acceptanceChecklistLabel: "Paper-promotion acceptance checklist",
    acceptanceChecklist,
    acceptanceChecklistStatus,
    acceptanceChecklistMessage,
    evidenceAction: buildStrategyEvidenceAction(run)!
  };
}

function marketDataFields(run: StrategyRunRecord) {
  const marketData = strategyRunMarketData(run.reproducibility);
  return marketData ? [{ id: "market-data", label: "Market data", value: `${marketData.label}. ${marketData.explanation}` }] : [];
}

export function buildInlineRunDetail(run: StrategyRunRecord, panelId = STRATEGY_RUN_DETAIL_PANEL_ID): StrategyRunInlineDetailState {
  const title = formatText(run.strategyName);
  const modeLabel = formatText(run.mode).toUpperCase();
  const statusText = formatText(run.status);

  return {
    id: run.id,
    panelId,
    ariaLabel: `Selected strategy run detail for ${title}`,
    eyebrow: "Selected run",
    title,
    subtitle: `${formatText(run.engine)} - ${formatText(run.dataset)} - ${formatText(run.window)}`,
    description: `${statusText} ${modeLabel} run retained for compare, diff, promotion, and evidence review.`,
    statusLabel: modeLabel,
    statusVariant: modeBadgeVariantFor(run.mode),
    evidenceAction: buildStrategyEvidenceAction(run)!,
    openDetailLabel: `Open ${title} run detail dialog`,
    fields: [
      { id: "status", label: "Status", value: statusText },
      ...performanceFields(run),
      ...marketDataFields(run),
      { id: "updated", label: "Updated", value: formatText(run.lastUpdated) },
      { id: "notes", label: "Notes", value: formatOptionalNotes(run.notes) }
    ],
    technicalFields: [
      { id: "run-id", label: "Run ID", value: formatText(run.id) }
    ]
  };
}

function buildStrategyEvidenceAction(run: StrategyRunRecord | null): StrategyEvidenceAction | null {
  if (!run) {
    return null;
  }

  return {
    label: "Evidence packet",
    href: evidenceWorkbenchPath("strategy-run", run.id),
    ariaLabel: `Open ${run.strategyName} evidence packet`
  };
}

function resolveInspectedRunId(
  runs: StrategyRunRecord[],
  requestedId: string | null,
  selectedRuns: StrategyRunRecord[]
): string | null {
  if (requestedId && runs.some((run) => run.id === requestedId)) {
    return requestedId;
  }

  return selectedRuns[0]?.id ?? runs[0]?.id ?? null;
}

export { buildStrategyCommandStates, RUN_COMPARE_MAX, toggleRunSelection } from "@/screens/strategy-screen.comparison.view-model";

export function shouldCloseRunDetailForKey(key: string): boolean {
  return key === "Escape" || key === "Esc";
}

function buildRunDiffArtifactCompletenessSummary(runDiff: RunDiff): string {
  return [
    `Base ${runDiff.baseMode ?? "Unknown"} / ${runDiff.baseEngine ?? "Unknown"}: ${formatArtifactCompleteness(runDiff.baseArtifactCompleteness ?? null)}`,
    `Target ${runDiff.targetMode ?? "Unknown"} / ${runDiff.targetEngine ?? "Unknown"}: ${formatArtifactCompleteness(runDiff.targetArtifactCompleteness ?? null)}`
  ].join(" | ");
}

function buildRunDiffMetadataSummary(runDiff: RunDiff): string {
  const baseStrategy = `${formatText(runDiff.baseStrategyId)} @ ${formatText(runDiff.baseStrategyVersion)}`;
  const targetStrategy = `${formatText(runDiff.targetStrategyId)} @ ${formatText(runDiff.targetStrategyVersion)}`;
  return [
    `Compatibility: ${describeCompatibilityLevel(runDiff.compatibilityLevel)}`,
    `Lineage ${formatText(runDiff.lineageRelation)}`,
    `Base ${baseStrategy} (run ${runDiff.baseRunId}, artifact ${formatText(runDiff.baseStrategyArtifactId)})`,
    `Target ${targetStrategy} (run ${runDiff.targetRunId}, artifact ${formatText(runDiff.targetStrategyArtifactId)})`
  ].join(" | ");
}

function badgeVariantForMode(mode: string | null | undefined): StrategyComparisonBadgeVariant {
  const normalized = mode?.trim().toLowerCase();
  if (normalized === "paper") {
    return "paper";
  }

  if (normalized === "live") {
    return "live";
  }

  if (normalized === "backtest" || normalized === "research") {
    return "research";
  }

  return "outline";
}

function badgeVariantForStatus(status: string | null | undefined): StrategyComparisonBadgeVariant {
  const normalized = status?.trim().toLowerCase() ?? "";
  if (normalized.includes("complete") || normalized.includes("ready") || normalized.includes("approved")) {
    return "success";
  }

  if (normalized.includes("fail") || normalized.includes("block") || normalized.includes("reject") || normalized.includes("error")) {
    return "danger";
  }

  if (normalized.includes("review") || normalized.includes("queue") || normalized.includes("running") || normalized.includes("candidate")) {
    return "warning";
  }

  return "outline";
}

function toneForExact(exact: string | null, legacy?: number | null): StrategyComparisonValueTone {
  return toneForSignedValue(exact == null ? legacy : compareExactDecimals(exact, "0"));
}

function toneForSignedValue(value: number | null | undefined): StrategyComparisonValueTone {
  if (typeof value !== "number" || !Number.isFinite(value) || value === 0) {
    return "muted";
  }

  return value > 0 ? "success" : "danger";
}

function toneForDrawdownDelta(value: number | null | undefined): StrategyComparisonValueTone {
  if (typeof value !== "number" || !Number.isFinite(value) || value === 0) {
    return "muted";
  }

  return value < 0 ? "success" : "danger";
}

function titleCase(value: string): string {
  if (isUnavailableLabel(value)) {
    return value;
  }

  return value
    .replace(/[_-]+/g, " ")
    .replace(/\s+/g, " ")
    .trim()
    .replace(/\w\S*/g, (word) => `${word.charAt(0).toUpperCase()}${word.slice(1).toLowerCase()}`);
}

function modeBadgeVariantFor(mode: StrategyRunRecord["mode"]): StrategyRunDetailBadgeVariant {
  if (mode === "paper") {
    return "paper";
  }

  if (mode === "live") {
    return "live";
  }

  return "research";
}

function sanitizeDomId(value: string): string {
  const normalized = value.trim().toLowerCase().replace(/[^a-z0-9_-]+/g, "-").replace(/^-+|-+$/g, "");
  return normalized || "run";
}
