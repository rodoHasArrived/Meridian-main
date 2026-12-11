import { useCallback, useMemo, useRef, useState } from "react";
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
  STRATEGY_MONEY,
  STRATEGY_SIGNED_MONEY,
  STRATEGY_SIGNED_RETURN,
  isLiveAdjacentMode,
  parseDecimalToken,
  parsePercentToken
} from "@/screens/strategy-screen.formatters";
import { formatExactDecimal, parseExactDecimal } from "@/lib/exact-financial-value";
import { buildStrategyStatusAnnouncement } from "@/screens/strategy-screen.status-announcement";
import type {
  EquityCurveSummary,
  MetricSnapshot,
  MetricsDiff,
  ParameterDiff,
  PositionDiffEntry,
  PositionDiffObservation,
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
import { formatCount as formatCountValue, formatDecimal, formatMoney, formatNumber, formatRatioAsPercent as formatRatioAsPercentValue, VALUE_STATE_LABELS, isUnavailableLabel } from "@/lib/format";
import { defaultGetRunEquityCurve } from "@/screens/strategy-screen.equity-paths.view-model";
import {
  buildRunComparisonOverlay, buildSelectionText, buildStrategyCommandStates, describeRunSelectionRefusal, RUN_COMPARE_MAX, toggleRunSelection,
  type RunCurveInput
} from "@/screens/strategy-screen.comparison.view-model";

/** Badge text of the analytics panel when no analytics source is connected. */
export const PLOT_TOOL_NOT_CONNECTED_LABEL = "Not connected";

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
   * Published equity curve of one run, read only when the operator charts equity paths. Optional
   * so callers that inject the run-library commands keep working; the existing workstation
   * client is used when it is left out.
   */
  getRunEquityCurve?: (runId: string) => Promise<EquityCurveSummary>;
}

export type PromoteState = "idle" | "evaluating" | "evaluated" | "approving" | "done";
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

