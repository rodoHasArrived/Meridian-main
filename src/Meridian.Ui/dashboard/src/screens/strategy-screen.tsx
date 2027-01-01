import { CandidateControls, CandidateDecision, ComparableBasis, candidateName } from "./strategy-screen.candidate-review";
import { useCandidatePackets } from "./strategy-screen.candidates";
import { investigationPath, runContext } from "@/lib/run-context";
import { useRunHistory } from "./use-run-history";
import { StrategyPaperReplay } from "./strategy-paper-replay";
import { ChartEvidenceView, type ChartEvidence } from "@/components/charts/chart-evidence";
import { PageHeading } from "@/components/ui/page-heading";
import { RunComparisonOverlayCharts, RunCompareTray } from "@/screens/strategy-screen.comparison";
import { Histogram } from "@/components/charts";
import { CompareToggle } from "@/components/charts/SelectionCompare";
import { Sparkline } from "@/components/charts/Sparkline";
import { LinkedRunNotice, useLinkedStrategyRun } from "./strategy-screen.linked-run";
import { RunReviewSourceList, useRunComparisonNavigation, useRunReviewNavigation } from "./strategy-screen.review-sources";
import { PromotionReviewBlockers, PromotionReviewForm } from "./strategy-screen.promotion-review-form";
import { StrategyRunParityPanel } from "./strategy-screen.parity";
import { StrategyRunResearchComparisonPanel } from "./strategy-screen.research-comparison";
import { StrategyRunMonitoringPanel } from "./strategy-screen.run-monitoring";
import { StrategyRunReviewPanel } from "./strategy-screen.run-review";
import { StrategyRunReviewQueuePanel } from "./strategy-screen.review-queue";
import { StrategyRunDeploymentDraftPanel } from "./strategy-screen.deployment-draft";
import { StrategyRunThesisPanel } from "./strategy-screen.thesis";
import { StrategyVersionDiffPanel } from "./strategy-screen.version-diff";
import { StrategyReplayProvenance } from "./strategy-screen.replay-provenance";
import { BiasDisclosurePanel } from "@/components/meridian/bias-disclosure-panel";
import { RunExecutionAssumptionsPanel } from "@/components/meridian/run-execution-assumptions-panel";
import { StrategyDiffDetailPanel } from "./strategy-screen.diff-detail-panel";
import { DetailFields } from "@/components/meridian/detail-pane";
import { DetailRail } from "@/components/meridian/detail-rail";
import { EntityLink } from "@/components/meridian/entity-inspector";
import { QuantNotebook } from "@/components/meridian/quant-notebook";
import { useQuantNotebookViewModel } from "@/components/meridian/quant-notebook.view-model";
import { StatStrip } from "@/components/meridian/stat-strip";
import { KpiProvider } from "@/lib/kpi-context";
import { workspaceKpiIds } from "@/lib/kpi-registry";
import { StrategyRobustness } from "@/components/meridian/strategy-robustness";
import { tableColumnsWithExport, TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { EntitySummary, ToolbarStrip, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { SeverityBadge } from "@/components/operations";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import {
  Card,
  CardContent,
  CardDescription,
  CardHeader,
  CardTitle
} from "@/components/ui/card";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle
} from "@/components/ui/dialog";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { eyebrowClassName } from "@/design-system/label-case";
import { formatNumber, VALUE_STATE_LABELS } from "@/lib/format";
import { exportTableQuery } from "@/lib/table-workbench";
import { cn } from "@/lib/utils";
import { StrategyRunEquityPathCompare } from "@/screens/strategy-screen.equity-paths";
import type {
  StrategyComparisonTableRow,
  StrategyDiffChangeRow,
  StrategyParameterChangeRow,
  StrategyPlotMomentRow,
  StrategyPlotSampleRow,
  StrategyPlotStatisticsState,
  StrategyPlotStudyDetailState,
  StrategyPlotStudyItem,
  StrategyPlotWorkspaceState,
  StrategyPromotionHistoryRow,
  StrategyRunTableRow
} from "@/screens/strategy-screen.view-model";
import { formatPositionObservation, buildStrategyEquityPathCompareItem, useStrategyRunLibraryViewModel } from "@/screens/strategy-screen.view-model";
import type { StrategyWorkspaceResponse } from "@/types";
import {
  BookOpenText,
  ChartScatter,
  Network,
  Sigma
} from "lucide-react";
import { useEffect, useMemo, useRef, useCallback } from "react";
import { Link, useLocation, useNavigate } from "react-router-dom";
import { StrategyOverviewHub } from "./strategy-overview-hub";
import { toSeverity } from "@/design-system/status-styles";

interface StrategyScreenProps {
  fundAccountId?: string | null;
  data: StrategyWorkspaceResponse | null;
}

const comparisonValueToneClass = {
  success: "text-success",
  danger: "text-danger",
  muted: "text-muted-foreground"
} as const;

const diffMetricToneClass = {
  success: "text-success",
  danger: "text-danger",
  muted: "text-muted-foreground"
} as const;

const plotToneClass = {
  default: "text-foreground",
  success: "text-success",
  warning: "text-warning",
  danger: "text-danger"
} as const;

const promotionTitleToneClass = {
  success: "text-success",
  danger: "text-danger"
} as const;

const sampleToneBadgeVariant = {
  default: "outline",
  success: "success",
  warning: "warning",
  danger: "danger"
} as const;

/** Map a raw run status string onto a Concrete operator severity. Covers the full
 * `StrategyRunRecord.status` union (`Running` · `Queued` · `Needs Review` · `Completed`) plus
 * common backend variants so no valid status silently falls through to the neutral `info` gray:
 * Completed→ready, Needs Review→review, Running→action, failure states→blocked, Queued/unknown→info. */
function strategyRunSeverityStatus(status: string): string {
  const key = status.trim().toLowerCase();
  if (key === "completed" || key === "complete" || key === "done" || key === "passed") return "ready";
  if (key === "needs review" || key === "needsreview" || key === "review" || key === "review required" || key === "reviewrequired") return "review";
  if (key === "failed" || key === "cancelled" || key === "canceled" || key === "error" || key === "blocked") return "blocked";
  if (key === "running" || key === "inprogress" || key === "in progress") return "action";
  return "info";
}

const plotToolMomentColumns: DenseDataTableColumn<StrategyPlotMomentRow>[] = [
  {
    id: "metric",
    label: "Metric",
    className: "text-muted-foreground",
    render: (moment) => moment.label
  },
  {
    id: "value",
    label: "Value",
    className: "font-mono",
    render: (moment) => moment.value
  },
  {
    id: "benchmark",
    label: "Benchmark",
    className: "text-muted-foreground",
    render: (moment) => moment.benchmark
  }
];

const diffPositionColumns: DenseDataTableColumn<StrategyDiffChangeRow>[] = [
  {
    id: "symbol",
    label: "Symbol",
    className: "font-mono font-semibold text-foreground",
    render: (row) => row.symbolText
  },
  {
    id: "change",
    label: "Change",
    render: (row) => <Badge variant={row.badgeVariant}>{row.changeTypeText}</Badge>
  },
  {
    id: "quantity",
    label: "Quantity change",
    align: "right",
    className: "font-mono",
    render: (row) => row.quantityText
  },
  {
    id: "pnl",
    label: "Reported P&L (base → target)",
    align: "right",
    className: "font-mono",
    render: (row) => row.pnlText
  }
];

const diffParameterColumns: DenseDataTableColumn<StrategyParameterChangeRow>[] = [
  {
    id: "parameter",
    label: "Parameter",
    className: "font-mono font-semibold text-foreground",
    render: (row) => row.key
  },
  {
    id: "base",
    label: "Base",
    className: "font-mono text-muted-foreground",
    render: (row) => row.baseValueText
  },
  {
    id: "target",
    label: "Target",
    className: "font-mono",
    render: (row) => row.targetValueText
  }
];

const plotToolObservationColumns: DenseDataTableColumn<StrategyPlotSampleRow>[] = [
  {
    id: "date",
    label: "Date",
    className: "text-muted-foreground",
    render: (row) => row.timestamp
  },
  {
    id: "spread",
    label: "Spread",
    className: "font-mono",
    render: (row) => row.spreadText
  },
  {
    id: "implied-vol",
    label: "Implied volatility",
    className: "font-mono",
    render: (row) => row.impliedVolText
  },
  {
    id: "z-score",
    label: "Z-score",
    className: "font-mono",
    render: (row) => <span className={plotToneClass[row.tone]}>{row.zScoreText}</span>
  },
  {
    id: "signal",
    label: "Signal",
    render: (row) => <Badge variant={sampleToneBadgeVariant[row.tone]}>{row.signalText}</Badge>
  }
];

type StrategyRouteViewId = "overview" | "promotions" | "lab";

export function resolveStrategyRouteView(pathname: string): StrategyRouteViewId {
  // Match the segment right after /strategy so a dynamic parameter deeper in
  // the path can never collide with a view keyword.
  const segments = pathname.split("/").filter(Boolean);
  if (segments[1] === "promotions") {
    return "promotions";
  }

  if (segments[1] === "lab") {
    return "lab";
  }

  return "overview";
}

const strategyRouteViewCopy: Record<StrategyRouteViewId, { title: string; description: string }> = {
  overview: {
    title: "Strategy overview",
    description: "Review recent strategy runs and open the one you want to work on."
  },
  promotions: {
    title: "Promotion review",
    description: "Compare saved runs and decide which to promote to paper trading."
  },
  lab: {
    title: "Strategy Lab",
    description: "Inspect retained observations and study results."
  }
};

export function StrategyScreen(props: StrategyScreenProps) {
  const { pathname } = useLocation();
  return (
    <KpiProvider models={{ strategy: props.data }}>
      <StrategyScreenContent key={JSON.stringify([props.fundAccountId, pathname])} {...props} />
    </KpiProvider>
  );
}

function StrategyScreenContent({ data: recent, fundAccountId }: StrategyScreenProps) {
  const history = useRunHistory(recent, fundAccountId);
  const library = history.data;
  const navigate = useNavigate();
  const { pathname, search } = useLocation();
  const routeView = resolveStrategyRouteView(pathname);
  const routeCopy = strategyRouteViewCopy[routeView];
  const showLab = routeView === "lab";
  const showRuns = routeView === "promotions";
  const linkedRun = useLinkedStrategyRun(search, showRuns, library);
  const data = linkedRun.data;
  const scope = showRuns ? JSON.stringify(["strategy.promotions.candidates.v1", fundAccountId ?? null]) : undefined;
  const vm = useStrategyRunLibraryViewModel(data, undefined, scope);
  const packetIds = useMemo(() => vm.selectedIds.filter(id =>
    vm.runs.some(run => run.id === id) || vm.comparison.some(row => row.runId === id)
  ), [vm.selectedIds, vm.runs, vm.comparison]);
  const packets = useCandidatePackets(packetIds, fundAccountId ?? undefined);
  const detachComparisonLink = useCallback(() => {
    const params = new URLSearchParams(search);
    if (vm.promoteState === "approving" || !params.has("compare")) return;
    params.delete("compare");
    params.delete("diff");
    navigate({ pathname, search: params.toString() }, { replace: true });
  }, [navigate, pathname, search, vm.promoteState]);
  const toggleCandidate = useCallback((id: string) => {
    detachComparisonLink();
    vm.toggleRun(id);
  }, [detachComparisonLink, vm]);
  const transfer = (ids: string[]) => {
    detachComparisonLink();
    return vm.transferCandidates(ids);
  };
  const paperReview = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (vm.showPromotePanel) paperReview.current?.focus();
  }, [vm.showPromotePanel]);
  const diffResults = useRef<HTMLDivElement>(null);
  const comparisonResults = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (vm.showDiffPanel) diffResults.current?.focus();
  }, [vm.showDiffPanel]);
  useEffect(() => {
    if (vm.showComparisonPanel) comparisonResults.current?.focus();
  }, [vm.showComparisonPanel]);
  const comparisonLink = useRef<HTMLButtonElement>(null);
  const plotToolTabRefs = useRef<Record<string, HTMLButtonElement | null>>({});
  useRunReviewNavigation(search, showRuns, vm.runs, vm.openRunDetailById);
  useRunComparisonNavigation(search, showRuns, ids =>
    vm.compareLinkedRuns(ids, runContext(search).get("diff") === "1"));
  const selectedRunStrategyName = vm.runs.find((run) => run.id === vm.selectedRunDetail?.runId)?.strategyName ?? null;

  const investigate = useCallback((id: string) => {
    const next = runContext(search);
    next.set("origin", "library");
    next.delete("compare");
    next.delete("diff");
    if (vm.showDiffPanel) next.set("diff", "1");
    if (vm.selectedIds.length >= 2) next.set("compare", vm.selectedIds.join(","));
    return <Link className="underline" to={investigationPath(id, next)} aria-label={"Investigate result " + id}>Investigate result</Link>;
  }, [search, vm.selectedIds, vm.showDiffPanel]);
  const runColumns = useMemo<TableWorkbenchColumn<StrategyRunTableRow>[]>(() => [
    {
      id: "compare",
      label: "",
      srLabel: "Select for comparison",
      render: (run) => (
        <input
          type="checkbox"
          aria-label={run.selectAriaLabel}
          checked={run.selectedForComparison}
          onChange={() => toggleCandidate(run.id)}
          className="h-4 w-4 rounded border-border bg-background text-primary focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40"
        />
      )
    },
    {
      id: "strategy",
      label: "Strategy",
      exportValue: run => run.strategyName,
      render: (run) => <div><EntityLink record={{ kind: "run", id: run.id, label: run.strategyName,
        workspaceHref: `/strategy/promotions?runId=${encodeURIComponent(run.id)}`,
        summary: [{ label: "Mode", value: run.modeLabel }, { label: "Status", value: run.statusText },
          { label: "P&L", value: run.pnlText }, { label: "Return", value: run.returnText }, { label: "Sharpe", value: run.sharpeText }] }} /><p>{investigate(run.id)}</p></div>
    },
    {
      id: "mode",
      label: "Mode",
      exportValue: run => run.mode,
      render: (run) => <Badge variant={run.modeBadgeVariant}>{run.modeLabel}</Badge>
    },
    {
      id: "engine",
      label: "Engine",
      exportValue: run => run.engineText,
      render: (run) => run.engineText
    },
    {
      id: "reproducibility",
      label: "Market data",
      exportValue: run => run.marketData?.label ?? null,
      render: (run) => run.marketData
        ? <span title={run.marketData.explanation}>{run.marketData.label}</span>
        : <span className="text-muted-foreground">Not applicable</span>
    },
    {
      id: "status",
      label: "Status",
      exportValue: run => run.statusText,
      render: (run) => <SeverityBadge status={strategyRunSeverityStatus(run.statusText)} label={run.statusText} />
    },
    {
      id: "pnl",
      label: "P&L",
      exportValue: run => run.pnlText,
      align: "right",
      className: "font-mono",
      render: (run) => run.pnlText
    },
    {
      id: "return",
      label: "Return",
      exportValue: run => run.returnText,
      align: "right",
      className: "font-mono",
      render: (run) => run.returnText
    },
    {
      id: "sharpe",
      label: "Sharpe",
      exportValue: run => run.sharpeText,
      align: "right",
      className: "font-mono",
      render: (run) => run.sharpeText
    },
    {
      id: "drawdown", label: "Drawdown amount", align: "right",
      exportValue: run => run.raw.maxDrawdown,
      render: run => run.raw.maxDrawdown == null ? VALUE_STATE_LABELS.unavailable : <span title="Retained maximum drawdown amount in the run's denomination; denomination is not supplied by this source.">{formatNumber(run.raw.maxDrawdown)}</span>
    },
    {
      id: "trend", label: "Run equity trend",
      render: run => {
        const values = run.raw.trendValues;
        const dates = run.raw.trendDates;
        if (!values?.length || values.length !== dates?.length || values.some(value => !Number.isFinite(value))) return <span className="text-muted-foreground">History unavailable</span>;
        return <div><Sparkline points={values} /><span className="text-xs">{dates[0]} – {dates.at(-1)}</span>
          <details className="text-xs"><summary>Trend values</summary><dl>{values.map((value, index) => <div key={dates[index]}><dt>{dates[index]}</dt><dd>{formatNumber(value)}</dd></div>)}</dl></details></div>;
      }
    },
    {
      id: "updated",
      label: "Updated",
      exportValue: run => run.lastUpdatedText,
      render: (run) => <span className="font-mono text-xs text-muted-foreground">{run.lastUpdatedText}</span>
    },
    {
      // A button with aria-pressed, never a checkbox: this set (up to six runs, chart only) is
      // separate from the two-to-four-run comparison selection in the first column. The visible word
      // stays "Chart" in both states, so the accessible name always contains it (label in name)
      // and the name of a toggle does not change with its state; the glyph, the pressed styling
      // and aria-pressed carry the state.
      id: "equity-path",
      label: "Equity path",
      render: (run) => (
        <CompareToggle
          item={buildStrategyEquityPathCompareItem(run.raw, vm.runs)}
          label="Chart"
          pressedLabel="Chart"
          actionLabel={(item) => `Chart equity path for ${item.title}`}
          fullReason={(max) => `Equity path set is full (${max}). Remove a run to chart another.`}
        />
      )
    }
  ], [investigate, vm, toggleCandidate]);

  const promotionHistoryColumns = useMemo<DenseDataTableColumn<StrategyPromotionHistoryRow>[]>(() => [
    {
      id: "strategy",
      label: "Strategy",
      render: (record) => (
        <span className="font-semibold text-foreground">{record.strategyName}</span>
      )
    },
    {
      id: "route",
      label: "Route",
      render: (record) => record.routeText
    },
    {
      id: "decision",
      label: "Decision",
      render: (record) => record.decisionText
    },
    {
      id: "sharpe",
      label: "Sharpe",
      align: "right",
      render: (record) => record.qualifyingSharpeText
    },
    {
      id: "promoted",
      label: "Promoted",
      render: (record) => <span className="font-mono text-xs">{record.promotedAtText}</span>
    }
  ], []);

  const comparisonColumns = useMemo<DenseDataTableColumn<StrategyComparisonTableRow>[]>(() => [
    {
      id: "strategy",
      label: "Strategy",
      render: (row) => (
        <div><strong>{row.strategyName}</strong><p>{investigate(row.runId)}</p></div>
      )
    },
    {
      id: "mode",
      label: "Mode",
      render: (row) => <Badge variant={row.modeBadgeVariant}>{row.modeText}</Badge>
    },
    {
      id: "status",
      label: "Status",
      render: (row) => <SeverityBadge status={toSeverity(row.statusBadgeVariant)} label={row.statusText} />
    },
    {
      id: "net-pnl",
      label: "Net P&L amount",
      align: "right",
      className: "font-mono",
      render: (row) => <span className={comparisonValueToneClass[row.netPnlTone]}>{row.netPnlText}</span>
    },
    {
      id: "return",
      label: "Return",
      align: "right",
      className: "font-mono",
      render: (row) => <span className={comparisonValueToneClass[row.totalReturnTone]}>{row.totalReturnText}</span>
    },
    {
      id: "drawdown",
      label: "Max drawdown amount",
      align: "right",
      className: "font-mono",
      render: (row) => <span className={comparisonValueToneClass[row.maxDrawdownTone]}>{row.maxDrawdownText}</span>
    },
    {
      id: "sharpe",
      label: "Sharpe",
      align: "right",
      className: "font-mono",
      render: (row) => row.sharpeRatioText
    },
    {
      id: "fills",
      label: "Fills",
      align: "right",
      className: "font-mono",
      render: (row) => row.fillCountText
    }
  ], [investigate]);

  // Keep this after every hook call: an early return before the useMemo columns would
  // change the hook order when the strategy slice arrives and crash the mounted screen.
  if (!data && history.failed) {
    return <p role="alert">Run history unavailable. <Button variant="outline" size="sm" onClick={history.retry}>Retry history</Button></p>;
  }
  if (!data) {
    return (
      <Card
        role={vm.loadingState.role}
        aria-busy={vm.loadingState.ariaBusy}
        aria-live={vm.loadingState.ariaLive}
        aria-labelledby={vm.loadingState.titleId}
        aria-describedby={vm.loadingState.detailId}
        className="panel-surface border-[var(--state-pending-bd)] bg-[var(--state-pending-bg)]"
      >
        <CardHeader className="space-y-3">
          <div className="flex flex-wrap items-center gap-2">
            <Badge
              variant="outline"
              className="border-[var(--state-pending-bd)] bg-[var(--state-pending-bg)] text-[var(--state-pending-fg)]"
              dot
            >
              {vm.loadingState.badgeLabel}
            </Badge>
            <span className="toolbar-chip" aria-label={`Route ${vm.loadingState.routeLabel}`}>
              <span className="text-muted-foreground">Route</span>
              <b>{vm.loadingState.routeLabel}</b>
            </span>
          </div>
          <CardTitle id={vm.loadingState.titleId}>{vm.loadingState.title}</CardTitle>
          <CardDescription id={vm.loadingState.detailId}>{vm.loadingState.detail}</CardDescription>
        </CardHeader>
      </Card>
    );
  }

  return (
    <div className="space-y-5">
      {/* Route heading first; workspace-wide metrics follow. The sidebar is the only
          sub-route navigation (no in-page tab strip). */}
      <section
        role="region"
        aria-label="Strategy workspace context"
        className="flex flex-wrap items-end justify-between gap-3"
      >
        <PageHeading title={routeCopy.title} purpose={routeCopy.description} descriptionKey={`strategy:${routeCopy.title}`} />
      </section>

      <KpiProvider models={{ strategy: { ...data, metrics: data.metrics.map(metric => ({ ...metric, basis: metric.basis ?? "Retained strategy run summaries", source: metric.source ?? "Authorized Strategy workspace run population" })) } }}>
        <StatStrip ids={workspaceKpiIds("strategy", data.metrics)} label="Strategy headline metrics" source="Strategy workspace" figureSource="strategy" />
      </KpiProvider>
      {showLab && vm.plotTool.analyticsEvidenceStatus === "Illustrative" ? <p role="status" className="border-l-2 border-warning px-3 py-2 text-xs">Development example · Simulated observations</p> : null}

      {history.failed && <p role="status">Run history unavailable. Showing loaded results. <Button variant="outline" size="sm" onClick={history.retry}>Retry history</Button></p>}
      {routeView === "overview" ? <StrategyOverviewHub vm={vm} /> : null}

      {showLab ? <StrategyPaperReplay /> : null}

      {showRuns && <div className="sticky top-0 z-10 max-h-[35vh] space-y-1 overflow-auto rounded-md border bg-background p-2 shadow-sm">
          <RunCompareTray
            controls={id => <CandidateControls vm={vm} packets={packets} id={id} />}
            selectedRuns={vm.comparisonSelection}
            notice={vm.selectionNotice}
            onRemove={toggleCandidate}
            onClear={() => { detachComparisonLink(); vm.clearRunSelection(); }}
          />
          <div className="flex flex-wrap items-center justify-between gap-2">
            <div>
              <p className={vm.selectedIds.length ? "sr-only" : "text-sm font-semibold"}>{vm.selectionText}</p>
              {!vm.unavailable.length && <p className="sr-only">{vm.selectionDetail}</p>}
            </div>
            <div className="flex flex-wrap gap-2">
              {vm.evidenceAction ? (
                <Button asChild variant="outline">
                  <Link to={vm.evidenceAction.href} aria-label={vm.evidenceAction.ariaLabel}>
                    <Network className="h-4 w-4" />
                    {vm.evidenceAction.label}
                  </Link>
                </Button>
              ) : null}
              <Button size="sm"
                variant="secondary"
                onClick={() => void vm.loadPromotionHistory()}
                disabled={vm.promotionHistoryCommand.disabled}
                disabledReason={vm.promotionHistoryCommand.disabledReason}
                busy={vm.promotionHistoryCommand.busy}
                busyLabel={vm.promotionHistoryCommand.label}
                aria-label={vm.promotionHistoryCommand.ariaLabel}
              >
                {vm.promotionHistoryCommand.label}
              </Button>
              <Button size="sm"
                variant="outline"
                onClick={() => void vm.compareSelectedRuns()}
                disabled={vm.compareCommand.disabled}
                disabledReason={vm.compareCommand.disabledReason}
                busy={vm.compareCommand.busy}
                busyLabel={vm.compareCommand.label}
                aria-label={vm.compareCommand.ariaLabel}
              >
                {vm.compareCommand.label}
              </Button>
              {vm.showComparisonPanel && (
                <Button ref={comparisonLink} variant="secondary" onClick={() => comparisonResults.current?.focus()}>
                  Inspect comparison
                </Button>
              )}
              <Button size="sm"
                variant="outline"
                onClick={() => void vm.diffSelectedRuns()}
                disabled={vm.diffCommand.disabled}
                disabledReason={vm.diffCommand.disabledReason}
                busy={vm.diffCommand.busy}
                busyLabel={vm.diffCommand.label}
                aria-label={vm.diffCommand.ariaLabel}
              >
                {vm.diffCommand.label}
              </Button>
              <Button size="sm"
                variant="default"
                onClick={() => void vm.promoteSelectedRun()}
                disabled={vm.promoteCommand.disabled}
                disabledReason={vm.promoteCommand.disabledReason}
                busy={vm.promoteCommand.busy}
                busyLabel={vm.promoteCommand.label}
                aria-label={vm.promoteCommand.ariaLabel}
              >
                {vm.promoteCommand.label}
              </Button>
            </div>
          </div>

        <div className="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
          {[vm.compareCommand, vm.diffCommand, vm.promoteCommand].map(command => command.disabledReason &&
            <span key={command.label}><b>{command.label}</b> · {command.disabledReason}</span>)}
        </div>
      </div>}
      {showRuns && <span className="sr-only" aria-live="polite">{vm.statusAnnouncement}</span>}
      {showLab || (showRuns && (vm.showPromotePanel || vm.actionError)) ? (
      <Card>
        {showLab ? (
        <CardHeader>
          <div className="flex flex-col gap-4 xl:flex-row xl:items-start xl:justify-between">
            <div className="space-y-2">
              <CardTitle className="flex items-center gap-2">
                <ChartScatter className="h-5 w-5 text-primary" />
                PlotTool workstation
              </CardTitle>
              <CardDescription>
                <Link to={{ pathname: "/strategy/promotions", search }} className="font-semibold text-primary underline">
                  View run history
                </Link>
              </CardDescription>
            </div>
            <div className="flex flex-wrap items-center justify-end gap-2">
              <div
                role="tablist"
                aria-label="PlotTool views"
                className="inline-flex rounded-md border border-border/70 bg-secondary/25 p-1"
                onKeyDown={(event) => {
                  const focusTargetTabId = vm.selectPlotToolViewForKey(event.key);
                  if (focusTargetTabId) {
                    event.preventDefault();
                    plotToolTabRefs.current[focusTargetTabId]?.focus();
                  }
                }}
              >
                {vm.plotToolTabs.map((tab) => (
                  <Button
                    key={tab.id}
                    type="button"
                    variant={tab.buttonVariant}
                    role="tab"
                    aria-selected={tab.selected}
                    aria-controls={tab.panelId}
                    aria-label={tab.ariaLabel}
                    tabIndex={tab.tabIndex}
                    id={tab.tabId}
                    ref={(node) => {
                      plotToolTabRefs.current[tab.tabId] = node;
                    }}
                    onClick={() => vm.selectPlotToolView(tab.id)}
                  >
                    {tab.label}
                  </Button>
                ))}
              </div>
            </div>
          </div>
        </CardHeader>
        ) : (
          <CardHeader>
            <div className="eyebrow-label">Run decisions</div>
            <CardTitle>Comparison and promotion controls</CardTitle>
            <CardDescription>Compare two to four candidates or inspect differences between two. Paper promotion requires separate approval.</CardDescription>
          </CardHeader>
        )}
        <CardContent className="space-y-4">
          {showRuns ? (
          <>

          {vm.actionError && (
            <div role="alert" className="rounded-lg border border-danger/40 bg-danger/10 px-4 py-3 text-sm text-danger">
              {vm.actionError}
            </div>
          )}

          {vm.showPromotePanel && (
            <div
              ref={paperReview} tabIndex={-1}
              role={vm.promotionPanel.statusRole}
              aria-live={vm.promotionPanel.statusLive}
              aria-label={vm.promotionPanel.panelLabel}
              className="space-y-3 rounded-lg border border-border/70 bg-secondary/15 p-4"
            >
              <div className={eyebrowClassName(vm.promotionPanel.panelLabel)}>{vm.promotionPanel.panelLabel}</div>
              {vm.selectedIds.length === 1 && vm.focus && <strong>{candidateName({ vm, packets }, vm.focus)} · {vm.focus}</strong>}
              {vm.promoteError && (
                <div role="alert" className="rounded-lg border border-danger/30 bg-danger/10 px-3 py-2 text-sm text-danger">
                  {vm.promoteError}
                </div>
              )}
              {vm.promotionPanel.evaluation && (
                <div className="space-y-2 text-sm">
                  <div className="flex items-center gap-2">
                    <span className={cn("font-semibold", promotionTitleToneClass[vm.promotionPanel.evaluation.titleTone])}>
                      {vm.promotionPanel.evaluation.title}
                    </span>
                    <span className="text-muted-foreground">·</span>
                    <span className="text-muted-foreground">{vm.promotionPanel.evaluation.reason}</span>
                  </div>
                  <div className="flex flex-wrap gap-4 font-mono text-xs text-muted-foreground">
                    {vm.promotionPanel.evaluation.metricRows.map((metric) => (
                      <span key={metric.id}>{metric.label} {metric.value}</span>
                    ))}
                  </div>
                  {vm.promotionPanel.evaluation.hasBlockingReasons && (
                    <ul
                      aria-label={vm.promotionPanel.evaluation.blockingListLabel}
                      className="list-inside list-disc space-y-1 text-xs text-danger"
                    >
                      {vm.promotionPanel.evaluation.blockingReasons.map((reason) => (
                        <li key={reason.id}>{reason.text}</li>
                      ))}
                    </ul>
                  )}
                </div>
              )}
              <PromotionReviewBlockers blockers={vm.promotionPanel.reviewBlockers} />
              {vm.promotionPanel.approval && (
                <div className="space-y-2">
                  <div className="text-sm font-semibold text-success">{vm.promotionPanel.approval.title}</div>
                  <p className="font-mono text-xs text-muted-foreground">{vm.promotionPanel.approval.detail}</p>
                  <Button
                    size="sm"
                    aria-label={vm.promotionPanel.approval.actionAriaLabel}
                    onClick={() => {
                      if (vm.promotionPanel.approval) {
                        const link = new URL(vm.promotionPanel.approval.actionHref, window.location.origin);
                        const scope = runContext(search);
                        for (const key of ["fundAccountId", "from", "to", "date", "asOf"]) {
                          const value = scope.get(key);
                          if (value) link.searchParams.set(key, value);
                        }
                        link.searchParams.set("origin", "library");
                        navigate(link.pathname + link.search + link.hash);
                      }
                    }}
                  >
                    {vm.promotionPanel.approval.actionLabel}
                  </Button>
                </div>
              )}
              {vm.promotionPanel.showApprovalForm && (
                <PromotionReviewForm
                  form={vm.promotionApprovalForm}
                  onChange={vm.updatePromotionReview}
                  onSubmit={() => void vm.confirmPromotion()}
                  onCancel={vm.cancelPromotion}
                />
              )}
              {vm.promotionPanel.showIneligibleDismiss && (
                <Button size="sm" variant="ghost" onClick={vm.cancelPromotion}>Dismiss</Button>
              )}
            </div>
          )}
          </>
          ) : null}

          {showLab ? (vm.activePlotToolView === "workspace" ? (
            <PlotToolWorkspacePanel
              vm={vm.plotTool.workspace}
              sampleTable={vm.plotTool.statistics.sampleTable}
              hasRuns={vm.runs.length > 0}
              studies={vm.plotTool.studies}
              selectedStudyId={vm.selectedPlotStudyId}
              selectedStudyDetail={vm.selectedPlotStudyDetail}
              studyDetailPanelId={vm.selectedPlotStudyDetailPanelId}
              onStudySelect={vm.selectPlotStudy}
            />
          ) : (
            <PlotToolStatisticsPanel vm={vm.plotTool.statistics} hasRuns={vm.runs.length > 0} />
          )) : null}
        </CardContent>
      </Card>
      ) : null}

      {showRuns ? (
      <>
      <LinkedRunNotice status={linkedRun.status} runId={linkedRun.requested} onRetry={linkedRun.retry} />
      <StrategyRunReviewQueuePanel canOpenRun={(runId) => vm.runs.some((run) => run.id === runId)} onOpenRun={vm.openRunDetailById}
        refreshKey={vm.selectedRunDetail?.runId ?? ""} />
      <Card>
        <CardHeader>
          <CardTitle>Strategy run library</CardTitle>
          <CardDescription>Review retained runs, compare candidates, and open promotion history from the web workstation.</CardDescription>
        </CardHeader>
        <CardContent className="space-y-4">
          <section aria-label={vm.runHistorySummary.ariaLabel} className="grid gap-3 sm:grid-cols-2 xl:grid-cols-4">
            {vm.runHistorySummary.cards.map((card) => (
              <div key={card.id} className="rounded-md border border-border/70 bg-secondary/20 px-3 py-3">
                <div className="flex items-start justify-between gap-3">
                  <div className="min-w-0">
                    <div className={eyebrowClassName(card.label)}>{card.label}</div>
                    <div className="mt-2 font-mono text-lg font-semibold text-foreground">{card.value}</div>
                  </div>
                  <Badge variant={card.badgeVariant}>{card.badgeLabel}</Badge>
                </div>
                <p className="mt-2 text-xs leading-5 text-muted-foreground">{card.detail}</p>
              </div>
            ))}
            <p className="sr-only">{vm.runHistorySummary.normalizedResultText}</p>
            <p className="sr-only">{vm.runHistorySummary.modeCoverageText}</p>
            <p className="sr-only">{vm.runHistorySummary.engineCoverageText}</p>
            <p className="sr-only">{vm.runHistorySummary.liveAdjacentText}</p>
          </section>
          <StrategyRunEquityPathCompare runs={vm.runs} blocked={!!vm.activeCommand || vm.promoteState === "approving"}
            onCompare={ids => void transfer(ids)}>
          <div className="grid gap-4 xl:grid-cols-[minmax(0,1fr)_minmax(280px,360px)]">
            <TableWorkbench
              workbenchId="strategy-runs"
              columns={[...runColumns].sort((left, right) => Number(right.id === "strategy") - Number(left.id === "strategy"))}
              rows={vm.runTable.rows}
              getSearchText={run => [run.id, run.raw.searchText, run.strategyName, run.mode, run.engineText, run.statusText].join(" ")}
              sourceDescription="Retained run summaries. Export queries the complete authorized run history, including matches beyond the current workspace snapshot."
              sourceKey={search}
              onExportAll={(columns, search, currentSort, signal) => exportTableQuery("strategy-runs", columns, search, currentSort?.columnId, currentSort?.direction, signal)}
              getRowId={(run) => run.id}
              getRowAriaLabel={(run) => run.rowAriaLabel}
              getRowSelectAriaLabel={(run) => `${run.rowSelectAriaLabel}. ${run.rowAriaLabel}`}
              getRowAriaControls={(run) => run.detailPanelId}
              getRowAriaExpanded={(run) => run.detailExpanded}
              selectedRowId={vm.inspectedRunId}
              onRowSelect={(run) => vm.selectRunDetail(run.id)}
              emptyText={vm.runTable.emptyText}
              ariaLabel="Strategy run library"
              caption={vm.runTable.caption}
            />
            {vm.inspectedRunDetail ? (
              <div className="min-w-0 space-y-3">
                <DetailRail
                  id={vm.inspectedRunDetail.panelId}
                  title={vm.inspectedRunDetail.title}
                  fields={vm.inspectedRunDetail.fields}
                  ariaLabel={vm.inspectedRunDetail.ariaLabel}
                  status={<Badge variant={vm.inspectedRunDetail.statusVariant}>{vm.inspectedRunDetail.statusLabel}</Badge>}
                  actions={(
                    <>
                      <Button
                        size="sm"
                        variant="outline"
                        aria-haspopup="dialog"
                        aria-label={vm.inspectedRunDetail.openDetailLabel}
                        onClick={() => vm.openRunDetailById(vm.inspectedRunDetail!.id)}
                      >
                        Open
                      </Button>
                      <Button asChild size="sm" variant="ghost">
                        <Link to={vm.inspectedRunDetail.evidenceAction.href} aria-label={vm.inspectedRunDetail.evidenceAction.ariaLabel}>
                          {vm.inspectedRunDetail.evidenceAction.label}
                        </Link>
                      </Button>
                    </>
                  )}
                />
                <TechnicalDetails
                  label="Run references"
                  description="Stable identifiers for support, audit, and API tracing."
                >
                  <dl className="grid gap-2">
                    {vm.inspectedRunDetail.technicalFields.map((field) => (
                      <div key={field.id} className="grid gap-1 sm:grid-cols-[7rem_minmax(0,1fr)] sm:items-baseline">
                        <dt className="text-xs font-medium text-muted-foreground">{field.label}</dt>
                        <dd className="break-all font-mono text-xs text-foreground">{field.value}</dd>
                      </div>
                    ))}
                  </dl>
                </TechnicalDetails>
              </div>
            ) : (
              <div
                id={vm.selectedRunDetailPanelId}
                role="status"
                className="row-detail-panel h-fit min-w-0 border-dashed text-sm text-muted-foreground"
              >
                {vm.runTable.emptyText}
              </div>
            )}
          </div>
          </StrategyRunEquityPathCompare>
        </CardContent>
      </Card>

      {showRuns ? <StrategyRobustness /> : null}

      {vm.showComparisonPanel && (
        <Card>
          <CardHeader>
            <div ref={comparisonResults} tabIndex={-1} role="group" aria-label="Run comparison" className="scroll-mt-64 flex flex-wrap items-center justify-between gap-2">
              <CardTitle>Run comparison</CardTitle>
              {showRuns && <Button variant="outline" size="sm" onClick={() => comparisonLink.current?.focus()}>Back to selection</Button>}
            </div>
          </CardHeader>
          <CardContent className="space-y-4">
            <ComparableBasis vm={vm} packets={packets} />
            <div>
              <h3 className="text-sm font-semibold">Observed outcome</h3>
              <p className="text-xs">Reported full-run metrics</p>
              <p className="text-xs text-muted-foreground">Drawdown and net P&amp;L use each run’s reported units. Verify currency before comparing amounts.</p>
            </div>
            <div className="grid gap-4 xl:grid-cols-[minmax(0,1fr)_minmax(280px,360px)]">
              <TableWorkbench workbenchId="strategy-comparison"
                columns={tableColumnsWithExport(comparisonColumns, { strategy: row => row.strategyName, mode: row => row.modeText, status: row => row.statusText, "net-pnl": row => row.netPnlText, return: row => row.totalReturnText, drawdown: row => row.maxDrawdownText, sharpe: row => row.sharpeRatioText, fills: row => row.fillCountText })}
                sourceDescription="Full-run metrics. Drawdown and net P&L use run units. Currency unspecified."
                completePopulation
                rows={vm.comparisonTable.rows}
                getRowId={(row) => row.runId}
                getRowAriaLabel={(row) => row.ariaLabel}
                getRowSelectAriaLabel={(row) => `${row.rowSelectAriaLabel}. ${row.ariaLabel}`}
                getRowAriaControls={(row) => row.detailPanelId}
                getRowAriaExpanded={(row) => row.detailExpanded}
                selectedRowId={vm.selectedComparisonRowId}
                onRowSelect={(row) => vm.selectComparisonRow(row.runId)}
                emptyText={vm.comparisonTable.emptyText}
                ariaLabel="Strategy run comparison evidence"
                caption={vm.comparisonTable.caption}
              />
              {vm.selectedComparisonDetail ? (
                <div id={vm.selectedComparisonDetail.panelId} className="min-w-0">
                  <EntitySummary
                    eyebrow={vm.selectedComparisonDetail.eyebrow}
                    title={vm.selectedComparisonDetail.title}
                    subtitle={vm.selectedComparisonDetail.subtitle}
                    description={vm.selectedComparisonDetail.description}
                    fields={vm.selectedComparisonDetail.fields}
                    ariaLabel={vm.selectedComparisonDetail.ariaLabel}
                    status={<SeverityBadge status={toSeverity(vm.selectedComparisonDetail.statusVariant)} label={vm.selectedComparisonDetail.statusLabel} />}
                  />
                </div>
              ) : (
                <div
                  id={vm.selectedComparisonDetailPanelId}
                  role="status"
                  className="row-detail-panel h-fit min-w-0 border-dashed text-sm text-muted-foreground"
                >
                  {vm.comparison.length ? "No retained outcome for the focus run." : vm.comparisonTable.emptyText}
                </div>
              )}
            </div>
            <h3 className="text-sm font-semibold">Where results diverged</h3>
            <RunComparisonOverlayCharts overlay={vm.comparisonOverlay} loading={vm.comparisonCurvesLoading}
              baseline={vm.baseline} onBaseline={vm.setBaseline} />
            <CandidateDecision onSelect={transfer} vm={vm} packets={packets} fund={fundAccountId ?? undefined} />
          </CardContent>
        </Card>
      )}

      {vm.showDiffPanel && (
        <Card role="region" aria-label={vm.diffPanel.ariaLabel}>
          <CardHeader>
            <div tabIndex={-1} ref={diffResults} className="scroll-mt-64"><CardTitle>{vm.diffPanel.title}</CardTitle></div>
            <CardDescription>{vm.diffPanel.description} Monetary amounts use unverified run units. Confirm a common currency before interpreting differences.</CardDescription>
          </CardHeader>
          <CardContent className="space-y-4">
            {vm.diffPanel.metrics.length > 0 && (
              <section aria-label={vm.diffPanel.summaryLabel} className="grid gap-3 sm:grid-cols-3 xl:grid-cols-6">
                {vm.diffPanel.metrics.map((metric) => (
                  <div key={metric.id} role="group" aria-label={metric.ariaLabel} className="rounded-md border border-border/70 bg-secondary/25 px-3 py-3">
                    <div className={eyebrowClassName(metric.label)}>{metric.label}</div>
                    <div className={cn("mt-2 font-mono text-sm font-semibold", diffMetricToneClass[metric.tone])}>{metric.value}</div>
                  </div>
                ))}
              </section>
            )}
            <section aria-label="Run diff artifact completeness" className="rounded-lg border border-border/70 bg-secondary/20 px-3 py-3">
              <div className="eyebrow-label eyebrow-label--sentence">Version, engine, and artifact context</div>
              <p className="mt-2 break-words text-sm leading-6 text-muted-foreground">{vm.diffPanel.metadataSummary}</p>
              <p className="mt-2 text-sm leading-6 text-muted-foreground">{vm.diffPanel.artifactCompletenessSummary}</p>
              {vm.diffPanel.compatibilityWarnings.length > 0 ? (
                <ul className="mt-2 list-disc space-y-1 pl-5 text-xs leading-5 text-warning" aria-label="Run diff compatibility warnings">
                  {vm.diffPanel.compatibilityWarnings.map((warning) => (
                    <li key={warning}>{warning}</li>
                  ))}
                </ul>
              ) : (
                <p className="mt-2 text-xs text-muted-foreground">No compatibility warnings.</p>
              )}
            </section>
            <section aria-label="Run diff cost and fill assumptions" className="rounded-lg border border-border/70 bg-secondary/20 px-3 py-3">
              <div className="eyebrow-label eyebrow-label--sentence">Cost and fill assumptions</div>
              <p className="mt-2 text-sm leading-6 text-muted-foreground">{vm.diffPanel.assumptionSummary}</p>
              {vm.diffPanel.assumptionChanges.length > 0 ? (
                <dl className="mt-2 grid gap-2" aria-label="Assumption changes">
                  {vm.diffPanel.assumptionChanges.map((change) => (
                    <div
                      key={change.key}
                      data-testid={`run-diff-assumption-${change.key}`}
                      className="grid gap-1 sm:grid-cols-[11rem_minmax(0,1fr)] sm:items-baseline"
                    >
                      <dt className="text-xs font-medium text-muted-foreground">{change.label}</dt>
                      <dd className="font-mono text-sm text-foreground">
                        {change.baseValue} <span aria-hidden="true">→</span>
                        <span className="sr-only"> changed to </span> {change.targetValue}
                      </dd>
                    </div>
                  ))}
                </dl>
              ) : null}
            </section>
            <div className="grid gap-4 2xl:grid-cols-2">
              <section aria-label={vm.diffPanel.positionSectionLabel} className="rounded-lg border border-border/70 bg-secondary/20 p-4">
                <div className="flex items-center justify-between gap-3">
                  <div className="text-sm font-semibold">Position changes</div>
                  <Badge variant={vm.diffPanel.positionsComparable ? "outline" : "warning"}>
                    {vm.diffPanel.positionsComparable ? `${vm.diffPanel.positionChanges.length} rows` : VALUE_STATE_LABELS.unavailable}
                  </Badge>
                </div>
                {vm.diffPanel.unresolvedPositions.map(group => (
                  <details key={group.symbol} className="mt-3 rounded border border-border p-3">
                    <summary className="cursor-pointer text-sm font-medium">Unresolved position match · {group.symbol}</summary>
                    <p className="my-2 text-sm">{group.reason}</p>
                    {(["Base", "Target"] as const).map(side => {
                      const observations = side === "Base" ? group.baseObservations : group.targetObservations;
                      return (
                        <div key={side} className="mt-2">
                          <h4 className="text-sm font-semibold">{side} observations ({observations.length})</h4>
                          <ul className="list-inside list-disc text-sm tabular-nums">
                            {observations.map((observation, index) => <li key={index}>{formatPositionObservation(observation)}</li>)}
                          </ul>
                        </div>
                      );
                    })}
                  </details>
                ))}
                {vm.diffPanel.positionsComparable ? (
                  <div className="mt-3 grid gap-3 xl:grid-cols-[minmax(0,1fr)_minmax(260px,0.42fr)]">
                    <TableWorkbench workbenchId="strategy-position-diff"
                      columns={tableColumnsWithExport(diffPositionColumns, { symbol: row => row.symbolText, change: row => row.changeTypeText, quantity: row => row.quantityText, pnl: row => row.pnlText })}
                      sourceDescription="Confirmed position changes between retained snapshots. Unresolved symbol matches are listed separately. P&L is reported in the original amounts."
                      exportContext={{ "Run comparison": vm.diffPanel.metadataSummary, "Unresolved symbol matches": String(vm.diffPanel.unresolvedPositions.length) }}
                      completePopulation
                      rows={vm.diffPanel.positionTable.rows}
                      getRowId={(row) => row.key}
                      getRowAriaLabel={(row) => row.ariaLabel}
                      getRowSelectAriaLabel={(row) => row.rowSelectAriaLabel}
                      getRowAriaControls={(row) => row.detailPanelId}
                      getRowAriaExpanded={(row) => row.detailExpanded}
                      selectedRowId={vm.diffPanel.selectedPositionKey}
                      onRowSelect={(row) => vm.selectDiffPositionChange(row.key)}
                      emptyText={vm.diffPanel.positionTable.emptyText}
                      ariaLabel={vm.diffPanel.positionListLabel}
                      caption={vm.diffPanel.positionTable.caption}
                    />
                    <StrategyDiffDetailPanel
                      id={vm.diffPanel.selectedPositionDetailPanelId}
                      detail={vm.diffPanel.selectedPositionDetail}
                      emptyText={vm.diffPanel.positionEmptyText}
                    />
                  </div>
                ) : (
                  <p className="mt-3 text-sm text-muted-foreground">{vm.diffPanel.positionEmptyText}</p>
                )}
              </section>
              <section aria-label={vm.diffPanel.parameterSectionLabel} className="rounded-lg border border-border/70 bg-secondary/20 p-4">
                <div className="flex items-center justify-between gap-3">
                  <div className="text-sm font-semibold">Parameter changes</div>
                  <Badge variant={vm.diffPanel.hasParameterChanges ? "outline" : "warning"}>
                    {vm.diffPanel.parameterChanges.length} rows
                  </Badge>
                </div>
                <div className="mt-3 grid gap-3 xl:grid-cols-[minmax(0,1fr)_minmax(260px,0.42fr)]">
                  <TableWorkbench workbenchId="strategy-parameter-diff"
                columns={tableColumnsWithExport(diffParameterColumns, { parameter: row => row.key, base: row => row.baseValueText, target: row => row.targetValueText })}
                sourceDescription="Complete parameter difference for the explicitly selected base and target runs."
                exportContext={{ "Run comparison": vm.diffPanel.metadataSummary }}
                completePopulation
                    rows={vm.diffPanel.parameterTable.rows}
                    getRowId={(row) => row.key}
                    getRowAriaLabel={(row) => row.ariaLabel}
                    getRowSelectAriaLabel={(row) => row.rowSelectAriaLabel}
                    getRowAriaControls={(row) => row.detailPanelId}
                    getRowAriaExpanded={(row) => row.detailExpanded}
                    selectedRowId={vm.diffPanel.selectedParameterKey}
                    onRowSelect={(row) => vm.selectDiffParameterChange(row.key)}
                    emptyText={vm.diffPanel.parameterTable.emptyText}
                    ariaLabel={vm.diffPanel.parameterListLabel}
                    caption={vm.diffPanel.parameterTable.caption}
                  />
                  <StrategyDiffDetailPanel
                    id={vm.diffPanel.selectedParameterDetailPanelId}
                    detail={vm.diffPanel.selectedParameterDetail}
                    emptyText={vm.diffPanel.parameterEmptyText}
                  />
                </div>
              </section>
            </div>
          </CardContent>
        </Card>
      )}

      {vm.showPromotionHistoryPanel && (
        <Card>
          <CardHeader>
            <CardTitle>Promotion history</CardTitle>
            <CardDescription>Latest paper and live promotion decisions.</CardDescription>
          </CardHeader>
          <CardContent className="space-y-4">
            <div className="grid gap-4 xl:grid-cols-[minmax(0,1fr)_minmax(280px,360px)]">
              <TableWorkbench workbenchId="strategy-promotion-history"
                columns={tableColumnsWithExport(promotionHistoryColumns, { strategy: row => row.strategyName, route: row => row.routeText, decision: row => row.decisionText, sharpe: row => row.qualifyingSharpeText, promoted: row => row.promotedAtText })}
                sourceDescription="Complete authorized retained promotion audit trail."
                completePopulation
                rows={vm.promotionHistoryTable.rows}
                getRowId={(record) => record.promotionId}
                getRowAriaLabel={(record) => record.ariaLabel}
                getRowSelectAriaLabel={(record) => record.rowSelectAriaLabel}
                getRowAriaControls={(record) => record.detailPanelId}
                getRowAriaExpanded={(record) => record.detailExpanded}
                selectedRowId={vm.selectedPromotionHistoryId}
                onRowSelect={(record) => vm.selectPromotionHistoryRecord(record.promotionId)}
                emptyText={vm.promotionHistoryTable.emptyText}
                ariaLabel="Promotion history decisions"
                caption={vm.promotionHistoryTable.caption}
              />
              {vm.selectedPromotionHistoryDetail ? (
                <div id={vm.selectedPromotionHistoryDetail.panelId} className="min-w-0">
                  <EntitySummary
                    eyebrow={vm.selectedPromotionHistoryDetail.eyebrow}
                    title={vm.selectedPromotionHistoryDetail.title}
                    subtitle={vm.selectedPromotionHistoryDetail.subtitle}
                    description={vm.selectedPromotionHistoryDetail.description}
                    fields={vm.selectedPromotionHistoryDetail.fields}
                    ariaLabel={vm.selectedPromotionHistoryDetail.ariaLabel}
                    status={(
                      <Badge variant={vm.selectedPromotionHistoryDetail.statusVariant}>
                        {vm.selectedPromotionHistoryDetail.statusLabel}
                      </Badge>
                    )}
                  />
                </div>
              ) : (
                <div
                  id={vm.selectedPromotionHistoryDetailPanelId}
                  role="status"
                  className="row-detail-panel h-fit min-w-0 border-dashed text-sm text-muted-foreground"
                >
                  {vm.promotionHistoryTable.emptyText}
                </div>
              )}
            </div>
          </CardContent>
        </Card>
      )}
      </>
      ) : null}

      <Dialog open={Boolean(vm.selectedRunDetail)} onOpenChange={(open) => { if (!open) vm.closeRunDetail(); }}>
        {vm.selectedRunDetail && (
          <DialogContent
            aria-labelledby={vm.selectedRunDetail.dialogTitleId}
            aria-describedby={vm.selectedRunDetail.dialogDescriptionId}
            className="max-w-2xl"
          >
            <DialogHeader className="mb-5 flex flex-row items-start justify-between gap-4 space-y-0">
              <div className="min-w-0">
                <div className={eyebrowClassName(vm.selectedRunDetail.eyebrow)}>{vm.selectedRunDetail.eyebrow}</div>
                <div className="mt-2 flex flex-wrap items-center gap-2">
                  <DialogTitle id={vm.selectedRunDetail.dialogTitleId}>
                    {vm.selectedRunDetail.title}
                  </DialogTitle>
                  {vm.focus && <span className="text-xs">Focus · {candidateName({ vm, packets }, vm.focus)}</span>}
                  <Badge variant={vm.selectedRunDetail.modeBadgeVariant} dot>
                    {vm.selectedRunDetail.modeBadgeLabel}
                  </Badge>
                </div>
                <DialogDescription id={vm.selectedRunDetail.dialogDescriptionId} className="mt-2">
                  {vm.selectedRunDetail.description}
                </DialogDescription>
                <p className="mt-1 text-xs font-mono text-muted-foreground">{vm.selectedRunDetail.subtitle}</p>
              </div>
              <Button
                variant="ghost"
                size="sm"
                autoFocus
                aria-label={vm.selectedRunDetail.closeButtonAriaLabel}
                onClick={vm.closeRunDetail}
              >
                {vm.selectedRunDetail.closeButtonLabel}
              </Button>
            </DialogHeader>

            <section aria-label={vm.selectedRunDetail.summaryLabel} className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
              {vm.selectedRunDetail.summaryRows.map((row) => (
                <div key={row.id} className="rounded-md border border-border/70 bg-secondary/25 px-3 py-3">
                  <div className={eyebrowClassName(row.label)}>{row.label}</div>
                  <div className="mt-2 truncate font-mono text-sm text-foreground">{row.value}</div>
                </div>
              ))}
            </section>

            {vm.selectedReviewPacket && <RunReviewSourceList packet={vm.selectedReviewPacket} />}

            <StrategyRunParityPanel key={`${fundAccountId}:${vm.selectedRunDetail.runId}`} accountId={fundAccountId} runId={vm.selectedRunDetail.runId} />
            {vm.selectedRunDetail.modeBadgeVariant !== "research" ? <StrategyRunMonitoringPanel runId={vm.selectedRunDetail.runId} /> : null}
            {vm.selectedRunDetail.modeBadgeVariant !== "research" ? <StrategyRunResearchComparisonPanel runId={vm.selectedRunDetail.runId} /> : null}
            {vm.selectedRunDetail.modeBadgeVariant !== "research" ? <StrategyRunReviewPanel key={vm.selectedRunDetail.runId} runId={vm.selectedRunDetail.runId} /> : null}
            <StrategyRunThesisPanel runId={vm.selectedRunDetail.runId} isBacktest={vm.selectedRunDetail.modeBadgeVariant === "research"} />
            <StrategyRunDeploymentDraftPanel runId={vm.selectedRunDetail.runId} mode={vm.selectedRunDetail.modeBadgeVariant} />

            {vm.selectedRunDetail.modeBadgeVariant === "research" || vm.selectedRunDetail.replayProvenance?.dataQualityWarnings != null ? (
              <StrategyReplayProvenance evidence={vm.selectedRunDetail.replayProvenance}
                receipt={vm.selectedRunProvenance} loading={vm.selectedRunDetail.replayEvidenceLoading} />
            ) : null}

            <section className="mt-4 rounded-md border border-border/70 bg-secondary/20 px-4 py-3">
              <div className={eyebrowClassName(vm.selectedRunDetail.acceptanceCriteriaLabel)}>{vm.selectedRunDetail.acceptanceCriteriaLabel}</div>
              {vm.selectedRunDetail.acceptanceCriteriaStatus === "ready" ? (
                <>
                  <p className="mt-2 text-xs text-muted-foreground">
                    {vm.selectedRunDetail.acceptanceCriteriaMessage}
                  </p>
                  <ul
                    aria-label={vm.selectedRunDetail.acceptanceCriteriaLabel}
                    className="mt-3 space-y-2"
                  >
                    {vm.selectedRunDetail.acceptanceCriteria.map((criterion, index) => (
                      <li key={`${criterion}-${index}`} className="flex items-start gap-2 text-sm leading-5 text-foreground">
                        <span aria-hidden="true" className="mt-0.5 shrink-0 text-muted-foreground">&bull;</span>
                        <span>{criterion}</span>
                      </li>
                    ))}
                  </ul>
                </>
              ) : (
                <p role="status" aria-live="polite" className="mt-2 text-sm text-muted-foreground">
                  {vm.selectedRunDetail.acceptanceCriteriaMessage}
                </p>
              )}
            </section>

            <section className="mt-4 rounded-md border border-border/70 bg-secondary/20 px-4 py-3">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div>
                  <div className={eyebrowClassName(vm.selectedRunDetail.acceptanceChecklistLabel)}>{vm.selectedRunDetail.acceptanceChecklistLabel}</div>
                  <p id={`${vm.selectedRunDetail.dialogDescriptionId}-checklist`} className="mt-2 text-xs text-muted-foreground">
                    {vm.selectedRunDetail.acceptanceChecklistMessage}
                  </p>
                </div>
                <Button asChild variant="outline" size="sm">
                  <Link to={vm.selectedRunDetail.evidenceAction.href} aria-label={vm.selectedRunDetail.evidenceAction.ariaLabel}>
                    {vm.selectedRunDetail.evidenceAction.label}
                  </Link>
                </Button>
              </div>
              {vm.selectedRunDetail.acceptanceChecklistStatus === "ready" ? (
                <fieldset
                  disabled
                  aria-label={vm.selectedRunDetail.acceptanceChecklistLabel}
                  aria-describedby={`${vm.selectedRunDetail.dialogDescriptionId}-checklist`}
                  className="mt-3 space-y-2"
                >
                  {vm.selectedRunDetail.acceptanceChecklist.map((item) => (
                    <label key={item.checklistId} className="block rounded-md border border-border/60 bg-background/45 px-3 py-2">
                      <span className="flex items-start gap-2">
                        <input
                          type="checkbox"
                          checked={item.status === "Ready"}
                          readOnly
                          className="mt-1 h-4 w-4 shrink-0"
                        />
                        <span className="min-w-0">
                          <span className="block text-sm font-medium text-foreground">{item.label}</span>
                          <span className="block font-mono text-xs text-muted-foreground">{item.checklistId}</span>
                          <span className="mt-1 block text-xs text-muted-foreground">
                            {item.status === "Ready"
                              ? `Ready - decided by ${item.decidedBy} at ${item.decidedAt}.`
                              : item.status === "Rejected"
                                ? `Rejected - ${item.blocker ?? "the durable promotion decision blocked this requirement."}`
                                : item.blocker ?? "Review is required before this item can be ready."}
                          </span>
                          {item.evidenceReference ? (
                            <span className="mt-1 block break-all font-mono text-xs text-muted-foreground">
                              Evidence: {item.evidenceReference}
                            </span>
                          ) : null}
                          {item.auditReference ? (
                            <span className="block break-all font-mono text-xs text-muted-foreground">
                              Audit: {item.auditReference}
                            </span>
                          ) : null}
                        </span>
                      </span>
                    </label>
                  ))}
                </fieldset>
              ) : (
                <p role="status" aria-live="polite" className="mt-3 text-sm text-muted-foreground">
                  {vm.selectedRunDetail.acceptanceChecklistMessage}
                </p>
              )}
            </section>

            <StrategyVersionDiffPanel
              runId={vm.selectedRunDetail.runId}
              otherRuns={vm.runs
                .filter((run) => run.id !== vm.selectedRunDetail?.runId && run.strategyName === selectedRunStrategyName)
                .map((run) => ({ id: run.id, label: `${run.mode} run ${run.id}` }))}
            />

            <TechnicalDetails
              label="Run references"
              description="Stable identifiers for support, audit, and API tracing."
              className="mt-4"
            >
              <dl className="grid gap-2">
                {vm.selectedRunDetail.technicalRows.map((row) => (
                  <div key={row.id} className="grid gap-1 sm:grid-cols-[7rem_minmax(0,1fr)] sm:items-baseline">
                    <dt className="text-xs font-medium text-muted-foreground">{row.label}</dt>
                    <dd className="break-all font-mono text-xs text-foreground">{row.value}</dd>
                  </div>
                ))}
              </dl>
            </TechnicalDetails>

            <section className="mt-4 rounded-md border border-border/70 bg-background/45 px-4 py-3">
              <div className={eyebrowClassName(vm.selectedRunDetail.notesLabel)}>{vm.selectedRunDetail.notesLabel}</div>
              <p className="mt-2 text-sm leading-6 text-muted-foreground">{vm.selectedRunDetail.notesText}</p>
            </section>

            <RunExecutionAssumptionsPanel
              assumptions={vm.selectedRunDetail.executionAssumptions}
              loading={vm.selectedRunDetail.replayEvidenceLoading}
              className="mt-4"
            />

            <BiasDisclosurePanel disclosure={vm.selectedRunDetail.biasDisclosure} className="mt-4" />
          </DialogContent>
        )}
      </Dialog>
    </div>
  );
}

