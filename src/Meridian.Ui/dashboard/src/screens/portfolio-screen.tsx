import { RunInvestigation } from "./run-investigation";
import { investigationPath, runContext } from "@/lib/run-context";
import { InfoNote } from "@/components/ui/info-note";
import { Select } from "@/components/ui/select";
import { RunAttributionPeriodComparison } from "@/screens/portfolio-screen.attribution-comparison";
import { BrokerageLinkFlow } from "@/screens/portfolio-screen.brokerage-link";
import { BrokerDiscovery, BrokerageAccountReview } from "@/screens/portfolio-screen.brokerage-review";
import { BrokerageSyncNow } from "@/screens/portfolio-screen.brokerage-sync-run";
import { PortfolioRiskStudies } from "@/screens/portfolio-risk-studies";
import { CashForecastGuide } from "@/components/meridian/cash-forecast-guide";
import { PortfolioRebalancePlanPanel } from "@/screens/portfolio-rebalance-plan";
import { PortfolioWholeUnitsPanel } from "@/screens/portfolio-whole-units";
import { PortfolioWatchConditionsPanel } from "@/screens/portfolio-watch-conditions";
import { PortfolioClassificationsPanel } from "@/screens/portfolio-classifications";
import { PageHeading } from "@/components/ui/page-heading";
import { DetailFields, DetailPane } from "@/components/meridian/detail-pane";
import { WorkspaceWorkbenchShell } from "@/components/meridian/workspace-workbench-shell";
import type { KeyboardEvent, ReactNode } from "react";
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { BriefcaseBusiness, FileCheck2, LineChart, Network, Settings, ShieldCheck, Wallet } from "lucide-react";
import { Link, useLocation, useNavigate, useSearchParams } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { MarkFreshnessCell } from "@/components/meridian/mark-freshness-cell";
import { AmountPassportTrigger } from "@/components/meridian/amount-passport";
import { FinancialValue } from "@/components/meridian/financial-value";
import { parseExactDecimal, readLegacyFinancialText } from "@/lib/exact-financial-value";
import { PositionValueGraphic } from "@/components/meridian/position-value-graphic";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { TechnicalDetails } from "@/components/ui/technical-details";
import type { RequestLifecycleStatus } from "@/hooks/use-request-lifecycle";
import {
  FinancialRecordExplorerShell
} from "@/components/meridian/financial-record-explorer";
import { OperationalTrustSummary, type OperationalTrustTone } from "@/components/meridian/operational-trust-summary";
import { RecordIdentitySpine, useRecordWorkspaceContext } from "@/components/meridian/record-identity-spine";
import { useLinkedRecordSelection } from "@/hooks/use-linked-record-selection";
import { appendRecordWorkspaceContext, findUniqueRecord, positionRecordIdentity, type RecordIdentity } from "@/lib/record-workspace-context";
import { presentMarkFreshness } from "@/lib/mark-freshness";
import type { DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { exportTableQuery } from "@/lib/table-workbench";
import { retainedSharpe } from "@/lib/strategy-performance";
import { formatNumber, formatPercent, formatRatioAsPercent, pluralizeCount, VALUE_STATE_LABELS, isUnavailableLabel } from "@/lib/format";
import type { HoldingFigure } from "@/lib/holdings-model";
import { EntityLink } from "@/components/meridian/entity-inspector";
import { AccountBalanceHistoryChart } from "@/components/meridian/account-balance-history-chart";
import { StatStrip } from "@/components/meridian/stat-strip";
import { KpiProvider } from "@/lib/kpi-context";
import type { KpiId } from "@/lib/kpi-registry";
import { formatDateTime } from "@/screens/portfolio-screen.presentation";
import { readPortfolioRunEvidence } from "./portfolio-screen.run-evidence";
import { EmptyState } from "@/components/data/concrete";
import { SeverityBadge, TrustStrip, type TrustStripItem } from "@/components/operations";
import { ChartCard, EquityCurve, Histogram } from "@/components/charts";
import { ChartEvidenceView, type ChartEvidence } from "@/components/charts/chart-evidence";
import { buildHistogramBins } from "@/components/charts/Histogram";
import { workstationRunEquityCurveEndpoint } from "@/lib/workstation-endpoints";
import {
  getBrokerageHouseholdPortfolio,
  getFinancialRecordExplorer,
  saveFinancialRecordExplorerView
} from "@/lib/api";
import { cn } from "@/lib/utils";
import { useFundScopeNarrowingContext } from "@/lib/operating-scope/fund-scope-context";
import { describeFundScopeNarrowing, narrowHouseholdPortfolioToFundScope } from "@/lib/operating-scope/fund-scope-narrowing";
import { getPositionSideOptions, selectPortfolioPositionRows } from "@/lib/portfolio-positions-table";
import { usePortfolioPositionsTable } from "@/hooks/use-portfolio-positions-table";
import { InvestmentReview } from "./investment-review";
import { PortfolioPositionsToolbar } from "@/screens/portfolio-positions-toolbar";
import { WORKSTATION_ROUTE_CATALOG, workstationRouteWithQuery } from "@/lib/workspace";
import { instrumentDossierRoute } from "@/lib/instrument-dossier-route";
import { bondWorkflowRoute, holdingBondWorkflowRoute } from "@/lib/fixed-income-navigation";
import {
  brokeragePositionId,
  buildPortfolioExplorerPresentation,
  resolveRetainedPortfolioRunLabel,
  resolveBrokerageAccountFilterKeyCommand,
  type PortfolioBrokerageAccountRow,
  type PortfolioBrokeragePositionRow,
  type PortfolioPositionRow,
  type PortfolioRunDrillInData,
  type PortfolioWorkflowTaskAction,
  type PortfolioRunRow,
  usePortfolioScreenViewModel
} from "@/screens/portfolio-screen.view-model";
import type {
  BrokerageConnectionStatus,
  BrokerageHouseholdPortfolio,
  AccountingWorkspaceResponse,
  FinancialRecordExplorerDto,
  EquityCurveSummary,
  FinancialRecordExplorerSavedViewSaveRequestDto,
  MetricFreshness,
  MetricSnapshot,
  MultiAssetCoverageSummary,
  PortfolioWorkspaceResponse,
  StrategyWorkspaceResponse,
  TradingWorkspaceResponse
} from "@/types";
import { eyebrowClassName } from "@/design-system/label-case";
import { worstMetricFreshness } from "@/lib/metric-trust";
import { resolveFigureEvidence, useWorkspaceFigureContext } from "@/lib/workspace-figure-context";
import { FigureDifferenceNote } from "@/components/meridian/figure-difference-note";
import { buildPositionSourceDifferences, buildPortfolioFigureDifferenceNote } from "@/screens/portfolio-screen.figure-differences";
import { readTradingPositions } from "@/lib/trading-book-availability";
import { describeBrokerageHouseholdSource, describeBrokerageSessionSource, describeLiveHoldingsSource, describeRetainedRunSource, positionSourceAttributes } from "@/lib/position-source";
import { withPortfolioMarkEvidence } from "@/screens/portfolio-screen.headline-evidence";
import { toSeverity } from "@/design-system/status-styles";
import { TimeText } from "@/components/ui/time-text";

interface PortfolioScreenProps {
  portfolio?: PortfolioWorkspaceResponse | null;
  trading: TradingWorkspaceResponse | null;
  strategy: StrategyWorkspaceResponse | null;
  accounting: AccountingWorkspaceResponse | null;
  brokerageConnection?: BrokerageConnectionStatus | null;
  brokeragePortfolio?: BrokerageHouseholdPortfolio | null;
  multiAssetCoverage?: MultiAssetCoverageSummary | null;
  refreshStatus?: RequestLifecycleStatus | null;
  /** Reloads the household after a broker sync. */
  onBrokerageSynced?: () => void | Promise<unknown>;
}

export const PORTFOLIO_FRESHNESS_BUDGET_MS = 5 * 60_000;

const pnlToneClass = {
  success: "text-success",
  danger: "text-danger",
  default: "text-foreground"
} as const;

const detailFieldToneClass = {
  default: "text-foreground",
  success: "text-success",
  warning: "text-warning",
  danger: "text-danger",
  muted: "text-muted-foreground"
} as const;

const cashFlowBorderClass = {
  default: "border-border/70",
  success: "border-success/30",
  warning: "border-warning/30",
  danger: "border-danger/30"
} as const;

function HoldingValue({ text, exact, row, quantity = false, price = false, markDependent = false }: {
  text: string; exact?: string | null; row: PortfolioPositionRow; quantity?: boolean; price?: boolean; markDependent?: boolean;
}) {
  // Keep upstream source formatting until an exact source field is available.
  if (exact == null) return <>{text}</>;
  const legacy = readLegacyFinancialText(text);
  const value = exact ?? legacy.value;
  const hasAssessment = !isUnavailableLabel(row.markFreshness.policyVersion);
  return <FinancialValue value={value} currency={quantity ? undefined : row.currency ?? undefined}
    unit={quantity ? undefined : row.currency ? undefined : legacy.unit}
    decimals={quantity ? Math.min(28, parseExactDecimal(value)?.scale ?? 0) : price ? Math.min(28, Math.max(2, parseExactDecimal(value)?.scale ?? 2)) : undefined}
    condition={markDependent && hasAssessment ? row.markFreshness.reviewRequired ? "review-required" : "provisional" : "unavailable"}
    reason={markDependent ? row.markFreshness.reason : "The source has not supplied a confirmed data condition or an exact amount proof binding."}
    freshness={markDependent ? `Observed ${row.markFreshness.observedOn}` : undefined} />;
}

function InstrumentSymbolLink({ row }: { row: PortfolioPositionRow }) {
  const location = useLocation();
  return <EntityLink record={{ kind: "symbol", id: row.symbol, label: row.symbol,
    workspaceHref: row.securityId ? instrumentDossierRoute(row.securityId, location.search) : workstationRouteWithQuery("accountingSecurityMaster", { symbol: row.symbol }),
    summary: [{ label: "Source", value: "Portfolio holdings snapshot" }, { label: "Side", value: row.side },
      { label: "Quantity", value: row.quantity }, { label: "Mark", value: row.markPrice }] }} />;
}

const positionColumns: DenseDataTableColumn<PortfolioPositionRow>[] = [
  { id: "mark-readiness", label: "Mark readiness", sortable: true, render: (row) => <MarkFreshnessCell mark={row.markFreshness} /> },
  {
    id: "symbol",
    label: "Symbol",
    sortable: true,
    render: (row) => <InstrumentSymbolLink row={row} />
  },
  {
    id: "side",
    label: "Side",
    sortable: true,
    render: (row) => <span className="font-mono text-foreground">{row.side}</span>
  },
  {
    id: "quantity",
    label: "Qty",
    numeric: true,
    hideable: true,
    render: (row) => <PositionAmount row={row} label="quantity" field="quantity" value={row.quantity} />
  },
  {
    id: "average",
    label: "Avg price",
    numeric: true,
    hideable: true,
    render: (row) => <PositionAmount row={row} label="average price" field="average-price" value={row.avgPrice}><HoldingValue text={row.avgPrice} exact={row.averagePriceExact} row={row} price /></PositionAmount>
  },
  {
    id: "mark",
    label: "Recorded mark",
    numeric: true,
    hideable: true,
    render: (row) => <PositionAmount row={row} label="recorded mark" field="mark" value={row.markPrice}><HoldingValue text={row.markPrice} exact={row.markPriceExact} row={row} price markDependent /></PositionAmount>
  },
  {
    id: "unrealized-pnl",
    label: "Unrealized P&L",
    numeric: true,
    hideable: true,
    render: (row) => <PositionAmount row={row} label="unrealized P&L" field="unrealized-pnl" value={row.unrealizedPnl}>
      <PositionValueGraphic value={row.unrealizedPnl} displayValue={<HoldingValue text={row.unrealizedPnl} exact={row.unrealizedPnlExact} row={row} markDependent />} measurement={row.pnlGraphic} kind="pnl" className={cn("font-semibold", pnlToneClass[row.pnlTone])} />
    </PositionAmount>
  },
  {
    id: "exposure",
    label: "Exposure",
    numeric: true,
    hideable: true,
    render: (row) => <span data-holding-exposure={row.exposureAmount ?? ""} data-holding-currency={row.currency ?? ""}>
      <PositionAmount row={row} label="exposure" field="exposure" value={row.exposure}>
      <PositionValueGraphic value={row.exposure} displayValue={<HoldingValue text={row.exposure} exact={row.exposureExact} row={row} markDependent />} measurement={row.exposureGraphic} kind="exposure" reviewRequired={row.markFreshness.reviewRequired} className="text-foreground" />
      </PositionAmount>
    </span>
  }
];

/** A holdings figure: the value, a "stale" marker when it is a last recorded value, or VALUE_STATE_LABELS.unavailable with the reason as a tooltip. */
function HoldingFigureCell({ figure }: { figure: HoldingFigure }) {
  return (
    <span className="inline-flex flex-col items-end" title={figure.reason ?? undefined}>
      <span className={cn("font-mono", isUnavailableLabel(figure.display) ? "text-muted-foreground" : "text-foreground")}>{figure.display}</span>
      {figure.staleLabel ? <span className="text-xs font-normal text-warning">{figure.staleLabel}</span> : null}
      {figure.reason && (isUnavailableLabel(figure.display) || figure.stale) ? <span className="sr-only">{figure.reason}</span> : null}
    </span>
  );
}

const positionWorkbenchColumns: TableWorkbenchColumn<PortfolioPositionRow>[] = positionColumns.map(column => ({
  ...column,
  exportValue: (row: PortfolioPositionRow) => ({ symbol: row.symbol, side: row.side, quantity: row.quantity,
    average: row.avgPrice, mark: row.markPrice, "unrealized-pnl": row.unrealizedPnl,
    exposure: row.exposure, currency: row.currency ?? "", "mark-readiness": `${row.markFreshness.label}; observed ${row.markFreshness.observedOn}; age ${row.markFreshness.age}`
  } as Record<string, string>)[column.id]
})).sort((left, right) => Number(right.id === "symbol") - Number(left.id === "symbol"));
positionWorkbenchColumns.splice(5, 0,
  { id: "currency", label: "Currency", hideable: true, exportValue: row => row.currency ?? "", render: row => <HoldingFigureCell figure={row.currencyFigure} /> },
  { id: "market-value", label: "Market value", align: "right", exportValue: row => row.marketValueFigure.staleLabel ? `${row.marketValue} (${row.marketValueFigure.staleLabel})` : row.marketValue,
    render: row => <PositionAmount row={row} label="market value" field="market-value" value={row.marketValue} stale={row.marketValueFigure.stale}>
      <HoldingFigureCell figure={row.marketValueFigure} />
    </PositionAmount> },
  { id: "weight", label: "Weight", align: "right", exportValue: row => row.weight, render: row => <HoldingFigureCell figure={row.weightFigure} /> },
  { id: "day-pnl", label: "Day P&L", align: "right", exportValue: row => row.dayPnl, render: row => row.dayPnl });

const runColumns: DenseDataTableColumn<PortfolioRunRow>[] = [
  {
    id: "strategy",
    label: "Strategy",
    render: (row) => <span className="font-semibold text-foreground">{row.strategyName}</span>
  },
  {
    id: "mode",
    label: "Mode",
    render: (row) => <Badge variant={row.modeBadgeVariant}>{row.mode}</Badge>
  },
  {
    id: "status",
    label: "Status",
    render: (row) => <span className="text-foreground">{row.status}</span>
  },
  {
    id: "pnl",
    label: "P&L",
    align: "right",
    render: (row) => <span className={cn("font-mono font-semibold", pnlToneClass[row.pnlTone])}>{row.pnl}</span>
  },
  {
    id: "return",
    label: "Total return",
    align: "right",
    render: (row) => <span className="font-mono text-foreground">{row.totalReturn}</span>
  },
  {
    id: "sharpe",
    label: "Sharpe",
    align: "right",
    render: (row) => <span className="font-mono text-foreground" title={row.sharpeMethodology ?? undefined}>{row.sharpe}</span>
  },
  {
    id: "promotion",
    label: "Promotion",
    render: (row) => <span className="text-muted-foreground">{row.promotionState ?? "-"}</span>
  }
];

const brokerageAccountColumns: DenseDataTableColumn<PortfolioBrokerageAccountRow>[] = [
  {
    id: "account",
    label: "Account",
    render: (row) => (
      <span className="block min-w-0">
        <span className="block font-semibold text-foreground">{row.kind}</span>
        <span className="block truncate text-xs text-muted-foreground">{row.label}</span>
      </span>
    )
  },
  {
    id: "health",
    label: "Health",
    render: (row) => <Badge variant={row.healthBadgeVariant}>{row.health}</Badge>
  },
  {
    id: "equity",
    label: "Equity",
    align: "right",
    render: (row) => <span title={row.equity} className="font-mono text-foreground">{row.equity}</span>
  },
  {
    id: "cash",
    label: "Cash",
    align: "right",
    render: (row) => <span title={row.cash} className="font-mono text-foreground">{row.cash}</span>
  },
  {
    id: "buying-power",
    label: "Buying power",
    align: "right",
    render: (row) => <span title={row.buyingPower} className="font-mono text-foreground">{row.buyingPower}</span>
  },
  {
    id: "synced",
    label: "Synced",
    render: (row) => <span className="font-mono text-xs text-muted-foreground"><TimeText value={row.syncedAt} precision="second" /></span>
  },
  {
    id: "warnings",
    label: "Warnings",
    align: "right",
    render: (row) => (
      <span className={cn("font-mono text-xs", row.hasWarning ? "text-warning" : "text-success")}>
        {row.warningCount}
      </span>
    )
  }
];

const brokeragePositionColumns: DenseDataTableColumn<PortfolioBrokeragePositionRow>[] = [
  { id: "mark-readiness", label: "Mark readiness", render: (row) => <MarkFreshnessCell mark={row.markFreshness} /> },
  {
    id: "account",
    label: "Account",
    render: (row) => (
      <span className="block min-w-0">
        <span className="block font-semibold text-foreground">{row.accountKind}</span>
        <span className="block text-xs text-muted-foreground">{row.accountLabel}</span>
      </span>
    )
  },
  {
    id: "symbol",
    label: "Symbol",
    render: (row) => <span className="font-mono font-semibold text-foreground">{row.symbol}</span>
  },
  {
    id: "quantity",
    label: "Qty",
    align: "right",
    render: (row) => <PositionAmount row={row} label="quantity" field="quantity" value={row.quantity} />
  },
  {
    id: "average",
    label: "Avg",
    align: "right",
    render: (row) => <PositionAmount row={row} label="average entry price" field="average-price" value={row.averagePrice} />
  },
  {
    id: "mark",
    label: "Mark",
    align: "right",
    render: (row) => <PositionAmount row={row} label="mark" field="mark" value={row.markPrice} />
  },
  {
    id: "market-value",
    label: "Market value",
    align: "right",
    render: (row) => <PositionAmount row={row} label="market value" field="market-value" value={row.marketValue} />
  },
  {
    id: "unrealized-pnl",
    label: "Unrealized P&L",
    align: "right",
    render: (row) => <PositionAmount row={row} label="unrealized P&L" field="unrealized-pnl" value={row.unrealizedPnl}>
      <span className={cn("font-mono font-semibold", pnlToneClass[row.pnlTone])}>{row.unrealizedPnl}</span>
    </PositionAmount>
  },
  {
    id: "coverage",
    label: "Coverage",
    render: (row) => (
      <Badge variant={row.securityCoverage === "Covered" ? "success" : "warning"}>
        {row.securityCoverage}
      </Badge>
    )
  }
];

function PositionAmount({ row, label, field, value, stale, children }: {
  row: PortfolioBrokeragePositionRow | PortfolioPositionRow; label: string; field: string;
  value: string; stale?: boolean; children?: ReactNode;
}) {
  const reference = "amountPassports" in row ? row.amountPassports?.[field] : null;
  return <AmountPassportTrigger compact className="font-mono" selection={{
    label: `${row.symbol} ${label}`, category: "Position valuation", displayValue: value, reference,
    currency: field === "quantity" ? null : row.currency,
    unit: field === "quantity"
      ? "quantityUnit" in row ? row.quantityUnit : "position units"
      : field === "mark" || field === "average-price" ? "currency per position unit" : "currency",
    mark: field === "quantity" || field === "average-price" ? null : row.markFreshness,
    freshness: stale ? "stale" : undefined,
    unavailableReason: "This position value has no retained snapshot address. The displayed observation remains available for review."
  }}>{"quantityUnit" in row ? <span title={value}>{children ?? value}</span> : children ?? value}</AmountPassportTrigger>;
}

type PortfolioRouteViewId = "overview" | "attribution" | "brokerage-sync";

export function resolvePortfolioRouteView(pathname: string): PortfolioRouteViewId {
  // Match the segment right after /portfolio so a dynamic parameter deeper in
  // the path can never collide with a view keyword.
  const segments = pathname.split("/").filter(Boolean);
  if (segments[1] === "attribution") {
    return "attribution";
  }
  if (segments[1] === "brokerage-sync") {
    return "brokerage-sync";
  }
  return "overview";
}

const portfolioRouteViewCopy: Record<PortfolioRouteViewId, { title: string; description: string }> = {
  overview: {
    title: "Holdings",
    description: "See what the portfolio holds, what it is worth, and how current the prices are."
  },
  attribution: {
    title: "Run attribution evidence",
    description: "See how each strategy run contributed to portfolio value."
  },
  "brokerage-sync": {
    title: "Brokerage connection and coverage",
    description: "Compare the broker's accounts and positions with what Meridian holds."
  }
};

export function PortfolioScreen(props: PortfolioScreenProps) {
  const { pathname, search } = useLocation();
  const context = runContext(search);
  const id = context.get("runId");
  if (resolvePortfolioRouteView(pathname) === "attribution" && id) {
    return <RunInvestigation key={JSON.stringify([id, context.get("fundAccountId")])} runId={id} chart={PortfolioDrillInChart} />;
  }

  return (
    <KpiProvider models={{ portfolio: props.portfolio, trading: props.trading }}>
      <PortfolioScreenContent {...props} />
    </KpiProvider>
  );
}

function PortfolioScreenContent({
  portfolio,
  trading,
  strategy,
  accounting,
  brokerageConnection,
  brokeragePortfolio,
  multiAssetCoverage,
  refreshStatus,
  onBrokerageSynced
}: PortfolioScreenProps) {
  const location = useLocation();
  const navigate = useNavigate();
  const [searchParams, setSearchParams] = useSearchParams();
  const figureContext = useWorkspaceFigureContext();
  const routeView = resolvePortfolioRouteView(location.pathname);
  const routeCopy = portfolioRouteViewCopy[routeView];
  const showOverview = routeView === "overview";
  const showAttribution = routeView === "attribution";
  const showBrokerageSync = routeView === "brokerage-sync";
  const linkedAccount = showBrokerageSync ? searchParams.get("fundAccountId") : null;
  const positionProvider = linkedAccount ? searchParams.get("positionProvider") : null;
  const brokerageAccountButtonRefs = useRef<Record<string, HTMLButtonElement | null>>({});
  const shouldFocusBrokerageAccount = useRef(false);
  const drillInRequest = useRef<AbortController | null>(null);
  const [selectedRunDrillIn, setSelectedRunDrillIn] = useState<PortfolioRunDrillInData | null>(null);
  const [portfolioExplorer, setPortfolioExplorer] = useState<FinancialRecordExplorerDto | null>(null);
  const [positionSource, setPositionSource] = useState<"live" | "retained">("live");
  const retainedSource = showAttribution || positionSource === "retained";
  // The retained run belongs to the explorer read model, not the selected live strategy.
  const retainedRunId = portfolioExplorer?.scopeItems.find((item) => /^(run|run id)$/i.test(item.label.trim()))?.value;
  const formatRetainedRunLabel = useCallback((runId: string) => resolveRetainedPortfolioRunLabel(runId, portfolio, strategy), [portfolio, strategy]);
  const retainedRunLabel = retainedRunId ? formatRetainedRunLabel(retainedRunId) : "Retained run";
  const retainedSourceLabel = retainedRunLabel === "Retained run" ? "Retained run records" : `${retainedRunLabel} records`;
  const retainedAsOf = portfolioExplorer?.scopeItems.find((item) => item.label.trim().toLowerCase() === "as of")?.value;
  const [linkedSnapshot, setLinkedSnapshot] = useState<{
    provider: string;
    account: string;
    portfolio: BrokerageHouseholdPortfolio | null;
  } | null>(null);
  const activeLinkedSnapshot = linkedSnapshot?.provider === positionProvider && linkedSnapshot.account === linkedAccount
    ? linkedSnapshot : null;
  const household = positionProvider ? activeLinkedSnapshot?.portfolio : brokeragePortfolio;

  const [linkedSnapshotVersion, setLinkedSnapshotVersion] = useState(0);
  const handleBrokerageSynced = useCallback(() => {
    setLinkedSnapshotVersion((version) => version + 1);
    return onBrokerageSynced?.();
  }, [onBrokerageSynced]);

  // Only another provider or account clears the page. A sync reloads the same one in place, so its
  // result stays on screen while the new snapshot loads.
  useEffect(() => setLinkedSnapshot(null), [positionProvider, linkedAccount]);

  useEffect(() => {
    if (!positionProvider || !linkedAccount) return;
    const controller = new AbortController();
    void getBrokerageHouseholdPortfolio(positionProvider, {
      fundAccountId: linkedAccount,
      signal: controller.signal,
      allowDevelopmentFallback: false
    }).then((payload) => {
      if (!controller.signal.aborted) {
        setLinkedSnapshot({ provider: positionProvider, account: linkedAccount, portfolio: payload });
      }
    }).catch(() => {
      if (!controller.signal.aborted) {
        setLinkedSnapshot({ provider: positionProvider, account: linkedAccount, portfolio: null });
      }
    });
    return () => controller.abort();
  }, [positionProvider, linkedAccount, linkedSnapshotVersion]);

  // On the brokerage route the household is narrowed to the scope's fund (or entity) when the
  // organization graph places its accounts; accounts it does not place are counted, never hidden
  // silently. Other Portfolio routes keep the whole household (the bar shows the fund retained).
  const fundScope = useFundScopeNarrowingContext();
  const brokerageFundScope = useMemo(() => {
    if (!showBrokerageSync || !fundScope) return null;
    const narrowed = narrowHouseholdPortfolioToFundScope(
      household,
      fundScope.structure,
      { entityId: fundScope.entityId, fundId: fundScope.fundId },
      fundScope.loading
    );
    return { ...narrowed, note: describeFundScopeNarrowing(narrowed.accounts, "brokerage accounts", fundScope.names) };
  }, [showBrokerageSync, fundScope, household]);
  const scopedBrokeragePortfolio = brokerageFundScope ? brokerageFundScope.portfolio : household;
  const requestedPositionRef = searchParams.get("positionRef");
  const requestedBrokerageAccount = searchParams.get("brokerageAccount") ?? (positionProvider ? linkedAccount : null);
  const requestedBrokeragePositionId = searchParams.get("brokeragePosition");
  const [brokeragePanel, setBrokerageInspector] = useLinkedRecordSelection<"account" | "position">(requestedBrokeragePositionId);
  const brokerageInspector = brokeragePanel ?? (requestedBrokeragePositionId ? "position" : "account");
  const updateLinkedBrokerageAccount = (key: string) => setSearchParams((current) => {
    const next = new URLSearchParams(current);
    if (key === "all") {
      next.delete("fundAccountId");
      next.delete("positionProvider");
      next.delete("recordScope");
    } else {
      next.set("fundAccountId", key);
    }
    next.delete("brokerageAccount");
    next.delete("brokeragePosition");
    return next;
  }, { replace: true });
  const vm = usePortfolioScreenViewModel({
    portfolio,
    trading,
    strategy,
    accounting,
    brokerageConnection,
    brokeragePortfolio: scopedBrokeragePortfolio,
    onBrokerageAccountChange: positionProvider ? updateLinkedBrokerageAccount : undefined,
    multiAssetCoverage,
    selectedRunDrillIn,
    requestedPositionRef,
    requestedBrokerageAccount,
    requestedBrokeragePositionId,
    pathname: location.pathname
  });
  const holding = vm.selectedPosition;
  const holdingContext = useRecordWorkspaceContext(holding?.record ?? null,
    holding?.linkedRef ? { positionRef: holding.linkedRef } : null, `#${vm.positionDetailId}`);
  const holdingAssetRoute = holding ? workstationRouteWithQuery("portfolioAssetDetail", { symbol: holding.title, source: "portfolio" }) : null;
  const holdingAssetHref = holdingAssetRoute && holdingContext
    ? appendRecordWorkspaceContext(holdingAssetRoute, holdingContext) ?? holdingAssetRoute : holdingAssetRoute;

  const brokerageAccount = showBrokerageSync
    ? findUniqueRecord(scopedBrokeragePortfolio?.accounts ?? [], (account) => account.fundAccountId === vm.selectedBrokerageAccountKey)
    : null;
  const brokerageAccountRecord: RecordIdentity | null = brokerageAccount ? {
    kind: "account",
    id: brokerageAccount.fundAccountId,
    name: brokerageAccount.displayName,
    status: brokerageAccount.health,
    asOf: brokerageAccount.comparisonAsOf ?? brokerageAccount.syncedAt,
    trust: brokerageAccount.health === "Healthy" && brokerageAccount.warnings.length === 0 ? "Sync healthy" : "Sync review required",
    trustTone: brokerageAccount.health === "Healthy" && brokerageAccount.warnings.length === 0 ? "ready" : "review",
    scope: { fundAccountId: brokerageAccount.fundAccountId, provider: brokerageAccount.providerId }
  } : null;
  const brokerageAccountContext = useRecordWorkspaceContext(brokerageAccountRecord, {
    brokerageAccount: brokerageAccount?.fundAccountId,
    brokeragePosition: ""
  }, "#portfolio-brokerage-active-detail");

  const brokeragePosition = showBrokerageSync
    ? findUniqueRecord(scopedBrokeragePortfolio?.positions ?? [], (position) => brokeragePositionId(position) === vm.selectedBrokeragePositionId)
    : null;
  const brokeragePositionRecord: RecordIdentity | null = brokeragePosition ? {
    ...positionRecordIdentity({
      positionKey: brokeragePosition.positionId,
      symbol: brokeragePosition.symbol,
      side: brokeragePosition.quantity < 0 ? "Short" : "Long"
    }, presentMarkFreshness(brokeragePosition.markFreshness), brokeragePosition.fundAccountId),
    ...(brokeragePosition.comparisonAsOf ? { asOf: brokeragePosition.comparisonAsOf, status: "Comparison only" } : {}),
    assetClass: brokeragePosition.security?.assetClass ?? brokeragePosition.assetClass,
    scope: {
      symbol: brokeragePosition.symbol,
      fundAccountId: brokeragePosition.fundAccountId,
      securityId: brokeragePosition.security?.securityId,
      provider: brokeragePosition.providerId
    }
  } : null;
  const brokeragePositionContext = useRecordWorkspaceContext(brokeragePositionRecord, {
    brokerageAccount: vm.selectedBrokerageAccountKey,
    brokeragePosition: vm.selectedBrokeragePositionId
  }, "#portfolio-brokerage-active-detail");
  const brokerageRecord = brokerageInspector === "position" ? brokeragePositionRecord : brokerageAccountRecord;
  const brokerageRecordContext = brokerageInspector === "position" ? brokeragePositionContext : brokerageAccountContext;
  const positionsTable = usePortfolioPositionsTable();
  const visiblePositionRows = useMemo(
    () => selectPortfolioPositionRows(vm.positionRows, positionsTable.state),
    [vm.positionRows, positionsTable.state]
  );
  const positionSideOptions = useMemo(() => getPositionSideOptions(vm.positionRows), [vm.positionRows]);
  const selectedVisiblePositionIndex = visiblePositionRows.findIndex((row) => row.id === vm.selectedPosition?.id);
  const selectedPositionOutsideResults = Boolean(vm.selectedPosition && selectedVisiblePositionIndex < 0);
  const portfolioExplorerPresentation = useMemo(
    () => buildPortfolioExplorerPresentation(portfolioExplorer, formatRetainedRunLabel),
    [portfolioExplorer, formatRetainedRunLabel]
  );

  useEffect(() => {
    if (!shouldFocusBrokerageAccount.current) {
      return;
    }

    shouldFocusBrokerageAccount.current = false;
    brokerageAccountButtonRefs.current[vm.selectedBrokerageAccountKey]?.focus();
  }, [vm.selectedBrokerageAccountKey]);

  // Invalidate even when the operator returns to the same run before the first read settles.
  useLayoutEffect(() => {
    setSelectedRunDrillIn(null);
    return () => {
      drillInRequest.current?.abort();
      drillInRequest.current = null;
    };
  }, [vm.selectedRun?.id, routeView, portfolio?.fundAccountId, fundScope?.entityId, fundScope?.fundId, figureContext?.sourceScope?.portfolio]);

  const selectedCurve = selectedRunDrillIn?.runId === vm.selectedRun?.id ? selectedRunDrillIn?.drawdownProfile : null;

  useEffect(() => {
    let cancelled = false;

    void getFinancialRecordExplorer("portfolio").then((explorer) => {
      if (!cancelled) {
        setPortfolioExplorer(explorer);
      }
    }).catch(() => {
      if (!cancelled) {
        setPortfolioExplorer(null);
      }
    });

    return () => {
      cancelled = true;
    };
  }, []);

  async function savePortfolioExplorerView(request: FinancialRecordExplorerSavedViewSaveRequestDto) {
    await saveFinancialRecordExplorerView("portfolio", request);
    setPortfolioExplorer(await getFinancialRecordExplorer("portfolio"));
  }

  async function loadSelectedRunDrillIn() {
    const runId = vm.selectedRun?.id;
    if (!runId) {
      return;
    }

    drillInRequest.current?.abort();
    const controller = new AbortController();
    drillInRequest.current = controller;
    setSelectedRunDrillIn({
      runId,
      attribution: null,
      drawdownProfile: null,
      cashFlow: null,
      trades: null,
      isLoading: true,
      error: null
    });

    const evidence = await readPortfolioRunEvidence(runId, controller.signal);
    if (!controller.signal.aborted) {
      setSelectedRunDrillIn(evidence);
    }
  }

  function handleBrokerageAccountFilterKeyDown(event: KeyboardEvent<HTMLDivElement>) {
    const command = resolveBrokerageAccountFilterKeyCommand(event.key);
    if (!command) {
      return;
    }

    event.preventDefault();
    shouldFocusBrokerageAccount.current = true;
    vm.selectAdjacentBrokerageAccount(command);
  }

  // The shell records reloads per payload. Outside the shell use the Portfolio poll.
  // A failed or overdue reload can lower confidence. Its time never dates an amount.
  const headlineFigures = resolveFigureEvidence(figureContext, "portfolio");
  const headlineRefreshFailed = figureContext
    ? figureContext.staleSources.includes("portfolio")
    : refreshStatus?.phase === "partial" || refreshStatus?.phase === "failed";
  const loadedAt = headlineFigures.asOf ?? refreshStatus?.lastSucceededAt;
  const pastBudget = loadedAt && Date.now() - Date.parse(loadedAt) > PORTFOLIO_FRESHNESS_BUDGET_MS;
  const hasLiveFigures = vm.hasPositionPopulation || vm.fallbackStats.some(metric => metric.financialValue?.exactValue != null);
  const payloadFreshness: MetricFreshness = !hasLiveFigures ? "unverified"
    : headlineRefreshFailed || pastBudget ? "stale" : headlineFigures.freshness ?? "fresh";
  // Brokerage account selection filters only the brokerage table. The live strip
  // belongs to Portfolio and each amount has its own observation and coverage.
  const liveSource = describeLiveHoldingsSource(portfolio?.fundAccountId);
  const headlineProvenance = {
    source: figureContext?.dataLabel ? `${vm.positionSourceLabel} (${figureContext.dataLabel})` : vm.positionSourceLabel,
    scope: liveSource.accountRef ? `Account ${liveSource.accountRef}` : "All workspace positions"
  };
  const headlineMetrics = withPortfolioMarkEvidence(vm.fallbackStats, vm.positionRows, payloadFreshness)
    .map(metric => ({
      ...metric,
      provenance: { ...headlineProvenance, asOf: metric.financialValue?.observedAtUtc ?? null }
    }));
  const observedExposure = headlineMetrics.find(metric =>
    metric.id === "portfolio-total-exposure" && metric.freshness === "fresh"
  )?.financialValue;
  const headlineFreshness = worstMetricFreshness(headlineMetrics);
  // A refresh can establish a failed or overdue read, but it cannot date a valuation.
  const observations = headlineMetrics.filter(metric => metric.id !== "portfolio-open-positions")
    .map(metric => metric.financialValue?.observedAtUtc);
  const observedTimes = observations.filter((value): value is string => !!value && Number.isFinite(Date.parse(value)));
  const allObserved = observedTimes.length > 0 && observedTimes.length === observations.length;
  const earliest = allObserved ? observedTimes.reduce((a, b) => Date.parse(a) <= Date.parse(b) ? a : b) : null;
  const freshnessTone: OperationalTrustTone = !hasLiveFigures || (headlineRefreshFailed && refreshStatus?.phase === "failed") ? "blocked"
    : headlineFreshness === "stale" ? "review"
    : headlineFreshness === "unverified" || !earliest ? "unknown" : "ready";
  const freshnessLabel = headlineFreshness === "stale" ? "Data stale"
    : headlineFreshness === "unverified" || !earliest ? "Freshness unknown"
    : `Observed ${formatDateTime(earliest)}`;
  const freshnessDetail = !hasLiveFigures ? "No Portfolio observations were supplied."
    : headlineRefreshFailed ? "The latest refresh did not complete. Last loaded figures are shown."
    : showBrokerageSync && brokerageAccount?.comparisonAsOf ? `Comparison only · ${formatDateTime(brokerageAccount.comparisonAsOf)}`
    : showBrokerageSync && scopedBrokeragePortfolio?.asOf ? `Latest brokerage portfolio snapshot · ${formatDateTime(scopedBrokeragePortfolio.asOf)}`
    : earliest && headlineFreshness === "fresh" ? "Earliest observation among the displayed amounts."
    : "Observation times and valuation coverage are stated per figure.";
  const registryIdsByLegacyId: Record<string, KpiId> = {
    "portfolio-total-exposure": "portfolio.total-exposure",
    "portfolio-unrealized-pnl": "portfolio.unrealized-pnl",
    "portfolio-cash": "portfolio.cash",
    "portfolio-open-positions": "portfolio.open-positions"
  };
  // Presentation evidence can lower trust, but never supply a second value for a KPI.
  const liveKpiContexts = Object.fromEntries(headlineMetrics.map((metric) => [
    registryIdsByLegacyId[metric.id],
    { freshness: metric.freshness, provenance: metric.provenance, delta: metric.delta, baseline: metric.baseline, basis: metric.basis }
  ])) as Partial<Record<KpiId, Pick<MetricSnapshot, "freshness" | "provenance" | "delta" | "baseline" | "basis">>>;
  const retainedKpiContext = {
    freshness: portfolioExplorer && !portfolioExplorer.isBlocked ? "fresh" as const : "unverified" as const,
    provenance: { source: retainedSourceLabel, asOf: retainedAsOf, scope: retainedRunLabel === "Retained run" ? "Retained source scope" : retainedRunLabel }
  };
  const retainedKpiContexts = {
    "portfolio.retained-market-value": retainedKpiContext,
    "portfolio.retained-records": retainedKpiContext
  };
  const sessionSource = describeBrokerageSessionSource(trading?.brokerage);
  const sessionPositions = readTradingPositions(trading);
  const positionSourceDescriptor = retainedSource ? describeRetainedRunSource(retainedRunId, retainedAsOf) : liveSource;
  const positionSourceDifferences = showBrokerageSync || retainedSource
    ? []
    : buildPositionSourceDifferences({ holdings: portfolio?.positions, session: sessionPositions, sessionLabel: sessionSource.label });
  const compareSourcesRequested = location.hash === "#compare-sources";
  const figureDifferenceNote = showBrokerageSync
    ? null
    : buildPortfolioFigureDifferenceNote({
        headerMetrics: headlineMetrics,
        headerProvenance: headlineProvenance,
        explorer: portfolioExplorerPresentation,
        retainedRunLabel
      });
  const completenessTone: OperationalTrustTone = vm.hasPositions && vm.hasRuns
    ? "ready"
    : vm.hasPositions || vm.hasRuns
      ? "review"
      : "blocked";
  const workflowBlocker = vm.workflowTaskPanel && vm.workflowTaskPanel.statusTone !== "success"
    ? {
        value: vm.workflowTaskPanel.statusLabel,
        detail: vm.workflowTaskPanel.selectedSummary,
        tone: vm.workflowTaskPanel.statusTone === "danger" ? "blocked" as const : "review" as const
      }
    : undefined;

  const readinessHandoff = vm.workflowTaskPanel ? (
    <section
      role="region"
      aria-label={vm.workflowTaskPanel.regionLabel}
      className="min-w-0"
    >
      <TechnicalDetails
        label={`${vm.workflowTaskPanel.title} · ${vm.workflowTaskPanel.statusLabel}`}
        open={showBrokerageSync ? true : undefined}
      >
        <div className="flex flex-col gap-4 lg:flex-row lg:items-start lg:justify-between">
          <div className="min-w-0">
            <div className={eyebrowClassName(vm.workflowTaskPanel.eyebrow)}>{vm.workflowTaskPanel.eyebrow}</div>
            <div className="mt-2 flex flex-wrap items-center gap-2">
              <h3 className="text-base font-semibold text-foreground">{vm.workflowTaskPanel.title}</h3>
              <Badge variant={workflowStatusVariant(vm.workflowTaskPanel.statusTone)}>
                {vm.workflowTaskPanel.statusLabel}
              </Badge>
            </div>
            <p className="mt-2 max-w-4xl text-sm leading-6 text-muted-foreground">
              {vm.workflowTaskPanel.description}
            </p>
            <p className="mt-3 text-sm leading-6 text-foreground">{vm.workflowTaskPanel.selectedSummary}</p>
            <div className="mt-4 flex flex-wrap gap-2" aria-label={vm.workflowTaskPanel.actionListLabel}>
              {vm.workflowTaskPanel.actions.map((action) => (
                <Button key={action.id} asChild variant={action.variant} size="sm">
                  <Link to={action.href} aria-label={action.ariaLabel} aria-describedby={action.detailId}>
                    <PortfolioWorkflowTaskActionIcon actionId={action.id} />
                    {action.label}
                    <span id={action.detailId} className="sr-only">{action.detail}</span>
                  </Link>
                </Button>
              ))}
            </div>
          </div>
          <div className="flex flex-wrap items-center gap-2 lg:justify-end">
            {vm.workflowTaskPanel.chips.map((chip) => (
              <PortfolioChip key={chip.label} label={chip.label} value={chip.value} />
            ))}
          </div>
        </div>

        <div className="mt-4 grid gap-4 xl:grid-cols-[1fr_0.8fr]">
          <DetailFields fields={vm.workflowTaskPanel.statusRows} columns="auto" />
          <TechnicalDetails
            label="Technical source health"
            description="Endpoint contracts supporting this workflow."
            className="h-fit"
          >
            <div className="grid gap-2">
              {vm.workflowTaskPanel.backendLinks.map((link) => (
                <a
                  key={link.id}
                  href={link.href}
                  aria-label={link.ariaLabel}
                  className="flex min-w-0 items-center justify-between gap-3 rounded-md border border-border/60 bg-secondary/20 px-3 py-2 text-xs transition-colors hover:border-primary/50 hover:bg-primary/10"
                >
                  <span className="min-w-0 truncate font-medium text-foreground">{link.label}</span>
                  <span className="shrink-0 font-mono text-muted-foreground">
                    {link.method} {link.href}
                  </span>
                </a>
              ))}
            </div>
          </TechnicalDetails>
        </div>
      </TechnicalDetails>
    </section>
  ) : null;

  return (
    <KpiProvider models={{ portfolioExplorer }}>
    <div className={showOverview ? "space-y-3" : "space-y-5"}>
      <section
        role="region"
        aria-label="Portfolio workbench context"
        className="flex flex-wrap items-end justify-between gap-3"
      >
        <PageHeading title={routeCopy.title} purpose={routeCopy.description} descriptionKey={`portfolio:${routeView}`} />
        <div className="flex flex-wrap items-center justify-end gap-2">
          <Button asChild variant="outline" size="sm">
            <Link
              to={WORKSTATION_ROUTE_CATALOG.portfolioCashLadder}
              aria-label="Open the portfolio cash ladder: projected inflows and outflows with liquidity scenarios"
            >
              <Wallet className="size-4" aria-hidden />
              Cash Ladder
            </Link>
          </Button>
        </div>
      </section>

      {showOverview ? (
        <div className="flex flex-wrap items-center gap-3">
          <label htmlFor="portfolio-position-source" className="text-xs font-medium text-muted-foreground">Position source</label>
          <Select
            id="portfolio-position-source"
            className="max-w-full"
            value={positionSource}
            onChange={(event) => setPositionSource(event.target.value as "live" | "retained")}
          >
            <option value="live">{hasLiveFigures ? liveSource.label : "Live holdings"}</option>
            <option value="retained">{retainedSourceLabel}</option>
          </Select>
        </div>
      ) : null}
      {retainedSource || hasLiveFigures ? (
        <StatStrip
          ids={retainedSource
            ? ["portfolio.retained-market-value", "portfolio.retained-records"]
            : ["portfolio.total-exposure", "portfolio.unrealized-pnl", "portfolio.cash", "portfolio.open-positions"]}
          label="Portfolio headline metrics"
          contexts={retainedSource ? retainedKpiContexts : liveKpiContexts}
          compact={showOverview}
        />
      ) : (
        <p role="status" aria-label="Portfolio headline metrics" className="panel-surface px-4 py-2.5 text-sm">
          Portfolio figures unavailable
        </p>
      )}
      {showOverview || showAttribution ? (
        <TechnicalDetails id="compare-sources" label="Compare position sources" open={compareSourcesRequested || undefined}>
          <p className="text-xs leading-5 text-muted-foreground">{hasLiveFigures ? `${liveSource.label}.` : "Live holdings are unavailable."} {sessionPositions ? `Trading shows the ${sessionSource.label.charAt(0).toLowerCase()}${sessionSource.label.slice(1)} for the selected account, so the same symbol can read differently there.` : "Trading positions are unavailable for comparison."}</p>
          {positionSourceDifferences.length ? (
            <ul className="mt-2 space-y-1 text-xs leading-5 text-foreground" aria-label="Why these differ" data-testid="position-source-differences">
              {positionSourceDifferences.map((difference) => <li key={difference}>{difference}</li>)}
            </ul>
          ) : null}
          <p className="mt-2 text-xs leading-5 text-muted-foreground">Live holdings are the current portfolio view. Retained records belong to {retainedRunLabel === "Retained run" ? "the run supplied by the record source" : retainedRunLabel}. Market value and exposure have different financial meanings; neither substitutes for the other.</p>
          {figureDifferenceNote ? <FigureDifferenceNote note={figureDifferenceNote} /> : null}
          {retainedRunId ? (
            <TechnicalDetails label="Retained source identity" className="mt-3">
              <dl><dt className="text-xs text-muted-foreground">Retained run ID</dt><dd className="font-mono text-xs">{retainedRunId}</dd></dl>
            </TechnicalDetails>
          ) : null}
          <div className="mt-3 space-y-2">
            {hasLiveFigures ? <StatStrip ids={["portfolio.total-exposure", "portfolio.open-positions"]} contexts={liveKpiContexts} label="Live holdings comparison" /> : null}
            <StatStrip ids={["portfolio.retained-market-value", "portfolio.retained-records"]} contexts={retainedKpiContexts} label="Retained records comparison" />
          </div>
        </TechnicalDetails>
      ) : null}

      <OperationalTrustSummary
        label="Portfolio data confidence"
        source={{
          value: retainedSource ? retainedSourceLabel : vm.positionSourceLabel,
          detail: retainedSource ? "Retained record source used by this route" : "Holdings source used by this route",
          tone: retainedSource ? portfolioExplorer && !portfolioExplorer.isBlocked ? "ready" : "blocked" : isUnavailableLabel(vm.positionSourceLabel) ? "blocked" : "ready"
        }}
        scope={{
          label: retainedSource ? "Scope" : "Account",
          value: retainedSource ? "Retained run scope" : showBrokerageSync ? vm.selectedBrokerageAccount.title
            : hasLiveFigures ? liveSource.label : "Scope unknown",
          detail: retainedSource ? "Exact scope is retained with the record source" : routeView === "brokerage-sync" ? "Selected brokerage account" : "Current portfolio account scope",
          tone: retainedSource ? "unknown" : !showBrokerageSync ? hasLiveFigures ? "ready" : "unknown"
            : vm.selectedBrokerageAccount.statusTone === "danger"
            ? "blocked"
            : vm.selectedBrokerageAccount.statusTone === "warning"
              ? "review"
              : vm.selectedBrokerageAccount.statusTone === "success"
                ? "ready"
                : "unknown"
        }}
        freshness={{
          value: retainedSource ? retainedAsOf ? formatDateTime(retainedAsOf) : VALUE_STATE_LABELS.unavailable : freshnessLabel,
          detail: retainedSource ? "Retained source observation" : freshnessDetail,
          tone: retainedSource ? "unknown" : freshnessTone
        }}
        completeness={{
          value: retainedSource ? portfolioExplorer ? `${portfolioExplorer.rows.length} retained rows loaded` : VALUE_STATE_LABELS.unavailable : `${vm.positionCountLabel} · ${vm.runCountLabel}`,
          detail: retainedSource ? "Loaded record rows; retained totals may cover a broader population"
            : vm.hasPositionPopulation ? "Holdings and run evidence loaded" : "Holdings could not be verified",
          tone: retainedSource ? portfolioExplorer ? "ready" : "blocked" : completenessTone
        }}
        blocker={retainedSource
          ? portfolioExplorer?.isBlocked
            ? { value: portfolioExplorer.blockedReason || "Retained record source blocked", tone: "blocked" }
            : undefined
          : workflowBlocker}
      />

      {showOverview ? null : readinessHandoff}

      {showBrokerageSync && vm.multiAssetCoveragePanel ? (
        <Card className={cn("panel-surface border", cashFlowBorderClass[vm.multiAssetCoveragePanel.statusTone])}>
          <CardHeader>
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div>
                <div className="eyebrow-label">Coverage</div>
                <CardTitle className="mt-2 flex items-center gap-2 text-base">
                  <Network className="h-4 w-4 text-primary" />
                  {vm.multiAssetCoveragePanel.title}
                </CardTitle>
                <CardDescription>{vm.multiAssetCoveragePanel.description}</CardDescription>
              </div>
              <Badge variant={workflowStatusVariant(vm.multiAssetCoveragePanel.statusTone)}>
                {vm.multiAssetCoveragePanel.statusLabel}
              </Badge>
            </div>
          </CardHeader>
          <CardContent className="space-y-4">
            <div className="flex flex-wrap items-center gap-2">
              {vm.multiAssetCoveragePanel.chips.map((chip) => (
                <PortfolioChip key={chip.label} label={chip.label} value={chip.value} />
              ))}
            </div>
            <div className="grid gap-3">
              {vm.multiAssetCoveragePanel.groups.map((group) => (
                <section
                  key={group.id}
                  role="group"
                  aria-label={`${group.label} multi-asset coverage`}
                  className={cn("rounded-lg border bg-background/20 p-3", cashFlowBorderClass[group.statusTone])}
                >
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <div className="min-w-0">
                      <div className="text-sm font-semibold text-foreground">{group.label}</div>
                      <div className="mt-1 text-xs text-muted-foreground">{group.summary}</div>
                    </div>
                    <Badge variant={workflowStatusVariant(group.statusTone)}>{group.label}</Badge>
                  </div>
                  <div className="mt-3 grid gap-3">
                    {group.rows.map((row) => (
                      <div key={row.id} className="rounded-md border border-border/60 bg-secondary/20 px-3 py-3">
                        <div className="flex flex-wrap items-start justify-between gap-3">
                          <div className="min-w-0">
                            <div className="font-semibold text-foreground">{row.displayName}</div>
                            <div className="mt-1 text-xs leading-5 text-muted-foreground">{row.summary}</div>
                          </div>
                          <Badge variant={workflowStatusVariant(row.statusTone)}>{row.statusLabel}</Badge>
                        </div>
                        <div className="mt-3 grid gap-2 md:grid-cols-3">
                          <div className="rounded-md border border-border/60 bg-background/30 px-3 py-2">
                            <div className="text-xs uppercase text-muted-foreground">Readiness</div>
                            <div className="mt-1 text-xs text-foreground">{row.readinessDetail}</div>
                          </div>
                          <div className="rounded-md border border-border/60 bg-background/30 px-3 py-2">
                            <div className="text-xs uppercase text-muted-foreground">Ledger</div>
                            <div className="mt-1 text-xs text-foreground">{row.ledgerLabel}</div>
                          </div>
                          <div className="rounded-md border border-border/60 bg-background/30 px-3 py-2">
                            <div className="text-xs uppercase text-muted-foreground">Reconciliation</div>
                            <div className="mt-1 text-xs text-foreground">{row.reconciliationLabel}</div>
                          </div>
                        </div>
                        <div className="mt-3 grid gap-3 xl:grid-cols-[1fr_0.9fr]">
                          <div>
                            <div className="text-xs uppercase text-muted-foreground">Evidence targets</div>
                            <div className="mt-2 flex flex-wrap gap-2">
                              {row.evidenceTargets.map((target) => (
                                <a
                                  key={target.id}
                                  href={target.href}
                                  aria-label={target.ariaLabel}
                                  className="inline-flex items-center gap-2 rounded-md border border-border/60 bg-background/40 px-2 py-1 text-xs hover:border-primary/50 hover:bg-primary/10"
                                >
                                  <Badge variant={workflowStatusVariant(target.statusTone)}>{target.statusLabel}</Badge>
                                  <span className="font-medium text-foreground">{target.label}</span>
                                  <span className="text-muted-foreground">{target.category}</span>
                                  <span className="font-mono text-muted-foreground">{target.requiredLabel}</span>
                                </a>
                              ))}
                            </div>
                          </div>
                          <div>
                            <div className="text-xs uppercase text-muted-foreground">Review targets</div>
                            <div className="mt-2 grid gap-2">
                              {row.blockerTargets.length > 0 ? row.blockerTargets.map((target) => (
                                target.href ? (
                                  <a
                                    key={target.id}
                                    href={target.href}
                                    aria-label={target.ariaLabel}
                                    className="rounded-md border border-warning/30 bg-warning/10 px-2 py-1 text-xs text-warning hover:border-warning/60"
                                  >
                                    <span className="font-semibold">{target.label}</span>
                                    <span className="ml-2">{target.source}</span>
                                    <span className="ml-2">{target.detail}</span>
                                  </a>
                                ) : (
                                  <div key={target.id} aria-label={target.ariaLabel} className="rounded-md border border-warning/30 bg-warning/10 px-2 py-1 text-xs text-warning">
                                    <span className="font-semibold">{target.label}</span>
                                    <span className="ml-2">{target.source}</span>
                                    <span className="ml-2">{target.detail}</span>
                                  </div>
                                )
                              )) : (
                                <div className="rounded-md border border-border/60 bg-background/30 px-2 py-1 text-xs text-muted-foreground">
                                  {row.blockerLabel}
                                </div>
                              )}
                            </div>
                          </div>
                        </div>
                        {row.drillThroughTargets.length > 0 ? (
                          <div className="mt-3">
                            <div className="text-xs uppercase text-muted-foreground">Drill-through targets</div>
                            <div className="mt-2 flex flex-wrap gap-2">
                              {row.drillThroughTargets.map((target) => (
                                <a
                                  key={target.id}
                                  href={target.href}
                                  aria-label={target.ariaLabel}
                                  className="inline-flex items-center gap-2 rounded-md border border-border/60 bg-background/40 px-2 py-1 text-xs hover:border-primary/50 hover:bg-primary/10"
                                >
                                  <Badge variant={workflowStatusVariant(target.statusTone)}>{target.statusLabel}</Badge>
                                  <span className="font-medium text-foreground">{target.label}</span>
                                  <span className="text-muted-foreground">{target.type}</span>
                                  <span className="font-mono text-muted-foreground">{target.source}</span>
                                </a>
                              ))}
                            </div>
                          </div>
                        ) : null}
                      </div>
                    ))}
                  </div>
                </section>
              ))}
            </div>
            {vm.multiAssetCoveragePanel.blockerMessages.length > 0 ? (
              <div className="rounded-md border border-warning/30 bg-warning/10 px-3 py-2 text-sm text-warning">
                {vm.multiAssetCoveragePanel.blockerMessages.map((message) => (
                  <div key={message}>{message}</div>
                ))}
              </div>
            ) : null}
            <TechnicalDetails
              label="Coverage source details"
              description="Technical route for the retained multi-asset coverage evidence."
            >
              <a href={vm.multiAssetCoveragePanel.evidenceRoute} className="text-xs font-medium text-primary hover:underline">
                Open coverage endpoint: {vm.multiAssetCoveragePanel.evidenceRouteLabel}
              </a>
            </TechnicalDetails>
          </CardContent>
        </Card>
      ) : null}

      {showBrokerageSync ? (
      <Card className={cn("panel-surface border", cashFlowBorderClass[vm.brokerageConnectionTone])}>
        <CardHeader>
          <div className="flex flex-wrap items-start justify-between gap-3">
            <div>
              <div className={eyebrowClassName(vm.brokeragePanelEyebrow)}>{vm.brokeragePanelEyebrow}</div>
              <CardTitle className="mt-2 flex items-center gap-2 text-base">
                <BriefcaseBusiness className="h-4 w-4 text-primary" />
                Live brokerage portfolio
              </CardTitle>
              <CardDescription>{vm.brokerageConnectionDetail}</CardDescription>
            </div>
            <Badge variant={vm.brokerageConnectionTone === "default" ? "outline" : vm.brokerageConnectionTone}>
              {vm.brokerageConnectionLabel}
            </Badge>
          </div>
        </CardHeader>
        <CardContent className="space-y-4">
          <section
            role="region"
            aria-label={vm.brokerageTrustSnapshot.regionLabel}
            className={cn("rounded-lg border bg-secondary/15 px-4 py-3", cashFlowBorderClass[vm.brokerageTrustSnapshot.statusTone])}
          >
            <div className="flex flex-col gap-3 lg:flex-row lg:items-start lg:justify-between">
              <div className="min-w-0">
                <div className="eyebrow-label">Sync trust</div>
                <div className="mt-2 flex flex-wrap items-center gap-2">
                  <h3 className="text-base font-semibold text-foreground">{vm.brokerageTrustSnapshot.title}</h3>
                  <SeverityBadge
                    status={toSeverity(vm.brokerageTrustSnapshot.statusTone)}
                    label={vm.brokerageTrustSnapshot.statusLabel}
                  />
                </div>
                <p className="mt-2 max-w-4xl text-sm leading-6 text-muted-foreground">
                  {vm.brokerageTrustSnapshot.summary}
                </p>
              </div>
              <div className="lg:justify-end">
                <TrustStrip items={toTrustStripItems(vm.brokerageTrustSnapshot.chips, vm.brokerageTrustSnapshot.statusTone)} />
              </div>
            </div>
            <DetailFields fields={vm.brokerageTrustSnapshot.fields} columns="auto" className="mt-3" />
          </section>

          <BrokerDiscovery />

          <BrokerageLinkFlow onSynced={handleBrokerageSynced} />

          {brokerageFundScope?.note ? (
            <p
              role="status"
              aria-label="Brokerage fund scope"
              data-narrowing={brokerageFundScope.accounts.status}
              className="text-xs text-muted-foreground"
            >
              {brokerageFundScope.note}
            </p>
          ) : null}

          <div
            className="flex flex-wrap items-center gap-2"
            role="group"
            aria-label={vm.brokerageAccountFilterLabel}
            onKeyDown={handleBrokerageAccountFilterKeyDown}
          >
            {vm.brokerageAccountOptions.map((option) => (
              <Button
                key={option.key}
                ref={(node) => {
                  brokerageAccountButtonRefs.current[option.key] = node;
                }}
                type="button"
                size="sm"
                variant={option.isSelected ? "secondary" : "outline"}
                aria-pressed={option.isSelected}
                aria-label={option.ariaLabel}
                tabIndex={option.tabIndex}
                onClick={() => { setBrokerageInspector("account"); vm.selectBrokerageAccount(option.key); }}
              >
                {option.label}
              </Button>
            ))}
          </div>

          {brokerageAccount && brokerageInspector === "account" ? <>
            <BrokerageSyncNow key={brokerageAccount.fundAccountId} fundAccountId={brokerageAccount.fundAccountId}
              accountLabel={brokerageAccount.displayName} environment={brokerageAccount.environment} onSynced={handleBrokerageSynced} />
            <BrokerageAccountReview account={brokerageAccount} />
          </> : null}

          {requestedBrokerageAccount && requestedBrokerageAccount !== "all" && scopedBrokeragePortfolio
            && !scopedBrokeragePortfolio.accounts.some((account) => account.fundAccountId === requestedBrokerageAccount) ? (
              <p role="status" className="text-sm text-muted-foreground">The linked account is unavailable in the current brokerage snapshot.</p>
            ) : null}

          {vm.brokerageWarningRows.length > 0 ? (
            <div
              role="status"
              aria-label={vm.brokerageWarningCountLabel}
              className="rounded-lg border border-warning/30 bg-warning/10 px-4 py-3 text-sm text-warning"
            >
              <div className="font-semibold text-warning">{vm.brokerageWarningCountLabel}</div>
              <ul className="mt-2 grid gap-2">
                {vm.brokerageWarningRows.map((warning) => (
                  <li key={warning.id} aria-label={warning.ariaLabel} className="grid gap-1 sm:grid-cols-[10rem_1fr]">
                    <span className="font-medium text-warning">{warning.label}</span>
                    <span className="text-warning/90">{warning.detail}</span>
                  </li>
                ))}
              </ul>
            </div>
          ) : null}

          <div className="grid gap-4 xl:grid-cols-[minmax(0,1fr)_minmax(18rem,22rem)]">
            <div className="min-w-0 space-y-4">
              <TableWorkbench workbenchId="portfolio-brokerage-accounts" sourceKey={location.search}
                columns={brokerageAccountColumns.map(column => ({ ...column, exportValue: (row: PortfolioBrokerageAccountRow) => ({
                  account: row.label, health: row.health, equity: row.equity, cash: row.cash,
                  "buying-power": row.buyingPower, synced: row.syncedAt, warnings: row.warningCount
                } as Record<string, string>)[column.id] }))}
                rows={vm.brokerageAccountRows} getRowId={row => row.id}
                getSearchText={row => `${row.label} ${row.kind} ${row.health}`}
                completePopulation sourceDescription={brokerageFundScope?.accounts.status === "applied"
                  ? "Authorized brokerage household accounts under the scope's fund or entity; values retain source denomination."
                  : "Complete authorized brokerage household account snapshot; values retain source denomination."}
                getRowAriaLabel={row => row.ariaLabel} getRowSelectAriaLabel={row => `${row.selectAriaLabel}. ${row.ariaLabel}`}
                getRowAriaControls={() => "portfolio-brokerage-active-detail"}
                getRowAriaExpanded={row => brokerageInspector === "account" && row.expanded}
                getRowClassName={row => row.rowClassName}
                onRowSelect={row => { setBrokerageInspector("account"); vm.selectBrokerageAccount(row.id); }}
                selectedRowId={brokerageInspector === "account" && vm.selectedBrokerageAccount.id !== "all" ? vm.selectedBrokerageAccount.id : null}
                emptyText={vm.brokerageAccountEmptyText} ariaLabel={vm.brokerageAccountsTableLabel}
                caption="Select an account to filter positions and update the shared brokerage inspector." />
              {vm.hasBrokeragePositions ? <div {...positionSourceAttributes(describeBrokerageHouseholdSource(vm.brokerageProviderLabel))}><TableWorkbench workbenchId="portfolio-brokerage-positions"
                sourceKey={`${location.search}:${vm.selectedBrokerageAccountKey}`}
                columns={brokeragePositionColumns.map(column => ({ ...column, exportValue: (row: PortfolioBrokeragePositionRow) => ({
                  "mark-readiness": `${row.markFreshness.label}; ${row.markFreshness.observedOn}; ${row.markFreshness.age}`,
                  account: row.accountLabel, symbol: row.symbol, quantity: row.quantity, average: row.averagePrice,
                  mark: row.markPrice, "market-value": row.marketValue, "unrealized-pnl": row.unrealizedPnl, coverage: row.securityCoverage
                } as Record<string, string>)[column.id] })).sort((left, right) => Number(right.id === "symbol") - Number(left.id === "symbol"))}
                rows={vm.brokeragePositionRows} getRowId={row => row.id}
                getSearchText={row => `${row.symbol} ${row.accountLabel} ${row.assetClass}`}
                completePopulation sourceDescription={brokerageFundScope?.accounts.status === "applied"
                  ? "Authorized household positions in accounts under the scope's fund or entity, matching the selected account; values retain source denomination."
                  : "All authorized household positions matching the selected account; values retain source denomination."}
                exportContext={{ "Account filter": vm.selectedBrokerageAccount.title }}
                getRowAriaLabel={row => row.ariaLabel} getRowSelectAriaLabel={row => `${row.selectAriaLabel}. ${row.ariaLabel}`}
                getRowAriaControls={() => "portfolio-brokerage-active-detail"}
                getRowAriaExpanded={row => brokerageInspector === "position" && row.expanded}
                getRowClassName={row => row.rowClassName}
                onRowSelect={row => { setBrokerageInspector("position"); vm.selectBrokeragePosition(row.id); }}
                selectedRowId={brokerageInspector === "position" ? vm.selectedBrokeragePositionId : null}
                emptyText={vm.brokerageEmptyText} ariaLabel={vm.brokeragePositionsTableLabel}
                caption="Select a position to update the shared brokerage inspector." /></div> :
                <div role="status" className="text-sm text-muted-foreground">{vm.brokerageEmptyText}
                  {vm.brokerageSetupAction ? <><Button asChild variant="outline" size="sm"><Link to={vm.brokerageSetupAction.href} aria-label={vm.brokerageSetupAction.ariaLabel}>{vm.brokerageSetupAction.label}</Link></Button><p className="mt-2 text-xs">{vm.brokerageSetupAction.detail}</p></> : null}
                </div>}
            </div>
            <DetailPane
              id="portfolio-brokerage-active-detail"
              objectType={brokerageInspector === "position" ? "Brokerage position" : "Brokerage account"}
              title={brokerageInspector === "position" ? vm.selectedBrokeragePosition?.title : vm.selectedBrokerageAccount.title}
              ariaLabel={brokerageInspector === "position" ? vm.selectedBrokeragePosition?.ariaLabel ?? "Brokerage position detail" : vm.selectedBrokerageAccount.ariaLabel}
              subtitle={brokerageInspector === "position" ? vm.selectedBrokeragePosition?.subtitle : vm.selectedBrokerageAccount.subtitle}
              identity={brokerageRecord ? <RecordIdentitySpine record={brokerageRecord} context={brokerageRecordContext} /> : null}
              summary={brokerageInspector === "position" ? vm.selectedBrokeragePosition?.statusDetail : vm.selectedBrokerageAccount.statusDetail}
              fields={brokerageInspector === "position" ? vm.selectedBrokeragePosition ? [
                ...vm.selectedBrokeragePosition.fields,
                ...vm.selectedBrokeragePosition.technicalFields.map(field => ({ ...field, technical: true }))
              ] : [] : vm.selectedBrokerageAccount.fields}
              shownInRow={brokerageInspector === "position" ? ["Mark readiness", "Account", "Quantity", "Market value", "Unrealized P&L"] : []}
              status={brokerageInspector === "position" ? vm.selectedBrokeragePosition ? { label: vm.selectedBrokeragePosition.statusBadgeLabel, tone: vm.selectedBrokeragePosition.statusBadgeVariant } : null
                : { label: vm.selectedBrokerageAccount.statusBadgeLabel, tone: vm.selectedBrokerageAccount.statusBadgeVariant }}
              empty={positionProvider && !activeLinkedSnapshot ? {
                title: "Loading position", text: "Loading the selected brokerage position."
              } : {
                title: "No brokerage position selected",
                text: requestedBrokeragePositionId ? "The linked brokerage position is unavailable in the current account scope." : vm.brokerageEmptyText
              }}
              actions={brokerageInspector === "position" && vm.selectedBrokeragePosition?.bondSecurityId ? (
                <div className="flex flex-wrap gap-2" aria-label="Selected bond workflows">
                  <Button asChild size="sm" variant="outline">
                    <Link to={bondWorkflowRoute(vm.selectedBrokeragePosition.bondSecurityId, "analytics")}>Bond analytics</Link>
                  </Button>
                  <Button asChild size="sm" variant="outline">
                    <Link to={bondWorkflowRoute(vm.selectedBrokeragePosition.bondSecurityId, "migration")}>Convention migration</Link>
                  </Button>
                </div>
              ) : null}
            />
          </div>
        </CardContent>
      </Card>
      ) : null}

        {showOverview && !retainedSource ? (
        <WorkspaceWorkbenchShell label="Portfolio holdings workbench" switchInspector inspectorRole="region" inspectorLabel="Holding inspection" inspector={(
          <DetailPane
            id={vm.positionDetailId}
            ariaLabel={vm.selectedPosition?.ariaLabel ?? "Portfolio holding detail"}
            objectType="Holding"
            title={vm.selectedPosition?.title}
            status={vm.selectedPosition?.statusLabel
              ? { label: vm.selectedPosition.statusLabel, tone: vm.selectedPosition.statusTone }
              : null}
            subtitle={vm.selectedPosition?.subtitle}
            identity={holding ? <RecordIdentitySpine record={holding.record} context={holdingContext} /> : null}
            summary={vm.selectedPosition?.statusDetail}
            fields={vm.selectedPosition?.fields}
            // The holdings table always shows these two; its other columns can be hidden.
            shownInRow={["Side", "Mark readiness"]}
            empty={{ title: vm.positionDetailEmptyTitle, text: requestedPositionRef ? "The linked holding is unavailable in the current portfolio." : vm.positionEmptyText }}
            className={vm.selectedPosition ? cashFlowBorderClass[vm.selectedPosition.statusTone] : undefined}
            notice={selectedPositionOutsideResults ? (
              <div className="space-y-2">
                <p role="status" className="text-sm text-muted-foreground">Selected holding is outside the current results.</p>
                <Button type="button" size="sm" variant="outline" onClick={positionsTable.clearFilters}>Clear filters</Button>
              </div>
            ) : null}
            actions={vm.selectedPosition ? (
              <>
              {vm.selectedPosition.securityId ? <Button asChild size="sm" variant="outline"><Link to={holdingContext ? appendRecordWorkspaceContext(instrumentDossierRoute(vm.selectedPosition.securityId, location.search), holdingContext) ?? instrumentDossierRoute(vm.selectedPosition.securityId, location.search) : instrumentDossierRoute(vm.selectedPosition.securityId, location.search)}>Open instrument dossier</Link></Button> : null}
              <Button asChild size="sm" variant="outline">
                <Link
                  to={holdingAssetHref ?? WORKSTATION_ROUTE_CATALOG.portfolioAssetDetail}
                  aria-label={`Open asset detail for ${vm.selectedPosition.title}`}
                >
                  Open asset detail
                </Link>
              </Button>
              <details className="text-sm">
                <summary className="cursor-pointer font-medium text-foreground">Fixed-income actions</summary>
                <p className="mt-2 text-xs text-muted-foreground">Resolve this holding in Security Master to open its bond workflow. If multiple instruments match, select the correct record first.</p>
                <div className="mt-2 flex flex-wrap gap-2">
                  <Button asChild size="sm" variant="outline">
                    <Link to={holdingBondWorkflowRoute(vm.selectedPosition.title, "analytics")} aria-label={`Open bond analytics for ${vm.selectedPosition.title}`}>Bond analytics</Link>
                  </Button>
                  <Button asChild size="sm" variant="outline">
                    <Link to={holdingBondWorkflowRoute(vm.selectedPosition.title, "migration")} aria-label={`Open convention migration for ${vm.selectedPosition.title}`}>Convention migration</Link>
                  </Button>
                </div>
              </details>
              </>
            ) : null}
          />
        )}>

          <Card className="panel-surface min-w-0 overflow-x-auto">
            <CardHeader className="px-3 py-2">
              <div className="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
                <div>
                  <CardTitle className="flex items-center gap-2">
                    <Wallet className="h-5 w-5 text-primary" />
                    Open positions
                  </CardTitle>
                  <CardDescription className="mt-2">
                    Select a holding to inspect its mark readiness and evidence.
                  </CardDescription>
                </div>
                <div className="flex items-center gap-1">
                  {vm.hasPositions ? (
                    <InfoNote label="How the bars under each amount are scaled">
                      Each bar shows an amount against the largest in its column, across all loaded positions in the same currency. P&L bars run left for losses and right for gains. Amounts are compared as displayed, with no currency conversion.
                    </InfoNote>
                  ) : null}
                  <Badge variant="outline" aria-label={vm.positionCountLabel}>
                    {vm.positionCountLabel}
                  </Badge>
                </div>
              </div>
            </CardHeader>
            <CardContent className="px-3 py-2">
              <InvestmentReview key={JSON.stringify([linkedAccount, portfolio?.fundAccountId, fundScope?.entityId, vm.selectedRun?.id])} account={linkedAccount ?? portfolio?.fundAccountId} />
              {vm.hasPositionPopulation ? <PortfolioPositionsToolbar
                state={positionsTable.state}
                sides={positionSideOptions}
                resultCount={visiblePositionRows.length}
                loadedCount={vm.positionRows.length}
                onSearch={positionsTable.setSearch}
                onSearchBlur={positionsTable.flushSearch}
                onSide={positionsTable.setSide}
                onReadiness={positionsTable.setReadiness}
                onReset={positionsTable.resetControls}
                shareError={positionsTable.shareError}
              /> : null}
              {vm.hasPositions ? (
                <div data-holdings-table data-holdings-loaded-count={vm.positionRows.length} {...positionSourceAttributes(positionSourceDescriptor)}
                  data-holdings-total={vm.holdingsTotal.exposureAmount ?? ""} data-holdings-total-currency={vm.holdingsTotal.currency ?? ""}>
                <TableWorkbench
                  workbenchId="portfolio-positions"
                  sourceKey={location.search}
                  columns={positionWorkbenchColumns}
                  rows={visiblePositionRows}
                  filterState={{ side: positionsTable.state.side ?? "", readiness: positionsTable.state.readiness, search: positionsTable.state.search }}
                  onRestoreView={view => positionsTable.restoreControls({ search: view.filters?.search ?? "",
                    side: view.filters?.side || null, readiness: view.filters?.readiness,
                    sort: view.sortColumnId ? { columnId: view.sortColumnId, direction: view.sortDirection } : null })}
                  completePopulation
                  sourceDescription="All filtered holdings from the Portfolio workspace snapshot; original source denomination and precision are retained."
                  sort={positionsTable.state.sort}
                  onToggleSort={positionsTable.toggleSort}
                  hiddenColumnIds={positionsTable.state.hiddenColumns}
                  onHiddenColumnIdsChange={positionsTable.setHiddenColumns}
                  getRowId={(row) => row.id}
                  getRowAriaLabel={(row) => row.ariaLabel}
                  getRowSelectAriaLabel={(row) => row.selectAriaLabel}
                  getRowAriaControls={(row) => row.detailPanelId}
                  getRowAriaExpanded={(row) => row.expanded}
                  onRowSelect={(row) => vm.selectPosition(row.id)}
                  selectedRowId={vm.selectedPosition?.id ?? null}
                  emptyText="No positions match these controls."
                  ariaLabel={vm.positionListLabel}
                  caption="Select a position row to update the holding detail panel."
                />
                <p className="mt-2 flex items-baseline justify-end gap-2 text-xs text-muted-foreground" aria-label="Holdings total">
                  <span>Total exposure, all {pluralizeCount(vm.positionRows.length, "holding")}</span>
                  <span className="font-mono text-sm font-semibold text-foreground" title={vm.holdingsTotal.reason ?? "Same figure as the Total exposure headline."}>{vm.holdingsTotal.exposure}</span>
                  {vm.holdingsTotal.reason ? <span className="sr-only">{vm.holdingsTotal.reason}</span> : null}
                </p>
                </div>
              ) : (
                <div role="status" className="rounded-sm border border-border/70 bg-background/40">
                  <EmptyState
                    icon="table"
                    title={vm.hasPositionPopulation ? "No open holdings" : "Holdings unavailable"}
                    detail={vm.positionEmptyText}
                    action={vm.positionEmptyAction?.label}
                    onAction={
                      vm.positionEmptyAction
                        ? () => navigate({ pathname: vm.positionEmptyAction!.route, search: location.search })
                        : undefined
                    }
                    compact
                  />
                </div>
              )}
              <div className="mt-2 flex flex-wrap items-center gap-2">
                <PortfolioChip label="Execution source" value={vm.positionSourceLabel} />
                <PortfolioChip label={vm.runEvidenceChip.label} value={vm.runEvidenceChip.value} />
              </div>
            </CardContent>
          </Card>

        </WorkspaceWorkbenchShell>
        ) : null}

      {showOverview && !retainedSource ? <PortfolioRiskStudies /> : null}
      {showOverview && !retainedSource ? <PortfolioWatchConditionsPanel /> : null}
      {showOverview && !retainedSource ? <PortfolioClassificationsPanel /> : null}
      {showOverview && !retainedSource ? <PortfolioRebalancePlanPanel /> : null}
      {showOverview && !retainedSource ? <PortfolioWholeUnitsPanel /> : null}

      {showOverview && !retainedSource ? <AccountBalanceHistoryChart accountId={new URLSearchParams(location.search).get("fundAccountId") ?? new URLSearchParams(location.search).get("accountId")} /> : null}

      {showOverview && !retainedSource ? readinessHandoff : null}

      {(showOverview && retainedSource) || showAttribution ? (
      <FinancialRecordExplorerShell
        explorerLabel="Financial Record Explorer"
        title="Portfolio Explorer"
        titleId="portfolio-financial-record-explorer-title"
        description="Retained run records and their proof links. These records use the selected run source and do not replace live holdings."
        scopeItems={[{ id: "retained-source", label: "Source", value: retainedSourceLabel }]}
        savedViews={[]}
        summaryItems={[]}
        appliedFilters={[]}
        actions={[]}
        explorer={portfolioExplorerPresentation}
        formatRunLabel={formatRetainedRunLabel}
        onSaveView={savePortfolioExplorerView}
      >

        {showAttribution ? (
        <Card className="panel-surface">
          <CardHeader>
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div>
                <CardTitle className="flex items-center gap-2 text-base">
                  <LineChart className="h-4 w-4 text-primary" />
                  Run-linked equity
                </CardTitle>
                <CardDescription>
                  Strategy runs contributing to portfolio equity state. Promote runs to paper to connect execution evidence.
                </CardDescription>
              </div>
              <div className="flex flex-wrap items-center justify-end gap-2">
                <PortfolioChip label="Runs" value={vm.runCountLabel} />
                {vm.selectedRun && <Link className="underline" to={investigationPath(vm.selectedRun.id, new URLSearchParams([...new URLSearchParams(location.search), ["origin", "portfolio"]]))}>Investigate result · {vm.selectedRun.title}</Link>}
                <PortfolioChip label={vm.selectedRunChip.label} value={vm.selectedRunChip.value} />
              </div>
            </div>
          </CardHeader>
          <CardContent>
            {vm.hasRuns ? (
              <div className="space-y-4">
                <section
                  aria-label={vm.runComparisonSummary.ariaLabel}
                  className={cn("rounded-lg border bg-secondary/15 p-4", cashFlowBorderClass[vm.runComparisonSummary.statusTone])}
                >
                  <div className="flex flex-wrap items-start justify-between gap-3">
                    <div className="min-w-0">
                      <div className={eyebrowClassName(vm.runComparisonSummary.title)}>{vm.runComparisonSummary.title}</div>
                      <p className="mt-2 text-sm leading-6 text-muted-foreground">{vm.runComparisonSummary.description}</p>
                    </div>
                    <Badge variant={vm.runComparisonSummary.statusTone === "default" ? "outline" : vm.runComparisonSummary.statusTone}>
                      {vm.runComparisonSummary.cards.length} signals
                    </Badge>
                  </div>
                  <div className="mt-3 grid gap-3 sm:grid-cols-2 xl:grid-cols-5">
                    {vm.runComparisonSummary.cards.map((card) => (
                      <div key={card.id} className="rounded-md border border-border/60 bg-background/45 px-3 py-3">
                        <div className={eyebrowClassName(card.label)}>{card.label}</div>
                        <div className={cn("mt-2 font-mono text-sm font-semibold", detailFieldToneClass[card.tone])}>{card.value}</div>
                        <p className="mt-2 text-xs leading-5 text-muted-foreground">{card.detail}</p>
                      </div>
                    ))}
                  </div>
                  {selectedCurve && vm.selectedRun && observedExposure?.availability === "Complete"
                    && observedExposure.exactValue && observedExposure.currency && observedExposure.observedAtUtc ? (
                    <FigureDifferenceNote
                      left={{ label: "Portfolio headline value", value: observedExposure.exactValue,
                        measure: "Total exposure", basis: observedExposure.basis ?? "", scope: headlineProvenance.scope,
                        currency: observedExposure.currency, asOf: observedExposure.observedAtUtc }}
                      right={{ label: `${vm.selectedRun.title} final equity`, value: String(selectedCurve.finalEquity),
                        measure: "Final equity", basis: "Retained strategy run equity", scope: vm.selectedRun.title, currency: "",
                        asOf: selectedCurve.points.at(-1)?.date ?? "" }} />
                  ) : null}
                </section>
                <section
                  aria-label={vm.runDrillInSummary.ariaLabel}
                  className={cn("rounded-lg border bg-secondary/15 p-4", cashFlowBorderClass[vm.runDrillInSummary.statusTone])}
                >
                  <div className="flex flex-wrap items-start justify-between gap-3">
                    <div className="min-w-0">
                      <div className={eyebrowClassName(vm.runDrillInSummary.title)}>{vm.runDrillInSummary.title}</div>
                      <p role="status" className="mt-2 text-sm leading-6 text-muted-foreground">{vm.runDrillInSummary.description}</p>
                      <CashForecastGuide current="run" />
                    </div>
                    <Button
                      size="sm"
                      variant="outline"
                      onClick={() => void loadSelectedRunDrillIn()}
                      disabled={!vm.selectedRun || vm.runDrillInSummary.actionLabel === "Loading drill-ins..."}
                      disabledReason={!vm.selectedRun ? "Select a run before loading drill-in evidence." : undefined}
                      busy={vm.runDrillInSummary.actionLabel === "Loading drill-ins..."}
                      busyLabel={vm.runDrillInSummary.actionLabel}
                      aria-label={vm.runDrillInSummary.actionAriaLabel}
                    >
                      {vm.runDrillInSummary.actionLabel}
                    </Button>
                  </div>
                  <div className="mt-3 grid gap-3 sm:grid-cols-2 xl:grid-cols-4">
                    {vm.runDrillInSummary.cards.map((card) => (
                      <div key={card.id} className="rounded-md border border-border/60 bg-background/45 px-3 py-3">
                        <div className={eyebrowClassName(card.label)}>{card.label}</div>
                        <div className={cn("mt-2 font-mono text-sm font-semibold", detailFieldToneClass[card.tone])}>{card.value}</div>
                        <p className="mt-2 text-xs leading-5 text-muted-foreground">{card.detail}</p>
                      </div>
                    ))}
                  </div>
                  {selectedCurve && selectedCurve.points.length >= 2 ? (
                    <div className="mt-3">
                      <PortfolioDrillInChart
                        profile={selectedCurve}
                        runTitle={vm.selectedRun?.title ?? "selected run"}
                      />
                    </div>
                  ) : null}
                  {vm.runDrillInSummary.bridgeRows.length > 0 ? (
                    <div className="mt-3 grid gap-2 lg:grid-cols-2" aria-label="Selected run realized unrealized bridge">
                      {vm.runDrillInSummary.bridgeRows.map((row) => (
                        <div
                          key={row.id}
                          className="grid gap-2 rounded-md border border-border/60 bg-background/45 px-3 py-2 sm:grid-cols-[minmax(0,0.45fr)_minmax(0,0.25fr)_minmax(0,1fr)]"
                        >
                          <div className={eyebrowClassName(row.label)}>{row.label}</div>
                          <div className={cn("font-mono text-xs font-semibold sm:text-right", detailFieldToneClass[row.tone])}>
                            {row.value}
                          </div>
                          <p className="text-xs leading-5 text-muted-foreground">{row.detail}</p>
                        </div>
                      ))}
                    </div>
                  ) : null}
                  <RunAttributionPeriodComparison runId={vm.selectedRun?.id} />
                  {vm.runDrillInSummary.tradeEvidenceRows.length > 0 ? (
                    <div className="mt-3 overflow-hidden rounded-md border border-border/60 bg-background/45">
                      <div className="border-b border-border/60 px-3 py-2">
                        <div className="eyebrow-label eyebrow-label--sentence">Recent trade evidence</div>
                      </div>
                      <div className="grid divide-y divide-border/60">
                        {vm.runDrillInSummary.tradeEvidenceRows.map((row) => (
                          <div
                            key={row.id}
                            aria-label={row.ariaLabel}
                            className="grid gap-2 px-3 py-2 text-xs sm:grid-cols-[minmax(0,0.5fr)_minmax(0,0.45fr)_minmax(0,0.45fr)_minmax(0,0.45fr)_minmax(0,0.7fr)_minmax(0,0.7fr)]"
                          >
                            <span className="font-semibold text-foreground">{row.symbol}</span>
                            <span className="font-mono text-muted-foreground">{row.quantity}</span>
                            <span className="font-mono text-muted-foreground">{row.price}</span>
                            <span className="font-mono text-muted-foreground">{row.commission}</span>
                            <span className="font-mono text-muted-foreground"><TimeText value={row.filledAt} precision="second" /></span>
                            <span className="break-words font-mono text-muted-foreground">{row.accountId}</span>
                          </div>
                        ))}
                      </div>
                    </div>
                  ) : vm.runDrillInSummary.tradeEvidenceNotice ? (
                    <div className="mt-3 rounded-md border border-border/60 bg-background/45 px-3 py-2" aria-label="Recent trade evidence">
                      <div className="eyebrow-label eyebrow-label--sentence">Recent trade evidence</div>
                      <p className="mt-1 text-xs leading-5 text-muted-foreground">{vm.runDrillInSummary.tradeEvidenceNotice}</p>
                    </div>
                  ) : null}
                </section>
                <div className="grid gap-4 xl:grid-cols-[1.25fr_0.75fr]">
                <TableWorkbench workbenchId="strategy-runs" sourceKey={location.search}
                  columns={runColumns.map(column => ({ ...column, exportValue: (row: PortfolioRunRow) => ({
                    strategy: row.strategyName, mode: row.mode, status: row.status, pnl: row.pnl, return: row.totalReturn, sharpe: row.sharpe, promotion: row.promotionState
                  } as Record<string, string | null | undefined>)[column.id] }))}
                  getSearchText={row => `${row.strategyName} ${row.mode} ${row.engine} ${row.status}`}
                  sourceDescription="Retained strategy runs. Export queries every authorized matching run beyond the current workspace snapshot."
                  onExportAll={(columns, search, sort, signal) => exportTableQuery("strategy-runs", columns, search, sort?.columnId, sort?.direction, signal)}
                  rows={vm.runRows}
                  getRowId={(row) => row.id}
                  getRowAriaLabel={(row) => row.ariaLabel}
                  getRowSelectAriaLabel={(row) => row.selectAriaLabel}
                  getRowAriaControls={(row) => row.detailPanelId}
                  getRowAriaExpanded={(row) => row.expanded}
                  onRowSelect={(row) => vm.selectRun(row.id)}
                  selectedRowId={vm.selectedRun?.id ?? null}
                  emptyText={vm.runEmptyText}
                  ariaLabel={vm.runListLabel}
                  caption="Select a run row to update the run evidence detail panel."
                />
                <DetailPane
                  id={vm.runDetailId}
                  objectType="Strategy run"
                  title={vm.selectedRun?.title}
                  ariaLabel={vm.selectedRun?.ariaLabel ?? "Run evidence detail"}
                  fields={vm.selectedRun?.fields.map(field => field.label === "Run ID" ? { ...field, technical: true } : field) ?? []}
                  shownInRow={["Status"]}
                  status={vm.selectedRun ? { label: vm.selectedRun.statusBadgeLabel, tone: vm.selectedRun.statusBadgeVariant } : null}
                  summary={vm.selectedRun?.statusDetail}
                  actions={vm.selectedRun ? <Button asChild size="sm" variant="outline"><Link to={vm.selectedRun.evidenceAction.href} aria-label={vm.selectedRun.evidenceAction.ariaLabel}><Network className="h-4 w-4" />{vm.selectedRun.evidenceAction.label}</Link></Button> : null}
                  empty={{ title: vm.runDetailEmptyTitle, text: vm.runEmptyText }}
                />
                </div>
              </div>
            ) : (
              <div role="status" className="rounded-sm border border-border/70 bg-background/40">
                <EmptyState icon="chart" title="No linked runs" detail={vm.runEmptyText} compact />
              </div>
            )}
          </CardContent>
        </Card>
        ) : null}
      </FinancialRecordExplorerShell>
      ) : null}

      {showOverview && !retainedSource && vm.cashFlowSummary ? (
        <Card className={cn("panel-surface border", cashFlowBorderClass[vm.cashFlowTone])}>
          <CardHeader>
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div>
                <CardTitle className="flex items-center gap-2 text-base">
                  <BriefcaseBusiness className="h-4 w-4 text-primary" />
                  Cash-flow position
                </CardTitle>
                <CardDescription>{vm.cashFlowSummary}</CardDescription>
              </div>
              {vm.cashVarianceLabel ? <PortfolioChip label="Net variance" value={vm.cashVarianceLabel} /> : null}
            </div>
          </CardHeader>
          {vm.cashVarianceLabel ? (
            <CardContent>
              <div className="rounded-lg border border-border/70 bg-secondary/25 px-4 py-3 text-sm">
                <span className="text-muted-foreground">Net cash variance: </span>
                <span className="font-mono font-semibold text-foreground">{vm.cashVarianceLabel}</span>
              </div>
            </CardContent>
          ) : null}
        </Card>
      ) : null}
    </div>
    </KpiProvider>
  );
}

function PortfolioChip({ label, value }: { label: string; value: string }) {
  return (
    <span className="toolbar-chip">
      <span className="text-muted-foreground">{label}</span>
      <span className="font-mono text-foreground">{value}</span>
    </span>
  );
}

const formatRunAmount = (value: number) => formatNumber(value, { maximumFractionDigits: 0 });
const drillInSignedPercent = (value: number) => `${value >= 0 ? "+" : ""}${formatPercent(value, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;

function PortfolioDrillInChart({ profile, runTitle }: { profile: EquityCurveSummary; runTitle: string }) {
  const { points, runId } = profile;
  const { sharpe, sharpeMethodology } = retainedSharpe(profile.sharpeRatio, profile.sharpeMethodology);
  const equity = points.map((point) => point.totalEquity);
  const drawdown = points.map((point) => -Math.abs(point.drawdownFromPeakPercent * 100));
  const labels = points.map((point) => point.date);
  const proof = { href: workstationRunEquityCurveEndpoint(runId), label: "Open retained run equity series" };
  const evidence: ChartEvidence[] = points.map((point, index) => ({
    id: `${runId}:${point.date}:${index}`,
    label: runTitle,
    asOf: point.date,
    values: [
      { series: "Total equity", value: point.totalEquity, unit: "Run currency units (currency unreported)", basis: "Total equity from the retained run snapshot." },
      { series: "Drawdown", value: drawdown[index], unit: "%", basis: "Equity less the running peak, divided by that peak × 100. The service uses zero when the peak is nonpositive." }
    ],
    proof
  }));

  const accessibleData = useMemo(
    () => ({
      caption: `Equity and drawdown by date for ${runTitle}`,
      columns: ["Date", "Equity", "Drawdown"],
      rows: points.map((point) => [
        point.date,
        formatRunAmount(point.totalEquity),
        // `|| 0` keeps a zero drawdown from rendering as "-0.00%".
        formatPercent(-Math.abs(point.drawdownFromPeakPercent * 100) || 0, {
          minimumFractionDigits: 2,
          maximumFractionDigits: 2
        })
      ])
    }),
    [points, runTitle]
  );

  const maxDrawdownLabel = formatRatioAsPercent(-Math.abs(profile.maxDrawdownPercent), {
    minimumFractionDigits: 2,
    maximumFractionDigits: 2
  });

  return (
    <div className="space-y-3">
      <ChartEvidenceView label="Run equity and drawdown" evidence={evidence} initialIndex={points.length - 1}>
        {(inspection) => (
          <ChartCard
            title="Run equity and drawdown"
            subtitle={`Retained equity curve and drawdown for ${runTitle}. Run currency is unavailable.${sharpeMethodology ? ` Sharpe method · ${sharpeMethodology}.` : ""}`}
            readout={[
              { label: "Final equity", value: <AmountPassportTrigger selection={{
                label: "Final run equity", displayValue: formatRunAmount(profile.finalEquity),
                asOf: points.at(-1)?.date, unit: "currency", origin: "calculated", zero: profile.finalEquity === 0,
                unavailableReason: "The equity series supplies the total but does not retain a denomination or an amount address."
              }}>{formatRunAmount(profile.finalEquity)}</AmountPassportTrigger> },
              {
                label: "Max drawdown",
                value: maxDrawdownLabel,
                color: "var(--chart-drawdown, #B54B42)"
              },
              { label: "Sharpe", value: sharpe }
            ]}
            height={280}
            style={{ flexShrink: 0 }}
          >
            <EquityCurve
              ariaLabel={`Equity and drawdown curve for ${runTitle}`}
              ariaDescription={
                points.length > 0
                  ? `${points.length} points from ${points[0].date} to ${points[points.length - 1].date}. Final equity ${formatRunAmount(
                      profile.finalEquity
                    )}, maximum drawdown ${maxDrawdownLabel}.`
                  : undefined
              }
              accessibleData={accessibleData}
              series={[{ label: "Equity", color: "var(--chart-equity, #2E7655)", points: equity }]}
              drawdown={drawdown}
              labels={labels}
              valueFmt={formatRunAmount}
              crosshairIndex={inspection.activeIndex}
              inspection={inspection}
            />
          </ChartCard>
        )}
      </ChartEvidenceView>
      <PortfolioDrillInReturnDistribution profile={profile} runTitle={runTitle} />
    </div>
  );
}

function PortfolioDrillInReturnDistribution({ profile, runTitle }: { profile: EquityCurveSummary; runTitle: string }) {
  const { points, runId } = profile;
  if (points.length < 2) return null;
  const returns = points.map((point) => point.dailyReturn * 100);
  const mean = returns.reduce((sum, value) => sum + value, 0) / returns.length;
  const best = Math.max(...returns);
  const worst = Math.min(...returns);
  const positiveShare = (returns.filter((value) => value > 0).length / returns.length) * 100;
  const bins = buildHistogramBins(returns);
  const asOf = `${points[0].date} to ${points[points.length - 1].date}`;
  const proof = { href: workstationRunEquityCurveEndpoint(runId), label: "Open retained daily returns" };
  const evidence: ChartEvidence[] = bins.map((bin, index) => ({
    id: `${runId}:return-bin-${index}`,
    label: `Daily return bucket ${index + 1}`,
    asOf,
    values: [{ series: "Daily return frequency", value: bin.count, unit: "Days", basis: `Count of daily returns from ${bin.x0}% to ${bin.x1}%. The ${index === bins.length - 1 ? "last bucket includes both edges" : "lower edge is included and the upper edge is excluded"}.` }],
    proof
  }));
  evidence.push({
    id: `${runId}:mean-return`, label: "Mean daily return marker", asOf,
    values: [{ series: "Mean daily return", value: mean, unit: "%", basis: "Arithmetic mean of daily returns from the retained run snapshots." }],
    proof
  });

  const positiveShareLabel = formatPercent(positiveShare, { maximumFractionDigits: 0 });

  return (
    <ChartEvidenceView label="Daily return distribution" evidence={evidence} initialIndex={bins.length}>
      {(inspection) => (
        <ChartCard
          title="Daily return distribution"
          subtitle={`Shape of the ${runTitle} daily returns behind the equity curve above.`}
          readout={[
            {
              label: "Mean / day",
              value: drillInSignedPercent(mean),
              color: mean >= 0 ? "var(--chart-equity, #2E7655)" : "var(--chart-drawdown, #B54B42)"
            },
            { label: "Best day", value: drillInSignedPercent(best), color: "var(--chart-equity, #2E7655)" },
            { label: "Worst day", value: drillInSignedPercent(worst), color: "var(--chart-drawdown, #B54B42)" },
            { label: "Positive days", value: positiveShareLabel }
          ]}
          height={220}
          style={{ flexShrink: 0 }}
        >
          <Histogram
            ariaLabel={`Daily return distribution for ${runTitle}`}
            ariaDescription={`${returns.length} daily returns. Mean ${drillInSignedPercent(mean)}, best ${drillInSignedPercent(
              best
            )}, worst ${drillInSignedPercent(worst)}, ${positiveShareLabel} positive days.`}
            accessibleData={{
              columns: ["Return from", "Up to", "Days"],
              rows: bins.map((bin) => [drillInSignedPercent(bin.x0), drillInSignedPercent(bin.x1), bin.count])
            }}
            bins={bins}
            mean={mean}
            inspection={inspection}
            signed
            showMean
            valueFmt={(value) => formatPercent(value, { minimumFractionDigits: 1, maximumFractionDigits: 1 })}
          />
        </ChartCard>
      )}
    </ChartEvidenceView>
  );
}

function PortfolioWorkflowTaskActionIcon({ actionId }: { actionId: PortfolioWorkflowTaskAction["id"] }) {
  const Icon =
    actionId === "provider-setup"
      ? Settings
      : actionId === "brokerage-sync"
        ? BriefcaseBusiness
      : actionId === "trading-readiness"
        ? ShieldCheck
        : actionId === "evidence"
          ? FileCheck2
          : Wallet;

  return <Icon className="h-4 w-4" aria-hidden="true" />;
}

function workflowStatusVariant(statusTone: "default" | "success" | "warning" | "danger") {
  return statusTone === "default" ? "outline" : statusTone;
}

type PortfolioTone = "default" | "success" | "warning" | "danger";

/** Map a read-model status tone to a {@link TrustStrip} state token. */
function trustStateFromTone(tone: PortfolioTone): TrustStripItem["state"] {
  switch (tone) {
    case "success":
      return "ready";
    case "warning":
      return "review";
    case "danger":
      return "blocked";
    default:
      return "muted";
  }
}

/** Render the brokerage sync-snapshot chip band as a Concrete {@link TrustStrip}. Each chip
 * inherits the snapshot's overall tone, except the "Issues" chip which reads healthy only when
 * its value shows zero issues. */
function toTrustStripItems(
  chips: { label: string; value: string }[],
  statusTone: PortfolioTone
): TrustStripItem[] {
  return chips.map((chip) => {
    const isIssueChip = /issue/i.test(chip.label);
    const hasIssues = isIssueChip && !/^0\b/.test(chip.value.trim());
    return {
      label: chip.label,
      value: chip.value,
      state: isIssueChip
        ? hasIssues
          ? "review"
          : "ready"
        : trustStateFromTone(statusTone)
    };
  });
}