export interface StrategyPromotionApprovalFormState {
  acknowledgementId: string;
  acknowledgementLabel: string;
  acknowledgementChecked: boolean;
  acknowledgementDisabled: boolean;
  acknowledgementDisabledReason: string | null;
  acknowledgementDisabledReasonId: string | null;
  acknowledgementDescribedBy: string | undefined;
  canSubmit: boolean;
  disabledReason: string | null;
  submitLabel: string;
  submitAriaLabel: string;
  cancelLabel: string;
  cancelAriaLabel: string;
  cancelDisabled: boolean;
  cancelDisabledReason: string | null;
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

export interface StrategyRunTableRow {
  id: string;
  strategyName: string;
  engineText: string;
  mode: StrategyRunRecord["mode"];
  modeBadgeVariant: StrategyRunDetailBadgeVariant;
  modeLabel: string;
  statusText: string;
  pnlText: string;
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
  // placeholder-vocabulary-ignore: shares the server analytics evidence status enum.
  analyticsEvidenceStatus?: "Retained" | "Illustrative" | "Unavailable" | "Unverified";
  studies: StrategyPlotStudyItem[];
  workspace: StrategyPlotWorkspaceState;
  statistics: StrategyPlotStatisticsState;
}

export interface StrategyPlotStudyItem {
  id: string;
  title: string;
  subtitle: string;
  statusText: string;
  statusBadgeLabel: string;
  statusBadgeVariant: StrategyComparisonBadgeVariant;
  metricText: string;
  noteText: string;
  isActive: boolean;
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
  eyebrow: string;
  title: string;
  description: string;
  statusBadgeLabel: string;
  statusBadgeVariant: StrategyComparisonBadgeVariant;
  expression: string;
  notebookToolbarAriaLabel: string;
  notebookToolbarItems: StrategyToolbarItem[];
  studyTableEmptyText: string;
  studyTableCaption: string;
  selectedStudyEmptyText: string;
  toolbarPills: string[];
  metaItems: string[];
  xAxisLabel: string;
  yAxisLabel: string;
  xTicks: StrategyPlotAxisTick[];
  yTicks: StrategyPlotAxisTick[];
  points: StrategyPlotScatterPoint[];
  scatterChart: StrategyPlotScatterChartState;
  studySummary: StrategyPlotWorkspaceField[];
  legendItems: StrategyPlotLegendItem[];
  focusPoint: StrategyPlotFocusPointState;
  signalCards: StrategyPlotSignalCard[];
  consoleTitle: string;
  consoleBody: string;
  overlayTitle: string;
  overlayItems: string[];
}

export interface StrategyToolbarItem {
  id: string;
  label: string;
  value?: string;
  active?: boolean;
}

export interface StrategyPlotStatisticsState {
  eyebrow: string;
  title: string;
  description: string;
  summaryTiles: StrategyPlotSummaryTile[];
  distributionBars: number[];
  distributionChart: StrategyPlotDistributionChartState;
  distributionSummary: string;
  distributionFootnote: string;
  moments: StrategyPlotMomentRow[];
  momentsTable: StrategyResultTableState<StrategyPlotMomentRow>;
  regression: StrategyPlotRegressionState;
  sampleRows: StrategyPlotSampleRow[];
  sampleTable: StrategyResultTableState<StrategyPlotSampleRow>;
}

export interface StrategyPlotAxisTick {
  value: number;
  label: string;
}

export interface StrategyPlotScatterPoint {
  x: number;
  y: number;
  emphasis: boolean;
}

export interface StrategyPlotScatterChartState {
  ariaLabel: string;
  titleId: string;
  descriptionId: string;
  title: string;
  description: string;
  viewBox: string;
  gridLines: StrategyPlotChartLine[];
  xTicks: StrategyPlotAxisTick[];
  yTicks: StrategyPlotAxisTick[];
  xAxisLabel: string;
  yAxisLabel: string;
  trendLine: StrategyPlotTrendLineState;
  points: StrategyPlotScatterPointMark[];
  marker: StrategyPlotMarkerState;
}

export interface StrategyPlotChartLine {
  id: string;
  x1: number;
  y1: number;
  x2: number;
  y2: number;
  stroke: string;
  strokeWidth: number;
  opacity?: number;
  strokeDasharray?: string;
}

export interface StrategyPlotTrendLineState {
  points: string;
  stroke: string;
  strokeWidth: number;
  strokeDasharray: string;
}

export interface StrategyPlotScatterPointMark {
  id: string;
  x: number;
  y: number;
  radius: number;
  fill: string;
  fillOpacity: number;
  ariaLabel: string;
}

export interface StrategyPlotMarkerState {
  x: number;
  y: number;
  radius: number;
  fill: string;
  stroke: string;
  strokeWidth: number;
  labelX: number;
  labelY: number;
  labelTextX: number;
  labelTextY: number;
  labelWidth: number;
  labelHeight: number;
  labelRadius: number;
  labelFill: string;
  labelStroke: string;
  labelText: string;
  verticalGuide: StrategyPlotChartLine;
  horizontalGuide: StrategyPlotChartLine;
}

export interface StrategyPlotDistributionChartState {
  ariaLabel: string;
  bars: StrategyPlotDistributionBar[];
}

export interface StrategyPlotDistributionBar {
  id: string;
  heightPercent: number;
  tone: "selected" | "base";
  ariaLabel: string;
}

export interface StrategyPlotWorkspaceField {
  id: string;
  label: string;
  value: string;
}

export interface StrategyPlotLegendItem {
  id: string;
  label: string;
  detail: string;
  tone: "history" | "current" | "trend" | "muted";
}

export interface StrategyPlotFocusPointState {
  label: string;
  xValueText: string;
  yValueText: string;
  detail: string;
}

export interface StrategyPlotSignalCard {
  id: string;
  label: string;
  value: string;
  detail: string;
  tone: "default" | "success" | "warning" | "danger";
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
  services: StrategyRunLibraryServices = defaultStrategyServices
) {
  const [selectedRun, setSelectedRun] = useState<StrategyRunRecord | null>(null);
  const [selectedReviewPacket, setSelectedReviewPacket] = useState<StrategyRunReviewPacket | null>(null);
  const selectedRunEvidenceLoop = selectedReviewPacket?.run.evidenceLoop;
  const selectedRunReplayProvenance = selectedReviewPacket?.run.replayProvenance;
  const selectedRunExecutionAssumptions = selectedReviewPacket?.run.executionAssumptions;
  const selectedRunAcceptanceChecklist = selectedReviewPacket?.run.acceptanceChecklist ?? undefined;
  const [selectedRunEvidenceStatus, setSelectedRunEvidenceStatus] = useState<StrategyRunEvidenceLoadStatus>("idle");
  const [inspectedRunId, setInspectedRunId] = useState<string | null>(null);
  const [selectedIds, setSelectedIds] = useState<string[]>([]);
  // Why the last run was not added to the comparison (the selection is full), until it changes.
  const [selectionNotice, setSelectionNotice] = useState<string | null>(null);
  // The selected runs' equity curves, loaded after a compare, for the overlay charts (UX Phase E).
  const [comparisonCurves, setComparisonCurves] = useState<RunCurveInput[] | null>(null);
  const [comparisonCurvesLoading, setComparisonCurvesLoading] = useState(false);
  const [comparison, setComparison] = useState<RunComparisonRow[]>([]);
  const [selectedComparisonRowId, setSelectedComparisonRowId] = useState<string | null>(null);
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
  const [promotionAcknowledged, setPromotionAcknowledged] = useState(false);
  const runScopedCommandRequestId = useRef(0);
  const promotionRequestId = useRef(0);
  const promotionApprovalInFlightRef = useRef(false);
  const reviewPacketRequestId = useRef(0);

  const metrics = data?.metrics ?? [];
  // Stable while the payload is unchanged, so the callbacks that read it are not rebuilt each render.
  const runs = useMemo(() => data?.runs ?? [], [data?.runs]);

  const state = useMemo(
    () => buildStrategyRunLibraryState({
      metrics,
      runs,
      plotToolFromApi: data?.plotTool ?? null,
      selectedIds,
      inspectedRunId,
      selectedRun,
      selectedRunEvidenceLoop,
      selectedRunReplayProvenance,
      selectedRunExecutionAssumptions,
      selectedRunAcceptanceChecklist,
      selectedRunEvidenceStatus,
      comparison,
      selectedComparisonRowId,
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
      promotionAcknowledged
    }),
    [
      actionError,
      activeCommand,
      comparison,
      selectedComparisonRowId,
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
      promotionAcknowledged
    ]
  );

  const toggleRun = useCallback((runId: string) => {
    // A full selection refuses another run with a message; it never drops one silently.
    const refusal = describeRunSelectionRefusal(selectedIds, runId, runs.find((run) => run.id === runId)?.strategyName ?? runId);
    if (refusal) {
      setSelectionNotice(refusal);
      return;
    }
    setSelectionNotice(null);
    setComparisonCurves(null);
    setComparisonCurvesLoading(false);
    runScopedCommandRequestId.current += 1;
    promotionRequestId.current += 1;
    setInspectedRunId(runId);
    setSelectedIds((current) => toggleRunSelection(current, runId));
    setComparison([]);
    setSelectedComparisonRowId(null);
    setRunDiff(null);
    setSelectedDiffPositionKey(null);
    setSelectedDiffParameterKey(null);
    setComparisonLoaded(false);
    setRunDiffLoaded(false);
    setPromoteState("idle");
    setPromotionEval(null);
    setPromotionDecision(null);
    setPromoteError(null);
    setPromotionAcknowledged(false);
    setActionError(null);
    setActiveCommand((current) => current === "history" ? current : null);
  }, [runs, selectedIds]);

  const openRunDetail = useCallback((run: StrategyRunRecord, evidenceAccountId?: string) => {
    const requestId = reviewPacketRequestId.current + 1;
    reviewPacketRequestId.current = requestId;
    setSelectedRun(run);
    setSelectedReviewPacket(null);
    setSelectedRunEvidenceStatus("loading");

    const read = evidenceAccountId
      ? services.getRunReviewPacket(run.id, evidenceAccountId)
      : services.getRunReviewPacket(run.id);
    void read
      .then((packet) => {
        if (reviewPacketRequestId.current !== requestId) {
          return;
        }

        if (packet.runId !== run.id || packet.run.summary.runId !== run.id) {
          setSelectedRunEvidenceStatus("unavailable");
          return;
        }
        setSelectedReviewPacket(packet);
        setSelectedRunEvidenceStatus("ready");
      })
      .catch(() => {
        if (reviewPacketRequestId.current !== requestId) {
          return;
        }

        setSelectedReviewPacket(null);
        setSelectedRunEvidenceStatus("unavailable");
      });
  }, [services]);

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
    reviewPacketRequestId.current += 1;
    setSelectedRun(null);
    setSelectedReviewPacket(null);
    setSelectedRunEvidenceStatus("idle");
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

  const compareSelectedRuns = useCallback(async () => {
    if (selectedIds.length < 2 || selectedIds.length > RUN_COMPARE_MAX) {
      setActionError(`Select two to ${RUN_COMPARE_MAX} runs before comparing.`);
      return;
    }

    const requestId = runScopedCommandRequestId.current + 1;
    runScopedCommandRequestId.current = requestId;
    const requestedRunIds = [...selectedIds];
    setActiveCommand("compare");
    setActionError(null);

    try {
      const rows = await services.compareRuns(requestedRunIds);
      if (runScopedCommandRequestId.current !== requestId) {
        return;
      }

      setComparison(rows);
      setSelectedComparisonRowId(rows[0]?.runId ?? null);
      setRunDiff(null);
      setSelectedDiffPositionKey(null);
      setSelectedDiffParameterKey(null);
      setComparisonLoaded(true);
      setRunDiffLoaded(false);
      // Overlay charts: each selected run's retained equity curve. A run whose curve fails is named
      // beside the charts; the others still draw.
      const getCurve = services.getRunEquityCurve;
      if (getCurve) {
        setComparisonCurvesLoading(true);
        void Promise.allSettled(requestedRunIds.map((runId) => getCurve(runId))).then((results) => {
          if (runScopedCommandRequestId.current !== requestId) return;
          setComparisonCurves(results.map((result, index) => {
            const runId = requestedRunIds[index]!;
            const label = runs.find((run) => run.id === runId)?.strategyName ?? runId;
            return result.status === "fulfilled" && Array.isArray(result.value?.points)
              ? { runId, label, points: result.value.points, error: null }
              : { runId, label, points: null, error: result.status === "rejected" && result.reason instanceof Error ? result.reason.message : "Equity curve unavailable." };
          }));
          setComparisonCurvesLoading(false);
        });
      } else {
        setComparisonCurves(null);
      }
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
  }, [runs, selectedIds, services]);

  const diffSelectedRuns = useCallback(async () => {
    if (selectedIds.length !== 2) {
      setActionError("Select exactly two runs before diffing.");
      return;
    }

    const requestId = runScopedCommandRequestId.current + 1;
    runScopedCommandRequestId.current = requestId;
    const requestedRunIds = [...selectedIds];
    setActiveCommand("diff");
    setActionError(null);

    try {
      const result = await services.diffRuns(requestedRunIds[0], requestedRunIds[1]);
      if (runScopedCommandRequestId.current !== requestId) {
        return;
      }

      setRunDiff(result);
      setComparison([]);
      setSelectedComparisonRowId(null);
      setSelectedDiffPositionKey(null);
      setSelectedDiffParameterKey(null);
      setRunDiffLoaded(true);
      setComparisonLoaded(false);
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
  }, [selectedIds, services]);

  const promoteSelectedRun = useCallback(async () => {
    const run = state.selectedRuns[0];
    if (!run) return;
    const requestId = promotionRequestId.current + 1;
    promotionRequestId.current = requestId;
    setPromoteState("evaluating");
    setPromoteError(null);
    setPromotionEval(null);
    setPromotionDecision(null);
    setPromotionAcknowledged(false);
    try {
      const result = await services.evaluatePromotion(run.id);
      if (promotionRequestId.current !== requestId) {
        return;
      }

      setPromotionEval(result);
      setPromoteState("evaluated");
    } catch (err) {
      if (promotionRequestId.current !== requestId) {
        return;
      }

      setPromoteError(err instanceof Error ? err.message : "Promotion evaluation failed.");
      setPromoteState("idle");
    }
  }, [services, state.selectedRuns]);

  const confirmPromotion = useCallback(async () => {
    if (promotionApprovalInFlightRef.current || promoteState === "approving") {
      return;
    }

    const run = state.selectedRuns[0];
    if (!run || !promotionEval?.isEligible) return;
    if (!promotionAcknowledged) {
      setPromoteError("Acknowledge the canonical checklist and retained source evidence before approving Paper promotion.");
      return;
    }

    const requestId = promotionRequestId.current + 1;
    promotionRequestId.current = requestId;
    promotionApprovalInFlightRef.current = true;
    setPromoteState("approving");
    setPromoteError(null);
    try {
      const reviewPacket = await services.getRunReviewPacket(run.id);
      if (promotionRequestId.current !== requestId) {
        return;
      }

      const request = buildPaperPromotionApprovalRequest(run.id, reviewPacket);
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
  }, [services, state.selectedRuns, promotionEval, promotionAcknowledged, promoteState]);

  const cancelPromotion = useCallback(() => {
    if (promotionApprovalInFlightRef.current || promoteState === "approving") {
      return;
    }

    promotionRequestId.current += 1;
    setPromoteState("idle");
    setPromotionEval(null);
    setPromotionDecision(null);
    setPromoteError(null);
    setPromotionAcknowledged(false);
  }, [promoteState]);

  const updatePromotionAcknowledgement = useCallback((checked: boolean) => {
    if (promotionApprovalInFlightRef.current) {
      return;
    }

    setPromotionAcknowledged(checked);
  }, []);

  const clearRunSelection = useCallback(() => {
    runScopedCommandRequestId.current += 1;
    setSelectedIds([]); setSelectionNotice(null); setComparison([]); setComparisonLoaded(false);
    setComparisonCurves(null); setComparisonCurvesLoading(false); setRunDiff(null); setRunDiffLoaded(false);
  }, []);
  const comparisonOverlay = useMemo(() => comparisonCurves ? buildRunComparisonOverlay(comparisonCurves) : null, [comparisonCurves]);

  return {
    ...state,
    selectionNotice,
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
    diffSelectedRuns,
    promoteSelectedRun,
    confirmPromotion,
    cancelPromotion,
    selectRunDetail,
    openRunDetailById,
    selectComparisonRow: setSelectedComparisonRowId,
    selectPromotionHistoryRecord: setSelectedPromotionHistoryId,
    selectDiffPositionChange: setSelectedDiffPositionKey,
    selectDiffParameterChange: setSelectedDiffParameterKey,
    selectPlotStudy: setSelectedPlotStudyId,
    setPromotionAcknowledgement: updatePromotionAcknowledgement
  };
}

export * from "@/screens/strategy-screen.equity-paths.view-model";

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
  promotionAcknowledged = false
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
  promotionAcknowledged?: boolean;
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
    eligible: promotionEval?.isEligible === true,
    promoteState,
    acknowledged: promotionAcknowledged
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
  const resolvedComparisonRowId = resolveSelectedComparisonRunId(comparison, selectedComparisonRowId);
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
  const basePlotTool = buildPlotToolStateFromApiOrFallback(plotToolFromApi);
  const resolvedPlotStudyId = resolveSelectedPlotStudyId(basePlotTool.studies, selectedPlotStudyId);
  const plotTool: StrategyPlotToolState = {
    ...basePlotTool,
    workspace: {
      ...basePlotTool.workspace,
      notebookToolbarAriaLabel: "Strategy notebook filters",
      notebookToolbarItems: buildPlotNotebookToolbarItems(basePlotTool.studies, resolvedPlotStudyId),
      studyTableEmptyText: basePlotTool.studies.length > 0
        ? "No retained PlotTool studies are available."
        : basePlotTool.workspace.studyTableEmptyText,
      studyTableCaption: "Retained strategy notebooks aligned to the active PlotTool workspace. Select a row to inspect the notebook detail.",
      selectedStudyEmptyText: "No PlotTool study is selected."
    },
    studies: buildPlotStudyRows(basePlotTool.studies, resolvedPlotStudyId)
  };
  const selectedPlotStudy = resolvedPlotStudyId
    ? plotTool.studies.find((study) => study.id === resolvedPlotStudyId) ?? null
    : null;
  const commandStates = buildStrategyCommandStates({
    selectedRuns,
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
    showPromotePanel: promoteState !== "idle",
    promoteError,
    promotionApprovalForm,
    selectionText: buildSelectionText(selectedRuns),
    selectionDetail: hasTwoRuns
      ? "Ready to compare or diff the selected run pair."
      : canCompareSelection
        ? `Ready to compare ${selectedIds.length} runs. Diff compares exactly two.`
        : hasOneBacktestRun
          ? "Select Promote to Paper to evaluate this run for paper trading."
          : `Select two to ${RUN_COMPARE_MAX} runs to compare; diff needs exactly two.`,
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
    showApprovalForm: (promoteState === "evaluated" || promoteState === "approving") && promotionEval?.isEligible === true,
    showIneligibleDismiss: promoteState === "evaluated" && promotionEval?.isEligible === false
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
      { id: "drawdown", label: "Max DD", value: formatRatioAsPercent(promotionEval.maxDrawdownPercent, 1) },
      { id: "return", label: "Return", value: formatRatioAsPercent(promotionEval.totalReturn, 1) }
    ],
    blockingReasons,
    hasBlockingReasons: blockingReasons.length > 0,
    blockingListLabel: `${title} blocking reasons`
  };
}

export function buildPromotionApprovalForm({
  eligible,
  promoteState,
  acknowledged = false
}: {
  eligible: boolean;
  promoteState: PromoteState;
  acknowledged?: boolean;
}): StrategyPromotionApprovalFormState {
  const isApproving = promoteState === "approving";
  const disabledReason = buildPromotionApprovalFormDisabledReason({
    eligible,
    promoteState,
    acknowledged
  });
  const acknowledgementDisabledReason = isApproving
    ? "Promotion approval is already running; wait before changing acknowledgement."
    : null;
  const cancelDisabledReason = isApproving
    ? "Promotion approval is already running; wait for the durable decision before closing review."
    : null;
  const acknowledgementDisabledReasonId = acknowledgementDisabledReason
    ? "promote-paper-approval-acknowledgement-disabled-reason"
    : null;

  return {
    acknowledgementId: "promote-paper-approval-acknowledgement",
    acknowledgementLabel: "I reviewed the four canonical promotion checks and the exact retained Evidence Vault source.",
    acknowledgementChecked: acknowledged,
    acknowledgementDisabled: isApproving,
    acknowledgementDisabledReason,
    acknowledgementDisabledReasonId,
    acknowledgementDescribedBy: acknowledgementDisabledReasonId ?? undefined,
    canSubmit: eligible && promoteState === "evaluated" && acknowledged && !isApproving,
    disabledReason,
    submitLabel: isApproving ? "Approving Paper promotion..." : "Approve Paper promotion",
    submitAriaLabel: disabledReason
      ? `Approve Paper promotion unavailable: ${disabledReason}`
      : "Approve Paper promotion from selected strategy run",
    cancelLabel: "Cancel",
    cancelAriaLabel: cancelDisabledReason ?? "Cancel Paper promotion review",
    cancelDisabled: isApproving,
    cancelDisabledReason
  };
}

function buildPromotionApprovalFormDisabledReason({
  eligible,
  promoteState,
  acknowledged
}: {
  eligible: boolean;
  promoteState: PromoteState;
  acknowledged: boolean;
}): string | null {
  if (promoteState === "approving") {
    return "Promotion approval is already running.";
  }

  if (promoteState !== "evaluated") {
    return "Evaluate an eligible completed backtest before approving Paper promotion.";
  }

  if (!eligible) {
    return "The selected strategy run is not eligible for Paper promotion.";
  }

  if (!acknowledged) {
    return "Acknowledge the canonical checklist and retained source evidence before approving Paper promotion.";
  }

  return null;
}

export function buildPaperPromotionApprovalRequest(
  sourceRunId: string,
  reviewPacket: StrategyRunReviewPacket
): ApprovePromotionRequest {
  const normalizedRunId = sourceRunId.trim();
  if (!normalizedRunId || reviewPacket.run.summary.runId !== normalizedRunId) {
    throw new Error("The retained review packet does not match the selected source run.");
  }

  const retainedEvidenceReference = reviewPacket.run.evidenceLoop?.retainedEvidenceReferences
    .map((reference) => reference.trim())
    .find(isCanonicalEvidenceVaultReference);
  if (!retainedEvidenceReference) {
    throw new Error(
      "Paper promotion requires an exact evidence://evidence-vault/{vaultId} reference retained on the source run. Open Evidence Workbench and retain the promotion source before approval."
    );
  }

  const approvalChecklist = [...workstationApi.PAPER_PROMOTION_APPROVAL_CHECKLIST];
  return {
    runId: normalizedRunId,
    approvalReason: "Operator reviewed the canonical Backtest-to-Paper controls and retained source evidence.",
    reviewNotes: `Strategy review used exact source-retained Evidence Vault reference ${retainedEvidenceReference}.`,
    approvalChecklist,
    evidenceReferences: approvalChecklist.map((checklistId) => `${checklistId}:${retainedEvidenceReference}`)
  };
}

function isCanonicalEvidenceVaultReference(reference: string): boolean {
  // Keep this grammar aligned with the shared server-side EvidenceVaultReference parser:
  // an exact authority plus an ev- prefix and exactly 24 hexadecimal characters. A raw,
  // anchored expression deliberately rejects ports, credentials, encoding, traversal,
  // queries, and fragments before URL normalization can obscure them.
  return /^evidence:\/\/evidence-vault\/ev-[0-9a-f]{24}$/i.test(reference);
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

  return {
    rows: runs.map((run) => {
      const strategyName = formatText(run.strategyName);
      const modeLabel = formatText(run.mode).toUpperCase();
      const statusText = formatText(run.status);
      const selectedForComparison = selectedIds.includes(run.id);
      const detailExpanded = run.id === inspectedRunId;

      return {
        id: run.id,
        strategyName,
        engineText: formatText(run.engine),
        mode: run.mode,
        modeBadgeVariant: modeBadgeVariantFor(run.mode),
        modeLabel,
        statusText,
        pnlText: formatText(run.pnl),
        sharpeText: formatText(run.sharpe),
        lastUpdatedText: formatText(run.lastUpdated),
        selectedForComparison,
        detailPanelId,
        detailExpanded,
        rowAriaLabel: `${strategyName}: ${statusText}, ${modeLabel}, P&L ${formatText(run.pnl)}, Sharpe ${formatText(run.sharpe)}.`,
        rowSelectAriaLabel: `Inspect ${strategyName} run detail`,
        selectAriaLabel: `${selectedForComparison ? "Remove" : "Select"} ${strategyName} for compare and diff`,
        openDetailLabel: `Open ${strategyName} run detail`,
        raw: run
      };
    }),
    hasRows: runs.length > 0,
    caption: "Strategy runs available for compare, diff, and detail review.",
    emptyText: "No strategy runs available. Start a backtest or paper session, then refresh Strategy."
  };
}

function buildPlotToolStateFromApiOrFallback(
  plotToolFromApi: StrategyPlotToolPayload | null | undefined
): StrategyPlotToolState {
  if (plotToolFromApi?.workspace && plotToolFromApi.statistics) {
    const workspace = plotToolFromApi.workspace as StrategyPlotWorkspaceState;
    const statistics = plotToolFromApi.statistics as StrategyPlotStatisticsState;
    const status = plotToolFromApi.analyticsEvidenceStatus;
    if (status !== "Retained" && status !== "Illustrative") {
      const empty = buildEmptyPlotToolState();
      const detail = "No retained statistical observations are connected. Run metadata does not establish a scatter history, distribution or regression.";
      return {
        ...empty,
        // placeholder-vocabulary-ignore: server analytics evidence status enum.
        analyticsEvidenceStatus: status === "Unavailable" ? "Unavailable" : "Unverified",
        studies: Array.isArray(plotToolFromApi.studies) ? plotToolFromApi.studies as StrategyPlotStudyItem[] : [],
        workspace: { ...empty.workspace, title: "Statistical observations unavailable", description: detail,
          studyTableEmptyText: detail, statusBadgeLabel: "Analytics unavailable", metaItems: ["Statistical evidence unavailable"] },
        statistics: { ...empty.statistics, title: "Statistical evidence unavailable", description: detail }
      };
    }

    return {
      analyticsEvidenceStatus: status,
      studies: (plotToolFromApi.studies as StrategyPlotStudyItem[]) ?? [],
      workspace: ensurePlotToolWorkspaceChartState(workspace),
      statistics: ensurePlotToolStatisticsChartState(statistics)
    };
  }

  return buildEmptyPlotToolState();
}

function buildEmptyPlotToolState(): StrategyPlotToolState {
  const xAxisLabel = "Spread";
  const yAxisLabel = "Implied volatility";
  const focusPoint: StrategyPlotFocusPointState = {
    label: "No marker",
    xValueText: "N/A",
    yValueText: "N/A",
    detail: "Connect strategy analytics before inspecting scatter observations."
  };

  return {
    analyticsEvidenceStatus: "Unavailable", // placeholder-vocabulary-ignore: server analytics evidence status enum.
    studies: [],
    workspace: {
      eyebrow: "Strategy · Analytics",
      title: "Strategy analytics not connected",
      description: "Connect a strategy analytics source to inspect notebooks, scatter analysis, or statistics.",
      statusBadgeLabel: PLOT_TOOL_NOT_CONNECTED_LABEL,
      statusBadgeVariant: "outline",
      expression: "Strategy analytics not connected",
      toolbarPills: ["No catalog", "No samples", "No overlay", "No diff"],
      notebookToolbarAriaLabel: "Strategy notebook filters",
      notebookToolbarItems: [],
      studyTableEmptyText: "No retained PlotTool studies are available. Connect an approved PlotTool catalog before selecting notebooks.",
      studyTableCaption: "PlotTool notebooks are available after the Strategy endpoint returns retained studies.",
      selectedStudyEmptyText: "No PlotTool study is selected.",
      metaItems: ["Catalog not connected", "0 obs"],
      xAxisLabel,
      yAxisLabel,
      xTicks: [],
      yTicks: [],
      points: [],
      scatterChart: buildPlotToolScatterChartState({
        points: [],
        xTicks: [],
        yTicks: [],
        xAxisLabel,
        yAxisLabel,
        markerPoint: { x: 0, y: 0, emphasis: false },
        focusPoint,
        chartStudyLabel: "Unconnected PlotTool"
      }),
      studySummary: [
        { id: "source", label: "Source", value: "Not connected" },
        { id: "catalog", label: "Formula catalog", value: VALUE_STATE_LABELS.unavailable },
        { id: "samples", label: "Samples", value: "0" }
      ],
      legendItems: [
        { id: "history", label: "History", detail: "No observations", tone: "muted" },
        { id: "current", label: "Current", detail: "No marker", tone: "muted" },
        { id: "trend", label: "OLS fit", detail: VALUE_STATE_LABELS.unavailable, tone: "muted" }
      ],
      focusPoint,
      signalCards: [
        {
          id: "connection",
          label: "Connection",
          value: VALUE_STATE_LABELS.unavailable,
          detail: "Strategy analytics have not returned any data.",
          tone: "warning"
        }
      ],
      consoleTitle: "Expression editor unavailable",
      consoleBody: "Connect an approved formula catalog before authoring or previewing PlotTool expressions here.",
      overlayTitle: "Meridian overlays",
      overlayItems: [
        "Notebook coverage: no retained PlotTool studies.",
        "Evidence status: unavailable until strategy analytics are connected.",
        "Diff status: unavailable until strategy analytics are connected."
      ]
    },
    statistics: {
      eyebrow: "Statistics view",
      title: "PlotTool statistics not connected",
      description: "No PlotTool distribution, regression, or observation sheet is available from the Strategy endpoint.",
      summaryTiles: [],
      distributionBars: [],
      distributionChart: buildPlotToolDistributionChartState([]),
      distributionSummary: "Connect strategy analytics before reviewing residual distributions.",
      distributionFootnote: "No latest observation is available.",
      moments: [],
      momentsTable: buildPlotToolMomentsTable([]),
      regression: {
        equation: VALUE_STATE_LABELS.unavailable,
        detailItems: ["Connect strategy analytics before reviewing regression output."]
      },
      sampleRows: [],
      sampleTable: buildPlotToolSampleTable([])
    }
  };
}

export function buildPlotToolState({
  metrics,
  runs,
  selectedRuns,
  comparison,
  runDiff
}: {
  metrics: MetricSnapshot[];
  runs: StrategyRunRecord[];
  selectedRuns: StrategyRunRecord[];
  comparison: RunComparisonRow[];
  runDiff: RunDiff | null;
}): StrategyPlotToolState {
  const activeRun = selectedRuns[0] ?? runs[0] ?? null;
  const companionRun = selectedRuns[1] ?? runs[1] ?? null;
  const studyName = formatText(activeRun?.strategyName ?? "Meridian PlotTool");
  const companionName = companionRun ? formatText(companionRun.strategyName) : null;
  const datasetName = formatText(activeRun?.dataset ?? "Cross-asset sandbox");
  const windowName = formatText(activeRun?.window ?? "MAX");
  const observationCount = 2184 + (runs.length * 9);
  const correlation = 0.84;
  const rSquared = 0.71;
  const beta = 0.48;
  const meanX = 66.84;
  const meanY = 71.42;
  // Run-linked metrics never fall back to invented literals: a missing value
  // renders VALUE_STATE_LABELS.unavailable so the PlotTool never shows fabricated performance.
  const parsedSharpe = parseDecimalToken(activeRun?.sharpe);
  const parsedReturn = activeRun?.totalReturn ?? parsePercentToken(activeRun?.pnl);
  const maxDrawdown = comparison[0]?.maxDrawdown ?? null;
  const netPnl = comparison[0]?.netPnl ?? activeRun?.netPnl ?? null;
  const queuedMetric = metrics.find((metric) => /queue/i.test(metric.label))?.value ?? `${runs.filter((run) => run.status === "Queued").length}`;
  const reviewMetric = metrics.find((metric) => /review/i.test(metric.label))?.value ?? `${runs.filter((run) => /review/i.test(run.status)).length}`;
  const promotionCue = formatPromotionState(activeRun?.promotionState ?? comparison[0]?.promotionState ?? null);
  const evidenceCue = comparison[0] ? buildComparisonEvidenceText(comparison[0]) : "Compare a pair to attach ledger and audit evidence.";
  const diffCue = runDiff
    ? !hasBothPortfolioSnapshots(runDiff)
      ? `${runDiff.parameterChanges.length} parameter changes. Position comparison unavailable.`
      : `${runDiff.parameterChanges.length} parameter changes and ${runDiff.addedPositions.length + runDiff.removedPositions.length + runDiff.modifiedPositions.length} position changes linked.${runDiff.unresolvedPositions?.length ? ` Unresolved symbol matches: ${runDiff.unresolvedPositions.length}.` : ""}`
    : "Load a diff to attach position and parameter drift.";
  const chartStudyLabel = companionName ? `${studyName} vs ${companionName}` : studyName;
  const latestObservation = plotToolSampleRows[0];
  const focusPoint = findLastPlotPoint(plotToolScatterPoints, (point) => point.emphasis) ?? plotToolScatterPoints[plotToolScatterPoints.length - 1];
  const xAxisLabel = "Spread (bps)";
  const yAxisLabel = "3m implied vol";
  const focusPointState: StrategyPlotFocusPointState = {
    label: "Current marker",
    xValueText: latestObservation.spreadText,
    yValueText: latestObservation.impliedVolText,
    detail: `${latestObservation.signalText} · highlighted at ${formatText(activeRun?.lastUpdated ?? "2m ago")} · x ${focusPoint.x}, y ${focusPoint.y}`
  };
  const momentRows: StrategyPlotMomentRow[] = [
    { id: "net-pnl", label: "Net P&L", value: formatMoney(netPnl, STRATEGY_SIGNED_MONEY), benchmark: "Pair summary" },
    { id: "return", label: "Total return", value: formatRatioAsPercentValue(parsedReturn, STRATEGY_SIGNED_RETURN), benchmark: "Run linked" },
    { id: "sharpe", label: "Sharpe ratio", value: formatNullableNumber(parsedSharpe, 3), benchmark: "Operator review" },
    { id: "drawdown", label: "Max drawdown", value: formatRatioAsPercentValue(maxDrawdown, STRATEGY_SIGNED_RETURN), benchmark: "Distribution tail" },
    { id: "promotion", label: "Promotion state", value: promotionCue, benchmark: "Strategy status" },
    { id: "evidence", label: "Evidence pack", value: evidenceCue, benchmark: "Ledger / audit" }
  ];
  const sampleRows = plotToolSampleRows;
  const studyRows: StrategyPlotStudyItem[] = runs.map((run, index) => ({
    id: run.id,
    title: formatText(run.strategyName),
    subtitle: `${formatText(run.dataset)} · ${formatText(run.window)} · ${formatText(run.engine)}`,
    statusText: formatText(run.status),
    statusBadgeLabel: formatText(run.mode).toUpperCase(),
    statusBadgeVariant: badgeVariantForMode(run.mode),
    metricText: `${formatText(run.pnl)} · Sharpe ${formatText(run.sharpe)}`,
    noteText: formatOptionalNotes(run.notes),
    isActive: activeRun ? run.id === activeRun.id : index === 0,
    detailPanelId: STRATEGY_PLOT_STUDY_DETAIL_PANEL_ID,
    detailExpanded: false,
    ariaLabel: `${formatText(run.strategyName)} PlotTool study. ${formatText(run.status)} ${formatText(run.mode)}. ${formatText(run.pnl)} and Sharpe ${formatText(run.sharpe)}.`,
    rowSelectAriaLabel: `Inspect ${formatText(run.strategyName)} PlotTool study detail`
  }));

  return {
    analyticsEvidenceStatus: "Illustrative",
    studies: studyRows,
    workspace: {
      eyebrow: "Strategy · PlotTool",
      title: `${chartStudyLabel} workstation`,
      description: "Meridian notebooks, evidence cues, and factor scatter analysis folded into the Strategy route.",
      statusBadgeLabel: formatText(activeRun?.mode ?? "Strategy").toUpperCase(),
      statusBadgeVariant: badgeVariantForMode(activeRun?.mode ?? "Strategy"),
      expression: buildPlotExpression(activeRun, companionRun),
      toolbarPills: [
        windowName,
        `Daily (${windowName})`,
        companionName ? "Pair overlay" : "Single study",
        runDiff ? "Diff linked" : "0d lag"
      ],
      notebookToolbarAriaLabel: "Strategy notebook filters",
      notebookToolbarItems: buildPlotNotebookToolbarItems(studyRows, activeRun?.id ?? runs[0]?.id ?? null),
      studyTableEmptyText: "No retained PlotTool studies are available.",
      studyTableCaption: "Retained strategy notebooks aligned to the active PlotTool workspace. Select a row to inspect the notebook detail.",
      selectedStudyEmptyText: "No PlotTool study is selected.",
      metaItems: [
        datasetName,
        `${formatCountValue(observationCount)} obs`,
        `β ${formatDecimal(beta, 2)}`,
        `R² ${formatDecimal(rSquared, 2)}`,
        `ρ ${formatDecimal(correlation, 2)}`
      ],
      xAxisLabel,
      yAxisLabel,
      xTicks: plotToolXTicks,
      yTicks: plotToolYTicks,
      points: plotToolScatterPoints,
      scatterChart: buildPlotToolScatterChartState({
        points: plotToolScatterPoints,
        illustrative: true,
        xTicks: plotToolXTicks,
        yTicks: plotToolYTicks,
        xAxisLabel,
        yAxisLabel,
        markerPoint: focusPoint,
        focusPoint: focusPointState,
        chartStudyLabel
      }),
      studySummary: [
        { id: "primary", label: "Primary notebook", value: studyName },
        { id: "companion", label: "Pair target", value: companionName ?? "Select a second run" },
        { id: "promotion", label: "Promotion status", value: promotionCue },
        { id: "evidence", label: "Evidence pack", value: evidenceCue },
        { id: "diff", label: "Diff status", value: diffCue },
        { id: "refresh", label: "Last refresh", value: formatText(activeRun?.lastUpdated ?? latestObservation.timestamp) }
      ],
      legendItems: [
        { id: "history", label: "History", detail: `${formatCountValue(observationCount)} observations`, tone: "history" },
        { id: "current", label: "Current", detail: `${latestObservation.spreadText} / ${latestObservation.impliedVolText}`, tone: "current" },
        { id: "trend", label: "OLS fit", detail: "y = 0.48x + 39.31", tone: "trend" },
        { id: "refresh", label: "Refresh", detail: formatText(activeRun?.lastUpdated ?? "2m ago"), tone: "muted" }
      ],
      focusPoint: focusPointState,
      signalCards: [
        {
          id: "correlation",
          label: "Correlation",
          value: formatDecimal(correlation, 2),
          detail: `${studyName} paired with ${datasetName}`,
          tone: "success"
        },
        {
          id: "regression",
          label: "Regression beta",
          value: formatDecimal(beta, 2),
          detail: "OLS slope on the active notebook",
          tone: "default"
        },
        {
          id: "queued",
          label: "Queued studies",
          value: queuedMetric,
          detail: "Run-library backlog still attached to Strategy",
          tone: Number.parseInt(queuedMetric, 10) > 0 ? "warning" : "default"
        },
        {
          id: "review",
          label: "Review queue",
          value: reviewMetric,
          detail: isUnavailableLabel(promotionCue) ? "Promotion status pending." : promotionCue,
          tone: reviewMetric === "0" ? "success" : "warning"
        }
      ],
      consoleTitle: "Expression editor",
      consoleBody: companionName
        ? `Meridian is staging ${chartStudyLabel} for comparison. Pair evidence, diff results, and promotion status stay aligned with the selected run pair.`
        : "Select a second run to promote this notebook into pair analysis. Strategy keeps compare, diff, and promotion evidence attached to the PlotTool console.",
      overlayTitle: "Meridian overlays",
      overlayItems: [
        `Notebook coverage: ${runs.length} retained ${runs.length === 1 ? "study" : "studies"} in Strategy.`,
        `Evidence status: ${evidenceCue}`,
        `Diff status: ${diffCue}`
      ]
    },
    statistics: {
      eyebrow: "Statistics view",
      title: `${chartStudyLabel} analysis`,
      description: `${datasetName} · ${windowName} · refreshed ${formatText(activeRun?.lastUpdated ?? "2m ago")}`,
      summaryTiles: [
        {
          id: "observations",
          label: "N obs",
          value: formatCountValue(observationCount),
          detail: "99.7% complete",
          tone: "default"
        },
        {
          id: "mean-y",
          label: "Mean (Y)",
          value: formatDecimal(meanY, 2),
          detail: "σ̂ ±18.30",
          tone: "default"
        },
        {
          id: "mean-x",
          label: "Mean (X)",
          value: formatDecimal(meanX, 2),
          detail: "σ̂ ±32.41",
          tone: "default"
        },
        {
          id: "correlation",
          label: "Correlation",
          value: formatDecimal(correlation, 2),
          detail: "Pearson ρ",
          tone: "success"
        },
        {
          id: "r-squared",
          label: "R²",
          value: formatDecimal(rSquared, 2),
          detail: "OLS fit",
          tone: "success"
        },
        {
          id: "beta",
          label: "β (slope)",
          value: formatDecimal(beta, 2),
          detail: "SE 0.014",
          tone: "success"
        },
        {
          id: "hit-rate",
          label: "Hit rate",
          value: "62.3%",
          detail: "5d horizon",
          tone: "success"
        },
        {
          id: "sharpe",
          label: "Sharpe (5d)",
          value: formatNullableNumber(parsedSharpe, 2),
          detail: "Run-linked",
          tone: parsedSharpe === null ? "default" : parsedSharpe >= 1 ? "success" : "warning"
        },
        {
          id: "drawdown",
          label: "Max DD",
          value: formatRatioAsPercentValue(maxDrawdown, STRATEGY_SIGNED_RETURN),
          detail: "Recent window",
          tone: maxDrawdown === null ? "default" : maxDrawdown < -0.1 ? "danger" : "warning"
        }
      ],
      distributionBars: plotToolDistributionBars,
      distributionChart: buildPlotToolDistributionChartState(plotToolDistributionBars),
      distributionSummary: `${formatCountValue(observationCount)} samples centered on spread ${formatDecimal(meanX, 2)} and IV ${formatDecimal(meanY, 2)}.`,
      distributionFootnote: `Latest observation ${latestObservation.timestamp} · ${latestObservation.signalText} · z-score ${latestObservation.zScoreText}.`,
      moments: momentRows,
      momentsTable: buildPlotToolMomentsTable(momentRows),
      regression: {
        equation: "y = 0.48x + 39.31",
        detailItems: [
          `${chartStudyLabel} stays inside Meridian's evidence-backed strategy workspace.`,
          `Queued studies: ${queuedMetric} · Review required: ${reviewMetric}.`,
          diffCue
        ]
      },
      sampleRows,
      sampleTable: buildPlotToolSampleTable(sampleRows)
    }
  };
}

export function buildPlotStudyRows(
  studies: StrategyPlotStudyItem[],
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
    description: `${study.statusText} study retained in the PlotTool workstation. ${study.noteText}`,
    statusLabel: study.statusBadgeLabel,
    statusVariant: study.statusBadgeVariant,
    fields: [
      { label: "Study ID", value: study.id },
      { label: "Status", value: study.statusText },
      { label: "Metric", value: study.metricText },
      { label: "Notebook", value: study.isActive ? "Active PlotTool notebook" : "Retained notebook" },
      { label: "Operator note", value: study.noteText }
    ]
  };
}

export function buildPlotNotebookToolbarItems(
  studies: StrategyPlotStudyItem[],
  selectedStudyId: string | null = resolveSelectedPlotStudyId(studies, null)
): StrategyToolbarItem[] {
  const selectedStudy = selectedStudyId
    ? studies.find((study) => study.id === selectedStudyId) ?? null
    : null;

  return [
    { id: "count", label: "Notebook set", value: `${studies.length} retained` },
    { id: "selected", label: "Selected", value: selectedStudy ? formatText(selectedStudy.title) : "None", active: selectedStudy !== null },
    { id: "lane", label: "Workspace", value: "Strategy" }
  ];
}

function resolveSelectedPlotStudyId(
  studies: StrategyPlotStudyItem[],
  selectedStudyId: string | null
): string | null {
  if (studies.length === 0) {
    return null;
  }

  if (selectedStudyId && studies.some((study) => study.id === selectedStudyId)) {
    return selectedStudyId;
  }

  return studies.find((study) => study.isActive)?.id ?? studies[0].id;
}

export function buildPlotToolMomentsTable(
  moments: StrategyPlotMomentRow[]
): StrategyResultTableState<StrategyPlotMomentRow> {
  return {
    rows: moments,
    hasRows: moments.length > 0,
    caption: "PlotTool moments for the active strategy pair.",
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
  return {
    rows: comparison.map((row) => buildComparisonRow(row, resolvedSelectedRunId, STRATEGY_COMPARISON_DETAIL_PANEL_ID)),
    hasRows: comparison.length > 0,
    caption: "Run comparison evidence returned by the workstation API.",
    emptyText: "No comparison rows returned for the selected pair."
  };
}

export function buildComparisonRow(
  row: RunComparisonRow,
  selectedRunId: string | null = null,
  detailPanelId: string = STRATEGY_COMPARISON_DETAIL_PANEL_ID
): StrategyComparisonTableRow {
  const strategyName = formatText(row.strategyName);
  const modeText = titleCase(formatText(row.mode));
  const statusText = formatText(row.status);
  const netPnlText = formatMoney(row.netPnl, STRATEGY_SIGNED_MONEY);
  const totalReturnText = formatRatioAsPercentValue(row.totalReturn, STRATEGY_SIGNED_RETURN);
  const maxDrawdownText = formatRatioAsPercentValue(row.maxDrawdown, STRATEGY_SIGNED_RETURN);
  const sharpeRatioText = formatNullableNumber(row.sharpeRatio, 3);
  const fillCountText = Number.isFinite(row.fillCount) ? formatCountValue(row.fillCount) : VALUE_STATE_LABELS.unavailable;
  const promotionStateText = formatPromotionState(row.promotionState);
  const evidenceText = buildComparisonEvidenceText(row);
  const artifactCompletenessText = formatArtifactCompleteness(row.artifactCompleteness);
  const warningText = formatCompatibilityWarnings(row.compatibilityWarnings);

  return {
    runId: row.runId,
    strategyName,
    equityText: `Equity ${formatMoney(row.finalEquity, STRATEGY_MONEY)}`,
    modeText,
    modeBadgeVariant: badgeVariantForMode(row.mode),
    statusText,
    statusBadgeVariant: badgeVariantForStatus(row.status),
    netPnlText,
    netPnlTone: toneForSignedValue(row.netPnl),
    totalReturnText,
    totalReturnTone: toneForSignedValue(row.totalReturn),
    maxDrawdownText,
    maxDrawdownTone: toneForDrawdown(row.maxDrawdown),
    sharpeRatioText,
    fillCountText,
    promotionStateText,
    evidenceText,
    artifactCompletenessText,
    warningText,
    detailPanelId,
    detailExpanded: selectedRunId === row.runId,
    rowSelectAriaLabel: `Inspect ${strategyName} comparison evidence`,
    ariaLabel: `${strategyName}: ${statusText}; net P&L ${netPnlText}; return ${totalReturnText}; promotion ${promotionStateText}; ${evidenceText}. ${artifactCompletenessText}. ${warningText}.`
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
      { label: "Final equity", value: row.equityText.replace(/^Equity\s+/, "") },
      { label: "Net P&L", value: row.netPnlText },
      { label: "Return", value: row.totalReturnText },
      { label: "Max drawdown", value: row.maxDrawdownText },
      { label: "Sharpe", value: row.sharpeRatioText },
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

function formatRunDiffAmount(value: number | null | undefined, signed = false): string {
  return formatNumber(value, { signed, maximumFractionDigits: 12, fallback: VALUE_STATE_LABELS.unavailable });
}

function buildDiffMetricRows(metrics: MetricsDiff): StrategyDiffMetricRow[] {
  const netPnlValue = formatRunDiffAmount(metrics.netPnlDelta, true);
  const returnValue = formatRatioAsPercentValue(metrics.totalReturnDelta, STRATEGY_SIGNED_RETURN);
  const fillValue = formatCountValue(metrics.fillCountDelta, { signed: true, fallback: VALUE_STATE_LABELS.unavailable });
  const finalEquityValue = formatRunDiffAmount(metrics.finalEquityDelta ?? null, true);
  const drawdownValue = formatRunDiffAmount(metrics.maxDrawdownDelta ?? null, true);
  const sharpeValue = formatNumber(metrics.sharpeRatioDelta ?? null, { signed: true, minimumFractionDigits: 3, maximumFractionDigits: 3, fallback: VALUE_STATE_LABELS.unavailable });

  return [
    {
      id: "net-pnl-delta",
      label: "Net P&L delta",
      value: netPnlValue,
      tone: toneForSignedValue(metrics.netPnlDelta),
      ariaLabel: `Net P&L delta ${netPnlValue}. Base ${formatRunDiffAmount(metrics.baseNetPnl)}. Target ${formatRunDiffAmount(metrics.targetNetPnl)}.`
    },
    {
      id: "return-delta",
      label: "Return delta",
      value: returnValue,
      tone: toneForSignedValue(metrics.totalReturnDelta),
      ariaLabel: `Return delta ${returnValue}. Base ${formatRatioAsPercentValue(metrics.baseTotalReturn, STRATEGY_SIGNED_RETURN)}. Target ${formatRatioAsPercentValue(metrics.targetTotalReturn, STRATEGY_SIGNED_RETURN)}.`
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
      ariaLabel: `Final equity delta ${finalEquityValue}. Base ${formatRunDiffAmount(metrics.baseFinalEquity ?? null)}. Target ${formatRunDiffAmount(metrics.targetFinalEquity ?? null)}.`
    },
    {
      id: "drawdown-delta",
      label: "Drawdown delta",
      value: drawdownValue,
      tone: toneForDrawdownDelta(metrics.maxDrawdownDelta ?? null),
      ariaLabel: `Max drawdown delta ${drawdownValue}. Base ${formatRunDiffAmount(metrics.baseMaxDrawdown ?? null)}. Target ${formatRunDiffAmount(metrics.targetMaxDrawdown ?? null)}.`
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

function formatPositionEvidence(value: string | number | null | undefined): string {
  const source = parseExactDecimal(value);
  return source ? formatExactDecimal(value, { decimals: source.scale }) ?? VALUE_STATE_LABELS.unavailable : VALUE_STATE_LABELS.unavailable;
}

function formatPositionQuantity(quantity: string | number, unit?: string | null): string {
  return [formatPositionEvidence(quantity), unit].filter(Boolean).join(" ");
}

const positionEvidenceFields = {
  quantity: "Quantity",
  averageCostBasis: "Average cost basis",
  realizedPnl: "Realized P&L",
  unrealizedPnl: "Unrealized P&L"
};

export function formatPositionObservation(observation: PositionDiffObservation): string {
  return (Object.keys(positionEvidenceFields) as Array<keyof typeof positionEvidenceFields>)
    .map(key => `${positionEvidenceFields[key]} ${formatPositionEvidence(observation[key])}`).concat(
      observation.quantityUnit ? [`Quantity unit ${observation.quantityUnit}`] : [],
      observation.ledgerCurrency ? [`Ledger currency ${observation.ledgerCurrency}`] : [],
      observation.asOf ? [`As of ${observation.asOf}`] : []
    ).join(" · ");
}

function buildPositionDiffDetail(row: StrategyDiffChangeRow): StrategyDiffDetailState {
  const item = row.evidence;
  const observations = [
    { label: "Quantity", base: row.baseQuantityText, target: row.targetQuantityText },
    { label: "Total P&L", base: row.basePnlText, target: row.targetPnlText }
  ];
  for (const key of ["averageCostBasis", "realizedPnl", "unrealizedPnl"] as const) {
    observations.push({
      label: positionEvidenceFields[key],
      base: item.changeType === "Added" ? "Absent" : formatPositionEvidence(item.baseObservation?.[key]),
      target: item.changeType === "Removed" ? "Absent" : formatPositionEvidence(item.targetObservation?.[key])
    });
  }
  for (const [key, label] of [["asOf", "As of"], ["ledgerCurrency", "Ledger currency"]] as const) {
    if (item.baseObservation?.[key] || item.targetObservation?.[key]) {
      observations.push({
        label,
        base: item.changeType === "Added" ? "Absent" : item.baseObservation?.[key] ?? VALUE_STATE_LABELS.unavailable,
        target: item.changeType === "Removed" ? "Absent" : item.targetObservation?.[key] ?? VALUE_STATE_LABELS.unavailable
      });
    }
  }
  const fields = item.changeType === "Modified" ? [{ label: "Changed fields", value: item.changedFields?.map(key =>
    Object.hasOwn(positionEvidenceFields, key) ? positionEvidenceFields[key as keyof typeof positionEvidenceFields] : key
  ).join(", ") || VALUE_STATE_LABELS.unavailable }] : [];
  return {
    id: row.key,
    panelId: STRATEGY_DIFF_POSITION_DETAIL_PANEL_ID,
    ariaLabel: `Selected position diff detail for ${row.symbolText}`,
    eyebrow: "Selected position",
    title: row.symbolText,
    subtitle: row.changeTypeText,
    description: "Snapshot amounts are shown as reported. Position currency is unverified.",
    statusLabel: row.changeTypeText,
    statusVariant: row.badgeVariant,
    observations,
    fields
  };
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
      { id: "pnl", label: "P&L", value: formatText(run.pnl) },
      { id: "sharpe", label: "Sharpe", value: formatText(run.sharpe) },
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
      { id: "pnl", label: "P&L", value: formatText(run.pnl) },
      { id: "sharpe", label: "Sharpe", value: formatText(run.sharpe) },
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

function buildPlotExpression(
  activeRun: StrategyRunRecord | null,
  companionRun: StrategyRunRecord | null
): string {
  const primaryKey = sanitizeDomId(activeRun?.strategyName ?? "plottool").replace(/-/g, "_");
  const companionKey = companionRun
    ? sanitizeDomId(companionRun.strategyName).replace(/-/g, "_")
    : null;

  if (companionKey) {
    return `${primaryKey}.spread() vs ${companionKey}.implied_volatility(3m, forward, 100)`;
  }

  return `${primaryKey}.spread() vs ${primaryKey}.implied_volatility(3m, forward, 100)`;
}

function buildComparisonEvidenceText(row: RunComparisonRow): string {
  const ledgerText = row.hasLedger ? "Ledger linked" : "Ledger missing";
  const auditText = row.hasAuditTrail ? "Audit linked" : "Audit missing";
  return `${ledgerText}; ${auditText}`;
}

function formatArtifactCompleteness(completeness: RunComparisonRow["artifactCompleteness"]): string {
  if (!completeness) {
    return "Artifact completeness unavailable";
  }

  const ready = [
    completeness.hasPortfolio ? "portfolio" : null,
    completeness.hasLedger ? "ledger" : null,
    completeness.hasCashFlow ? "cash-flow" : null,
    completeness.hasFills ? "fills" : null,
    completeness.hasAuditTrail ? "audit" : null
  ].filter(Boolean);
  const missing = [
    completeness.hasPortfolio ? null : "portfolio",
    completeness.hasLedger ? null : "ledger",
    completeness.hasCashFlow ? null : "cash-flow",
    completeness.hasFills ? null : "fills",
    completeness.hasAuditTrail ? null : "audit"
  ].filter(Boolean);

  return `Ready ${ready.length}/5 (${ready.join(", ") || "none"}); missing ${missing.join(", ") || "none"}`;
}

function formatCompatibilityWarnings(warnings: string[] | null | undefined): string {
  return warnings && warnings.length > 0
    ? warnings.join(" | ")
    : "No compatibility warnings";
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
    `Compatibility ${formatText(runDiff.compatibilityLevel)}`,
    `Lineage ${formatText(runDiff.lineageRelation)}`,
    `Base ${baseStrategy} (run ${runDiff.baseRunId}, artifact ${formatText(runDiff.baseStrategyArtifactId)})`,
    `Target ${targetStrategy} (run ${runDiff.targetRunId}, artifact ${formatText(runDiff.targetStrategyArtifactId)})`
  ].join(" | ");
}

function ensurePlotToolWorkspaceChartState(workspace: StrategyPlotWorkspaceState): StrategyPlotWorkspaceState {
  if (workspace.scatterChart) {
    return workspace;
  }

  const points = workspace.points ?? [];
  const markerPoint = findLastPlotPoint(points, (point) => point.emphasis) ?? points[points.length - 1] ?? { x: 0, y: 0, emphasis: false };
  const focusPoint = workspace.focusPoint ?? {
    label: "Current marker",
    xValueText: VALUE_STATE_LABELS.unavailable,
    yValueText: VALUE_STATE_LABELS.unavailable,
    detail: `Selected PlotTool marker at x ${markerPoint.x}, y ${markerPoint.y}.`
  };

  return {
    ...workspace,
    xTicks: workspace.xTicks ?? [],
    yTicks: workspace.yTicks ?? [],
    xAxisLabel: workspace.xAxisLabel ?? "Spread (bps)",
    yAxisLabel: workspace.yAxisLabel ?? "3m implied vol",
    points,
    focusPoint,
    scatterChart: buildPlotToolScatterChartState({
      points,
      xTicks: workspace.xTicks ?? [],
      yTicks: workspace.yTicks ?? [],
      xAxisLabel: workspace.xAxisLabel ?? "Spread (bps)",
      yAxisLabel: workspace.yAxisLabel ?? "3m implied vol",
      markerPoint,
      focusPoint,
      chartStudyLabel: workspace.title ?? "PlotTool"
    })
  };
}

function ensurePlotToolStatisticsChartState(statistics: StrategyPlotStatisticsState): StrategyPlotStatisticsState {
  const distributionBars = statistics.distributionBars ?? [];

  return {
    ...statistics,
    distributionBars,
    distributionChart: statistics.distributionChart ?? buildPlotToolDistributionChartState(distributionBars),
    momentsTable: statistics.momentsTable ?? buildPlotToolMomentsTable(statistics.moments ?? []),
    sampleTable: statistics.sampleTable ?? buildPlotToolSampleTable(statistics.sampleRows ?? [])
  };
}

function buildPlotToolScatterChartState({
  points,
  xTicks,
  yTicks,
  xAxisLabel,
  yAxisLabel,
  markerPoint,
  focusPoint,
  chartStudyLabel,
  illustrative = false
}: {
  points: StrategyPlotScatterPoint[];
  xTicks: StrategyPlotAxisTick[];
  yTicks: StrategyPlotAxisTick[];
  xAxisLabel: string;
  yAxisLabel: string;
  markerPoint: StrategyPlotScatterPoint;
  focusPoint: StrategyPlotFocusPointState;
  chartStudyLabel: string;
  illustrative?: boolean;
}): StrategyPlotScatterChartState {
  const labelX = Math.min(markerPoint.x + 10, 512);
  const labelY = Math.max(markerPoint.y - 26, 52);
  const labelText = `${focusPoint.xValueText}, ${focusPoint.yValueText}`;

  return {
    ariaLabel: `${chartStudyLabel} PlotTool scatter chart. Current marker ${labelText}.`,
    titleId: "plottool-scatter-title",
    descriptionId: "plottool-scatter-description",
    title: `${chartStudyLabel} scatter`,
    description: `${xAxisLabel} against ${yAxisLabel}. ${focusPoint.detail}`,
    viewBox: "0 0 640 320",
    gridLines: buildPlotToolGridLines(),
    xTicks,
    yTicks,
    xAxisLabel,
    yAxisLabel,
    trendLine: {
      points: illustrative ? "90,250 150,222 210,198 270,170 330,142 390,114 450,88 510,66 564,54" : "",
      stroke: "var(--chart-up)",
      strokeWidth: 2,
      strokeDasharray: "5 4"
    },
    points: points.map((point, index) => ({
      id: `plot-point-${index}`,
      x: point.x,
      y: point.y,
      radius: point.emphasis ? 5 : 3.25,
      fill: point.emphasis ? "var(--chart-up)" : "var(--chart-ma20)",
      fillOpacity: point.emphasis ? 0.95 : 0.65,
      ariaLabel: `${point.emphasis ? "Emphasized" : "History"} observation ${index + 1}, x ${point.x}, y ${point.y}`
    })),
    marker: {
      x: markerPoint.x,
      y: markerPoint.y,
      radius: 6,
      fill: "var(--state-warn-fg)",
      stroke: "var(--surface-topbar)",
      strokeWidth: 2,
      labelX,
      labelY,
      labelTextX: labelX + 8,
      labelTextY: labelY + 14,
      labelWidth: 96,
      labelHeight: 22,
      labelRadius: 4,
      labelFill: "var(--surface-input)",
      labelStroke: "var(--state-warn-fg)",
      labelText,
      verticalGuide: {
        id: "current-marker-x",
        x1: markerPoint.x,
        y1: 40,
        x2: markerPoint.x,
        y2: 290,
        stroke: "var(--state-warn-fg)",
        strokeWidth: 1,
        strokeDasharray: "4 4",
        opacity: 0.55
      },
      horizontalGuide: {
        id: "current-marker-y",
        x1: 50,
        y1: markerPoint.y,
        x2: 610,
        y2: markerPoint.y,
        stroke: "var(--state-warn-fg)",
        strokeWidth: 1,
        strokeDasharray: "4 4",
        opacity: 0.55
      }
    }
  };
}

function buildPlotToolGridLines(): StrategyPlotChartLine[] {
  const horizontal = [40, 90, 140, 190, 240, 290].map((y) => ({
    id: `h-${y}`,
    x1: 50,
    y1: y,
    x2: 610,
    y2: y,
    stroke: y === 290 ? "var(--chart-grid-major)" : "var(--chart-grid)",
    strokeWidth: 1
  }));
  const vertical = [50, 130, 210, 290, 370, 450, 530, 610].map((x) => ({
    id: `v-${x}`,
    x1: x,
    y1: 40,
    x2: x,
    y2: 290,
    stroke: x === 50 ? "var(--chart-grid-major)" : "var(--chart-grid)",
    strokeWidth: 1
  }));

  return [...horizontal, ...vertical];
}

function buildPlotToolDistributionChartState(bars: number[]): StrategyPlotDistributionChartState {
  return {
    ariaLabel: "PlotTool residual distribution chart",
    bars: bars.map((bar, index) => ({
      id: `distribution-bar-${index}`,
      heightPercent: Math.max(bar, 4),
      tone: index >= 8 && index <= 14 ? "selected" : "base",
      ariaLabel: `Distribution bucket ${index + 1}: ${bar}% density`
    }))
  };
}

const plotToolXTicks: StrategyPlotAxisTick[] = [
  { value: 40, label: "20" },
  { value: 120, label: "40" },
  { value: 200, label: "60" },
  { value: 280, label: "80" },
  { value: 360, label: "100" },
  { value: 440, label: "140" },
  { value: 520, label: "180" },
  { value: 600, label: "200" }
];

const plotToolYTicks: StrategyPlotAxisTick[] = [
  { value: 44, label: "120" },
  { value: 98, label: "100" },
  { value: 152, label: "80" },
  { value: 206, label: "60" },
  { value: 260, label: "40" }
];

const plotToolScatterPoints: StrategyPlotScatterPoint[] = [
  { x: 90, y: 250, emphasis: false },
  { x: 105, y: 244, emphasis: false },
  { x: 118, y: 238, emphasis: false },
  { x: 132, y: 232, emphasis: true },
  { x: 148, y: 224, emphasis: false },
  { x: 164, y: 216, emphasis: false },
  { x: 180, y: 208, emphasis: false },
  { x: 196, y: 200, emphasis: false },
  { x: 214, y: 192, emphasis: true },
  { x: 230, y: 184, emphasis: false },
  { x: 246, y: 176, emphasis: false },
  { x: 264, y: 168, emphasis: false },
  { x: 282, y: 160, emphasis: false },
  { x: 300, y: 152, emphasis: true },
  { x: 318, y: 144, emphasis: false },
  { x: 336, y: 136, emphasis: false },
  { x: 356, y: 128, emphasis: false },
  { x: 374, y: 120, emphasis: false },
  { x: 394, y: 112, emphasis: true },
  { x: 414, y: 104, emphasis: false },
  { x: 434, y: 96, emphasis: false },
  { x: 456, y: 88, emphasis: false },
  { x: 478, y: 80, emphasis: false },
  { x: 500, y: 74, emphasis: true },
  { x: 520, y: 68, emphasis: false },
  { x: 542, y: 62, emphasis: false },
  { x: 564, y: 56, emphasis: false }
];

const plotToolDistributionBars = [12, 20, 28, 39, 50, 64, 75, 86, 94, 100, 96, 89, 80, 69, 57, 46, 36, 28, 22, 18, 14, 11, 8, 5];

const plotToolSampleRows: StrategyPlotSampleRow[] = [
  {
    id: "row-1",
    timestamp: "2026-04-25",
    spreadText: "88.40",
    impliedVolText: "73.80",
    zScoreText: "+1.14",
    signalText: "Crowded vol",
    tone: "warning"
  },
  {
    id: "row-2",
    timestamp: "2026-04-24",
    spreadText: "82.10",
    impliedVolText: "69.20",
    zScoreText: "+0.74",
    signalText: "Carry stable",
    tone: "success"
  },
  {
    id: "row-3",
    timestamp: "2026-04-23",
    spreadText: "77.40",
    impliedVolText: "64.50",
    zScoreText: "+0.32",
    signalText: "Neutral",
    tone: "default"
  },
  {
    id: "row-4",
    timestamp: "2026-04-22",
    spreadText: "69.90",
    impliedVolText: "59.10",
    zScoreText: "-0.18",
    signalText: "Compression",
    tone: "default"
  },
  {
    id: "row-5",
    timestamp: "2026-04-21",
    spreadText: "62.80",
    impliedVolText: "53.40",
    zScoreText: "-0.74",
    signalText: "Mean reversion",
    tone: "success"
  }
];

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

function toneForSignedValue(value: number | null | undefined): StrategyComparisonValueTone {
  if (typeof value !== "number" || !Number.isFinite(value) || value === 0) {
    return "muted";
  }

  return value > 0 ? "success" : "danger";
}

function toneForDrawdown(value: number | null | undefined): StrategyComparisonValueTone {
  if (typeof value !== "number" || !Number.isFinite(value) || value === 0) {
    return "muted";
  }

  return value < 0 ? "danger" : "success";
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

function findLastPlotPoint<T>(items: T[], predicate: (item: T) => boolean): T | undefined {
  for (let index = items.length - 1; index >= 0; index -= 1) {
    if (predicate(items[index])) {
      return items[index];
    }
  }

  return undefined;
}