function PlotToolObservationsUnavailable({ hasRuns }: { hasRuns: boolean }) {
  return (
    <p role="status" aria-label="PlotTool observations unavailable" className="rounded-md border border-dashed border-border/70 bg-secondary/15 px-4 py-4 text-sm">
      {hasRuns
        ? "Analytical observations are unavailable for this study. Run history and retained performance results remain available."
        : "Analytical observations are unavailable for this study. No retained runs are available."}
    </p>
  );
}

function PlotToolWorkspacePanel({
  vm,
  sampleTable,
  hasRuns,
  studies,
  selectedStudyId,
  selectedStudyDetail,
  studyDetailPanelId,
  onStudySelect
}: {
  vm: StrategyPlotWorkspaceState;
  sampleTable: StrategyPlotStatisticsState["sampleTable"];
  hasRuns: boolean;
  studies: StrategyPlotStudyItem[];
  selectedStudyId: string | null;
  selectedStudyDetail: StrategyPlotStudyDetailState | null;
  studyDetailPanelId: string;
  onStudySelect: (id: string) => void;
}) {
  const notebookVm = useQuantNotebookViewModel();
  const studyColumns: DenseDataTableColumn<StrategyPlotStudyItem>[] = [
    {
      id: "study",
      label: "Study",
      render: (study) => (
        <div className="min-w-0">
          <div className="truncate font-semibold text-foreground">{study.title}</div>
          <div className="mt-1 text-xs text-muted-foreground">{study.subtitle}</div>
        </div>
      )
    },
    {
      id: "status",
      label: "Status",
      // Mode-derived chip (LIVE/PAPER/BACKTEST) — a categorical environment badge, not an
      // operator severity, so it stays a plain Badge.
      render: (study) => <Badge variant={study.statusBadgeVariant}>{study.statusBadgeLabel}</Badge>
    },
    {
      id: "metric",
      label: "Metric",
      render: (study) => <span className="font-mono text-xs text-foreground">{study.metricText}</span>
    },
    {
      id: "note",
      label: "Operator note",
      render: (study) => <span className="text-xs leading-5 text-muted-foreground">{study.noteText}</span>
    }
  ];

  return (
    <section
      id="plottool-workspace-panel"
      role="tabpanel"
      aria-labelledby="plottool-workspace-tab"
      className="space-y-4"
    >
      {studies.length > 0 ? (
        <Card className="border-border/70 bg-background/35">
          <CardHeader className="pb-3">
            <CardTitle className="flex items-center gap-2 text-base">
              <BookOpenText className="h-4 w-4 text-primary" />
              Strategy notebooks
            </CardTitle>
          </CardHeader>
          <CardContent className="space-y-3">
            <ToolbarStrip
              ariaLabel="Strategy notebooks"
              items={vm.notebookToolbarItems}
            />
            <div className="grid gap-3 lg:grid-cols-[minmax(0,1fr)_minmax(220px,0.85fr)]">
              <TableWorkbench workbenchId="strategy-plot-studies"
                columns={tableColumnsWithExport(studyColumns, { study: row => row.title, status: row => row.statusText, metric: row => row.metricText, note: row => row.noteText })}
                sourceDescription="Studies in the current PlotTool snapshot."
                completePopulation
                rows={studies}
                getRowId={(study) => study.id}
                getRowAriaLabel={(study) => study.ariaLabel}
                getRowSelectAriaLabel={(study) => study.rowSelectAriaLabel}
                getRowAriaControls={() => studyDetailPanelId}
                getRowAriaExpanded={(study) => study.detailExpanded}
                onRowSelect={(study) => onStudySelect(study.id)}
                selectedRowId={selectedStudyId}
                emptyText="No studies are available."
                ariaLabel="Strategy notebooks"
                caption="Select a study to inspect its observations."
              />
              <SelectedPlotStudyDetail
                id={studyDetailPanelId}
                detail={selectedStudyDetail}
                emptyText="No study is selected."
              />
            </div>
          </CardContent>
        </Card>
      ) : null}
      {sampleTable.hasRows ? <PlotToolObservationSheet table={sampleTable} /> : <PlotToolObservationsUnavailable hasRuns={hasRuns} />}
      {hasRuns || studies.length > 0 ? <QuantNotebook vm={notebookVm} /> : null}
    </section>
  );
}

function SelectedPlotStudyDetail({
  id,
  detail,
  emptyText
}: {
  id: string;
  detail: StrategyPlotStudyDetailState | null;
  emptyText: string;
}) {
  if (!detail) {
    return (
      <div
        id={id}
        role="status"
        aria-live="polite"
        className="row-detail-panel h-fit min-w-0 border-dashed text-sm text-muted-foreground"
      >
        {emptyText}
      </div>
    );
  }

  return (
    <aside
      id={id}
      role="region"
      aria-label={detail.ariaLabel}
      aria-live="polite"
      className="row-detail-panel h-fit min-w-0"
    >
      <div className="head flex items-center justify-between gap-3">
        <span>{detail.eyebrow}</span>
        {/* Mode-derived chip (LIVE/PAPER/BACKTEST), not a severity — stays a plain Badge. */}
        <Badge variant={detail.statusVariant}>{detail.statusLabel}</Badge>
      </div>
      <div className="body">
        <h3 className="text-sm font-semibold text-foreground">{detail.title}</h3>
        <p className="mt-1 break-words font-mono text-xs text-muted-foreground">{detail.subtitle}</p>
        <p className="mt-2 text-xs leading-5 text-foreground/80">{detail.description}</p>
        <DetailFields fields={detail.fields} className="mt-3" />
      </div>
    </aside>
  );
}

function PlotToolObservationSheet({ table }: { table: StrategyPlotStatisticsState["sampleTable"] }) {
  return (
    <Card className="border-border/70 bg-background/35">
      <CardHeader className="pb-3">
        <CardTitle className="text-base">Observation sheet</CardTitle>
      </CardHeader>
      <CardContent>
        <TableWorkbench workbenchId="strategy-plot-observations"
          columns={tableColumnsWithExport(plotToolObservationColumns, { date: row => row.timestamp, spread: row => row.spreadText, "implied-vol": row => row.impliedVolText, "z-score": row => row.zScoreText, signal: row => row.signalText })}
          sourceDescription="Recent observations supplied for the selected study."
          completePopulation
          rows={table.rows}
          getRowId={(row) => row.id}
          getRowAriaLabel={(row) => `${row.timestamp}: spread ${row.spreadText}, implied volatility ${row.impliedVolText}, z-score ${row.zScoreText}, signal ${row.signalText}.`}
          emptyText={table.emptyText}
          ariaLabel="PlotTool observation sheet"
          caption={table.caption}
        />
      </CardContent>
    </Card>
  );
}

function PlotToolStatisticsPanel({ vm, hasRuns }: { vm: StrategyPlotStatisticsState; hasRuns: boolean }) {
  return (
    <section
      id="plottool-statistics-panel"
      role="tabpanel"
      aria-labelledby="plottool-statistics-tab"
      className="space-y-4"
    >
      {vm.sampleTable.hasRows ? <PlotToolObservationSheet table={vm.sampleTable} /> : <PlotToolObservationsUnavailable hasRuns={hasRuns} />}
      {vm.summaryTiles.length > 0 ? (
        <section className="grid gap-3 md:grid-cols-2 xl:grid-cols-3" aria-label="Study statistics">
          {vm.summaryTiles.map((tile) => (
            <div key={tile.id} className="rounded-lg border border-border/70 bg-secondary/20 px-3 py-3">
              <div className={eyebrowClassName(tile.label)}>{tile.label}</div>
              <div className={cn("mt-2 font-mono text-lg font-semibold", plotToneClass[tile.tone])}>{tile.value}</div>
              <div className="mt-1 text-xs text-muted-foreground">{tile.detail}</div>
            </div>
          ))}
        </section>
      ) : null}
      {vm.distributionBars.length > 0 ? (
        <Card className="border-border/70 bg-background/35">
          <CardHeader className="pb-3">
            <CardTitle className="text-base">Distribution profile</CardTitle>
            <CardDescription>{vm.distributionSummary}</CardDescription>
          </CardHeader>
          <CardContent className="space-y-4">
            <PlotToolDistributionChart bars={vm.distributionBars} />
            <p className="text-xs leading-5 text-muted-foreground">{vm.distributionFootnote}</p>
          </CardContent>
        </Card>
      ) : vm.sampleTable.hasRows ? <p className="text-xs text-muted-foreground">Distribution values unavailable.</p> : null}
      {vm.regression ? (
        <Card className="border-border/70 bg-background/35">
          <CardHeader className="pb-3">
            <CardTitle className="flex items-center gap-2 text-base"><Sigma className="h-4 w-4 text-primary" />Regression</CardTitle>
          </CardHeader>
          <CardContent className="space-y-4">
            <div className="rounded-lg border border-border/70 bg-secondary/20 px-4 py-4 text-center font-mono text-lg text-foreground">
              {vm.regression.equation}
            </div>
            <ul className="space-y-2 text-sm text-muted-foreground">
              {vm.regression.detailItems.map((item) => (
                <li key={item} className="rounded-md border border-border/70 bg-secondary/20 px-3 py-3 leading-6">
                  {item}
                </li>
              ))}
            </ul>
          </CardContent>
        </Card>
      ) : null}
      {vm.momentsTable.hasRows ? (
        <Card className="border-border/70 bg-background/35">
          <CardHeader className="pb-3">
            <CardTitle className="text-base">Moments</CardTitle>
          </CardHeader>
          <CardContent>
            <TableWorkbench workbenchId="strategy-plot-moments"
              columns={tableColumnsWithExport(plotToolMomentColumns, { metric: row => row.label, value: row => row.value, benchmark: row => row.benchmark })}
              sourceDescription="Statistical moments supplied for the selected study."
              completePopulation
              rows={vm.momentsTable.rows}
              getRowId={(moment) => moment.id}
              getRowAriaLabel={(moment) => `${moment.label}: ${moment.value}. Benchmark ${moment.benchmark}.`}
              emptyText={vm.momentsTable.emptyText}
              ariaLabel="PlotTool moments table"
              caption={vm.momentsTable.caption}
            />
          </CardContent>
        </Card>
      ) : null}
    </section>
  );
}

function PlotToolDistributionChart({ bars }: { bars: number[] }) {
  // The contract supplies ordinal buckets without a unit or bin boundaries.
  const evidence: ChartEvidence[] = bars.map((value, index) => ({
    id: `distribution-bucket-${index}`,
    label: `Bucket ${index + 1}`,
    values: [{ series: "Reported value", value, unit: null, basis: "PlotTool distribution in source order." }],
    sourceDetail: "Bucket boundaries and units are unavailable."
  }));
  return (
    <ChartEvidenceView label="PlotTool distribution" evidence={evidence}>
      {(inspection) => (
        <div className="h-[180px] w-full">
          <Histogram
            bins={bars.map((count, index) => ({ x0: index, x1: index + 1, count }))}
            signed={false}
            showMean={false}
            valueFmt={() => ""}
            ariaLabel="PlotTool distribution"
            accessibleData={{ columns: ["Bucket", "Reported value"], rows: bars.map((value, index) => [index + 1, value]) }}
            inspection={inspection}
          />
        </div>
      )}
    </ChartEvidenceView>
  );
}
