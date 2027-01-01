import { memo, useMemo } from "react";
import { DesignSystemStatus } from "@/design-system/status";
import { Link, useSearchParams } from "react-router-dom";
import {
  AlertCircle,
  ArrowDown,
  ArrowRight,
  ArrowUp,
  BellPlus,
  CheckCircle2,
  ListPlus,
  LineChart,
  Pause,
  RefreshCw,
  RotateCcw,
  Search,
  Send,
  Ticket,
  TrendingUp,
  X
} from "lucide-react";
import { marketDataDeskPath } from "@/lib/workspace";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ScreenLayout } from "@/components/ui/screen-layout";
import { FieldSupportText, joinDescribedByIds } from "@/components/ui/field-support";
import { FreshnessChip } from "@/components/ui/freshness-chip";
import { freshnessInputFromLifecycle } from "@/components/ui/freshness-chip.view-model";
import { EmptyState } from "@/components/data/empty-state";
import { HistoricalChartCard } from "@/components/meridian/historical-chart";
import { DepthQuantityIllustration } from "@/screens/depth-quantity-illustration";
import { ChartEvidenceMark, ChartEvidenceView } from "@/components/charts/chart-evidence";
import { DenseDataTable, EntitySummary, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { denseTableVirtualization } from "@/lib/dense-table-virtualization";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { getLiveOrderbook, getLiveQuote, getLiveQuotesSnapshot, getLiveTrades, getSymbols, submitOrder } from "@/lib/api";
import { cn } from "@/lib/utils";
import {
  computeIntradayMetrics,
  LIVE_QUOTES_FRESHNESS_BUDGET_MS,
  useLiveQuotesScreenViewModel,
  type LiveMarketDataCommandId,
  type LiveMarketDataWorkspaceViewModel,
  type LiveQuotesBboPanelViewModel,
  type LiveQuotesApi,
  type LiveQuotesDepthLadderViewModel,
  type LiveQuotesDepthLevelViewModel,
  type LiveQuotesDepthSection,
  type LiveQuotesPanelState,
  type LiveQuotesPriceChartViewModel,
  type LiveQuotesQuoteSection,
  type LiveQuotesRouteBinding,
  type LiveQuotesScreenViewModel,
  type LiveQuotesSessionStatsViewModel,
  type LiveQuotesSparklineViewModel,
  type LiveQuotesTradeRowViewModel,
  type LiveQuotesTradesSection,
  type QuickTradeTicketViewModel
} from "@/screens/live-quotes-screen.view-model";
import { eyebrowClassName, usesTrackedCaps } from "@/design-system/label-case";
import { previewExecutionOrder } from "@/lib/api/execution-workflows.api";
import { useOperatingFundAccountId } from "@/lib/operating-scope/operating-fund-account-context";
import { QuickTicketConsequencePanel, QuickTicketReceiptPanel } from "@/screens/live-quotes-screen.quick-trade-review";

export { computeIntradayMetrics };

type WorkspaceControls = Pick<
  LiveMarketDataWorkspaceViewModel,
  "commands" | "removeSelectedSymbol" | "pinSymbolSet" | "togglePaused" | "loadStarterSet"
>;

// Live data re-renders the screen several times a second. Each card below is memoized on its own
// part of the view model, so a push redraws only the cards whose data changed, and never the
// symbol form, the order ticket, or the historical chart.
export function LiveQuotesScreen({ fundAccountId: fundAccountOverride }: { fundAccountId?: string | null } = {}) {
  const [searchParams, setSearchParams] = useSearchParams();
  const operatingFundAccountId = useOperatingFundAccountId();
  const fundAccountId = fundAccountOverride !== undefined ? fundAccountOverride : operatingFundAccountId;
  const api = useMemo<LiveQuotesApi>(() => ({
    getLiveQuote, getLiveTrades, getLiveOrderbook, getLiveQuotesSnapshot, submitOrder,
    previewOrder: previewExecutionOrder, getWatchlistSymbols: getSymbols,
    fundAccountId
  }), [fundAccountId]);
  const route = useMemo<LiveQuotesRouteBinding>(() => ({
    routeSymbol: searchParams.get("symbol") ?? "",
    routeSymbols: searchParams.get("symbols") ?? undefined,
    setRouteSymbol: (symbol) => setSearchParams(symbol ? { symbol } : {}, { replace: true }),
    setRouteSymbols: (symbols, selectedSymbol) => {
      const next = new URLSearchParams();
      if (selectedSymbol) {
        next.set("symbol", selectedSymbol);
      }
      if (symbols.length > 1) {
        next.set("symbols", symbols.join(","));
      }
      setSearchParams(next, { replace: true });
    }
  }), [searchParams, setSearchParams]);
  const vm = useLiveQuotesScreenViewModel(api, route);
  const { activeSymbol, market: marketVm, panels, quickTrade, workspace: workspaceVm } = vm;
  const { commands, loadStarterSet, pinSymbolSet, removeSelectedSymbol, togglePaused } = workspaceVm;
  const controls = useMemo<WorkspaceControls>(
    () => ({ commands, loadStarterSet, pinSymbolSet, removeSelectedSymbol, togglePaused }),
    [commands, loadStarterSet, pinSymbolSet, removeSelectedSymbol, togglePaused]
  );

  return (
    <ScreenLayout
      title={
        <span className="flex items-center gap-2">
          <LineChart className="h-5 w-5 text-primary" />
          {workspaceVm.title}
        </span>
      }
      description={`${workspaceVm.description} ${vm.updateCadenceLabel}`}
    >
      <Card>
        <CardContent>
          <SymbolLookupForm
            lookup={vm.lookup}
            symbolInput={vm.symbolInput}
            setSymbolInput={vm.setSymbolInput}
            submitLookup={vm.submitLookup}
            activeSymbol={activeSymbol}
            hasSymbolSet={workspaceVm.symbolSet.length > 0}
            controls={controls}
            refreshCommand={vm.refreshCommand}
            refreshMarketData={vm.refreshMarketData}
          />
          <div className="mt-4 flex flex-wrap items-center gap-2 text-xs text-muted-foreground" aria-label="Market status strip">
            {workspaceVm.marketStatusBadges.map((badge) => (
              <Badge key={badge.id} variant={badge.tone === "success" ? "success" : badge.tone === "warning" ? "warning" : badge.tone === "danger" ? "danger" : "outline"} aria-label={badge.ariaLabel}>
                {badge.label}: {badge.value}
              </Badge>
            ))}
            {workspaceVm.hasSymbols ? <span className="font-semibold text-foreground">{workspaceVm.symbolSetLabel}</span> : null}
            {marketVm.venueLabel ? <Badge variant="outline">{marketVm.venueLabel}</Badge> : null}
            {marketVm.stale ? <DesignSystemStatus status="stale">Stale</DesignSystemStatus> : null}
            <FreshnessChip
              {...freshnessInputFromLifecycle(vm.requestStatus.market, LIVE_QUOTES_FRESHNESS_BUDGET_MS, "Market panels")}
              live={vm.marketStreaming}
              showLiveAge
              timestamp={vm.marketUpdatedAt}
              showLabel
            />
            <FreshnessChip
              {...freshnessInputFromLifecycle(vm.requestStatus.snapshot, LIVE_QUOTES_FRESHNESS_BUDGET_MS, "Quote matrix")}
              live={vm.quoteStreamHealthy}
              showLabel
            />
            {activeSymbol ? <span>Selected {activeSymbol}; last update {marketVm.lastUpdateLabel}</span> : null}
          </div>
        </CardContent>
      </Card>

      {!workspaceVm.hasSymbols && !activeSymbol ? (
        // One explanation and one next step for an empty quote list, instead of "No symbols"
        // repeated in the status strip, the matrix description, the panel message and the table.
        <Card>
          <CardContent className="pt-6">
            <EmptyState
              icon="search"
              title="Start a quote list"
              detail="Add symbols to monitor bid and ask prices, spreads and quote age. Select a symbol to inspect its trades, order book or replay."
              action="Add starter symbols"
              onAction={workspaceVm.loadStarterSet}
            />
            <p className="mt-2 text-center text-xs text-muted-foreground">
              Or{" "}
              <Link className="text-primary underline underline-offset-2" to={marketDataDeskPath("watchlist")} aria-label="Import symbols from watchlist">
                import your watchlist
              </Link>
              , or enter a symbol above.
            </p>
          </CardContent>
        </Card>
      ) : (
      <div className="grid gap-4 xl:grid-cols-[minmax(0,1.25fr)_minmax(20rem,0.75fr)]">
        <Card>
          <CardHeader>
            <CardTitle className="text-base">Quote matrix</CardTitle>
            {workspaceVm.selectedSymbolSummary ? <CardDescription>{workspaceVm.selectedSymbolSummary}</CardDescription> : null}
          </CardHeader>
          <CardContent>
            <PanelStateMessage state={workspaceVm.snapshotState} />
            <div className="mt-3">
              <QuoteMatrixGrid
                rows={workspaceVm.matrixRows}
                selectedSymbol={workspaceVm.selectedSymbol}
                selectSymbol={workspaceVm.selectSymbol}
                emptyText={workspaceVm.matrixEmptyText}
                tableLabel={workspaceVm.matrixTableLabel}
              />
            </div>
          </CardContent>
        </Card>
        {activeSymbol ? (
        <SelectedSymbolCard
          detail={workspaceVm.selectedDetail}
          diagnosticsSummary={workspaceVm.diagnostics.summary}
          controls={controls}
        />
        ) : (
        <Card>
          <CardContent className="pt-6">
            <EmptyState
              icon="search"
              title="Select a symbol"
              detail="Select a row in the quote matrix to open its detail, order book, replay and ticket workflows."
              compact
            />
          </CardContent>
        </Card>
        )}
      </div>
      )}

      {activeSymbol ? (
        <>
        <SymbolHistoryCard key={activeSymbol} symbol={activeSymbol} />
        <PriceChartCard
          viewModel={panels.trades.priceChart}
        />
        <div className="grid gap-4 lg:grid-cols-[1fr_1fr]">
          <BestBidOfferCard quote={panels.quote} seedTicket={quickTrade.seedTicket} />
          <QuickTradeCard
            symbol={activeSymbol}
            vm={quickTrade}
          />
          <OrderBookCard depth={panels.depth} seedTicket={quickTrade.seedTicket} />
          <TradeTapeCard trades={panels.trades} />
          <DiagnosticsCard diagnostics={workspaceVm.diagnostics} />
        </div>
        </>
      ) : null}
    </ScreenLayout>
  );
}

interface SymbolLookupFormProps {
  lookup: LiveQuotesScreenViewModel["lookup"];
  symbolInput: string;
  setSymbolInput: (value: string) => void;
  submitLookup: LiveQuotesScreenViewModel["submitLookup"];
  activeSymbol: string | null;
  hasSymbolSet: boolean;
  controls: WorkspaceControls;
  refreshCommand: LiveQuotesScreenViewModel["refreshCommand"];
  refreshMarketData: () => Promise<void>;
}

const SymbolLookupForm = memo(function SymbolLookupForm({
  lookup,
  symbolInput,
  setSymbolInput,
  submitLookup,
  activeSymbol,
  hasSymbolSet,
  controls,
  refreshCommand,
  refreshMarketData
}: SymbolLookupFormProps) {
  return (
    <>
      <form
        onSubmit={submitLookup}
        className="flex flex-col gap-3 sm:flex-row sm:items-center"
        aria-label={lookup.formLabel}
      >
        <label htmlFor={lookup.inputId} className="sr-only">{lookup.inputLabel}</label>
        <Input
          id={lookup.inputId}
          placeholder={lookup.inputPlaceholder}
          value={symbolInput}
          onChange={(event) => setSymbolInput(event.target.value)}
          leadingIcon={<Search className="h-4 w-4" />}
          autoComplete="off"
          spellCheck={false}
          error={lookup.inputInvalid}
          aria-describedby={lookup.statusId}
        />
        <div className="flex items-center gap-2">
          <Button
            type="submit"
            variant="default"
            disabled={lookup.command.disabled}
            disabledReason={lookup.command.disabledReason}
            aria-label={lookup.command.ariaLabel}
          >
            <ListPlus className="h-4 w-4" aria-hidden="true" />
            <span className="ml-1.5">
            {lookup.command.label}
            </span>
          </Button>
          {activeSymbol ? (
            <WorkspaceCommandButton
              id="remove-symbol"
              controls={controls}
              icon={<X className="h-4 w-4" aria-hidden="true" />}
            />
          ) : null}
          {hasSymbolSet ? (
            <WorkspaceCommandButton
              id="pin-set"
              controls={controls}
              icon={<ListPlus className="h-4 w-4" aria-hidden="true" />}
            />
          ) : null}
          <WorkspaceCommandButton
            id="pause-updates"
            controls={controls}
            icon={<Pause className="h-4 w-4" aria-hidden="true" />}
          />
          <WorkspaceCommandButton
            id="reset-layout"
            controls={controls}
            icon={<RotateCcw className="h-4 w-4" aria-hidden="true" />}
          />
          <Button asChild variant="outline" size="sm">
            <Link to={marketDataDeskPath("watchlist")} aria-label="Open symbol watchlist">
              <ListPlus className="h-4 w-4" aria-hidden="true" />
              <span className="ml-1.5">Watchlist</span>
            </Link>
          </Button>
          {activeSymbol ? (
            <Button asChild variant="outline" size="sm">
              <Link
                to={marketDataDeskPath("alerts", { symbol: activeSymbol })}
                aria-label={`Set a price alert for ${activeSymbol}`}
              >
                <BellPlus className="h-4 w-4" aria-hidden="true" />
                <span className="ml-1.5">Set alert</span>
              </Link>
            </Button>
          ) : null}
          {refreshCommand ? (
            <Button
              type="button"
              variant="outline"
              size="sm"
              onClick={() => void refreshMarketData()}
              aria-label={refreshCommand.ariaLabel}
              disabled={refreshCommand.disabled}
              disabledReason={refreshCommand.disabledReason}
              busy={refreshCommand.busy}
              busyLabel="Fetching..."
            >
              <RefreshCw className={`h-4 w-4 ${refreshCommand.busy ? "animate-spin" : ""}`} aria-hidden="true" />
              <span className="ml-1.5">{refreshCommand.label}</span>
            </Button>
          ) : null}
        </div>
      </form>
      <p
        id={lookup.statusId}
        role={lookup.status.role}
        aria-live={lookup.status.role === "status" ? "polite" : undefined}
        className={`mt-2 text-xs ${lookup.status.toneClass}`}
      >
        {lookup.status.message}
      </p>
    </>
  );
});

const SymbolHistoryCard = memo(HistoricalChartCard);

const SelectedSymbolCard = memo(function SelectedSymbolCard({
  detail,
  diagnosticsSummary,
  controls
}: {
  detail: LiveMarketDataWorkspaceViewModel["selectedDetail"];
  diagnosticsSummary: string;
  controls: WorkspaceControls;
}) {
  return (
    <Card>
      <CardHeader>
        <CardTitle className="text-base">Selected symbol detail</CardTitle>
        <CardDescription>{detail.description}</CardDescription>
      </CardHeader>
      <CardContent>
        <EntitySummary
          eyebrow="Selected symbol"
          title={detail.title}
          subtitle={detail.subtitle}
          description={diagnosticsSummary}
          status={<Badge variant={detail.statusTone === "success" ? "success" : detail.statusTone === "warning" ? "warning" : detail.statusTone === "danger" ? "danger" : "outline"}>{detail.statusLabel}</Badge>}
          fields={detail.fields}
          ariaLabel={detail.ariaLabel}
          actions={<WorkspaceDetailActions controls={controls} />}
        />
      </CardContent>
    </Card>
  );
});

const BestBidOfferCard = memo(function BestBidOfferCard({
  quote,
  seedTicket
}: {
  quote: LiveQuotesQuoteSection;
  seedTicket: QuickTradeTicketViewModel["seedTicket"];
}) {
  return (
    <Card>
      <CardHeader>
        <CardTitle className="text-base">Best bid / offer</CardTitle>
        <CardDescription>
          {quote.bboPanels.some((side) => side.price > 0)
            ? "Select an available price to fill the trade ticket."
            : "No quote is available to fill the trade ticket."}
        </CardDescription>
      </CardHeader>
      <CardContent>
        {!quote.quoteState.showData || quote.bboPanels.length === 0 ? (
          <PanelStateMessage state={quote.quoteState} />
        ) : (
          <div className="space-y-3">
            {quote.sessionStats ? <SessionStatsBanner session={quote.sessionStats} /> : null}
            <PanelStateMessage state={quote.quoteState} />
            <div className="grid gap-4 sm:grid-cols-2">
              {quote.bboPanels.map((panel) => (
                <BboPanel
                  key={panel.id}
                  panel={panel}
                  icon={panel.id === "bid" ? <ArrowDown className="h-4 w-4" aria-hidden="true" /> : <ArrowUp className="h-4 w-4" aria-hidden="true" />}
                  onSeed={() => seedTicket(panel.seedSide, panel.price)}
                />
              ))}
              {quote.quoteMetrics.map((metric) => (
                <MetricRow key={metric.id} label={metric.label} value={metric.value} />
              ))}
            </div>
          </div>
        )}
      </CardContent>
    </Card>
  );
});

const OrderBookCard = memo(function OrderBookCard({
  depth,
  seedTicket
}: {
  depth: LiveQuotesDepthSection;
  seedTicket: QuickTradeTicketViewModel["seedTicket"];
}) {
  return (
    <Card id="order-book">
      <CardHeader>
        <CardTitle className="text-base">Order book (L2)</CardTitle>
        <CardDescription>{depth.orderbookDescription}</CardDescription>
      </CardHeader>
      <CardContent>
        {!depth.orderbookState.showData || !depth.orderbook ? (
          <PanelStateMessage state={depth.orderbookState} />
        ) : (
          <div className="space-y-3">
            <PanelStateMessage state={depth.orderbookState} />
            {depth.orderbook.bids.length > 0 || depth.orderbook.asks.length > 0 ? (
              <DepthQuantityIllustration key={depth.orderbook.symbol} book={depth.orderbook} />
            ) : null}
            <DepthLadder
              ladder={depth.depthLadder}
              onSeedBuy={(price) => seedTicket("Buy", price)}
              onSeedSell={(price) => seedTicket("Sell", price)}
            />
          </div>
        )}
      </CardContent>
    </Card>
  );
});

const TradeTapeCard = memo(function TradeTapeCard({ trades }: { trades: LiveQuotesTradesSection }) {
  return (
    <Card id="trade-tape">
      <CardHeader>
        <CardTitle className="text-base">Recent trades</CardTitle>
        <CardDescription>{trades.tradesDescription}</CardDescription>
      </CardHeader>
      <CardContent>
        {!trades.tradesState.showData ? (
          <PanelStateMessage state={trades.tradesState} />
        ) : (
          <div className="space-y-3">
            <PanelStateMessage state={trades.tradesState} />
            <TradesTable market={trades} />
          </div>
        )}
      </CardContent>
    </Card>
  );
});

const DiagnosticsCard = memo(function DiagnosticsCard({
  diagnostics
}: {
  diagnostics: LiveMarketDataWorkspaceViewModel["diagnostics"];
}) {
  return (
    <Card id="latency-diagnostics">
      <CardHeader>
        <CardTitle className="text-base">Quote and trade status</CardTitle>
        <CardDescription>{diagnostics.summary}</CardDescription>
      </CardHeader>
      <CardContent>
        <div className="grid gap-2 sm:grid-cols-2">
          {diagnostics.items.map((item) => (
            <MetricRow key={item.id} label={item.label} value={item.value} />
          ))}
        </div>
      </CardContent>
    </Card>
  );
});

function MetricRow({ label, value }: { label: string; value: string }) {
  return (
    <div className="flex items-baseline justify-between border-b border-border/40 py-2 text-sm">
      <span className="text-muted-foreground">{label}</span>
      <span className="font-mono text-foreground">{value}</span>
    </div>
  );
}

function WorkspaceCommandButton({
  id,
  controls,
  icon
}: {
  id: LiveMarketDataCommandId;
  controls: WorkspaceControls;
  icon: React.ReactNode;
}) {
  const command = controls.commands[id];
  const onClick = () => {
    switch (id) {
      case "remove-symbol":
        controls.removeSelectedSymbol();
        return;
      case "pin-set":
        controls.pinSymbolSet();
        return;
      case "pause-updates":
        controls.togglePaused();
        return;
      case "reset-layout":
        controls.loadStarterSet();
        return;
      default:
        return;
    }
  };

  if (command.href) {
    return (
      <Button asChild variant="outline" size="sm">
        <Link to={command.href} aria-label={command.ariaLabel}>
          {icon}
          <span className="ml-1.5">{command.label}</span>
        </Link>
      </Button>
    );
  }

  return (
    <Button
      type="button"
      variant="outline"
      size="sm"
      onClick={onClick}
      disabled={command.disabled}
      disabledReason={command.disabledReason}
      aria-label={command.ariaLabel}
      aria-pressed={command.pressed}
    >
      {icon}
      <span className="ml-1.5">{command.label}</span>
    </Button>
  );
}

const quoteMatrixColumns: DenseDataTableColumn<LiveMarketDataWorkspaceViewModel["matrixRows"][number]>[] = [
  {
    id: "symbol",
    label: "Symbol",
    className: "font-mono font-semibold",
    render: (row) => row.symbol
  },
  {
    id: "bid",
    label: "Bid",
    align: "right",
    className: "font-mono text-positive",
    render: (row) => row.bidLabel
  },
  {
    id: "ask",
    label: "Ask",
    align: "right",
    className: "font-mono text-danger",
    render: (row) => row.askLabel
  },
  {
    id: "last",
    label: "Last",
    align: "right",
    className: "font-mono",
    render: (row) => row.lastLabel
  },
  {
    id: "spread",
    label: "Spread",
    align: "right",
    className: "font-mono",
    render: (row) => row.spreadLabel
  },
  {
    id: "provider",
    label: "Provider",
    className: "font-mono text-muted-foreground",
    render: (row) => row.providerLabel
  },
  {
    id: "quality",
    label: "State",
    render: (row) => (
      <span className={quoteMatrixToneClass[row.stateTone]}>
        {row.stateLabel}
      </span>
    )
  },
  {
    id: "latency",
    label: "Quote age",
    className: "font-mono text-muted-foreground",
    render: (row) => row.quoteAgeLabel
  }
];

const quoteMatrixToneClass = {
  success: "text-positive",
  warning: "text-warning",
  danger: "text-danger",
  default: "text-muted-foreground"
} as const;

const quoteMatrixRowId = (row: LiveMarketDataWorkspaceViewModel["matrixRows"][number]) => row.id;
const quoteMatrixRowLabel = (row: LiveMarketDataWorkspaceViewModel["matrixRows"][number]) => row.ariaLabel;
const quoteMatrixRowSelectLabel = (row: LiveMarketDataWorkspaceViewModel["matrixRows"][number]) => row.selectAriaLabel;

const QuoteMatrixGrid = memo(function QuoteMatrixGrid({
  rows,
  selectedSymbol,
  selectSymbol,
  emptyText,
  tableLabel
}: {
  rows: LiveMarketDataWorkspaceViewModel["matrixRows"];
  selectedSymbol: string | null;
  selectSymbol: (symbol: string) => void;
  emptyText: string;
  tableLabel: string;
}) {
  return (
    <DenseDataTable
      columns={quoteMatrixColumns}
      rows={rows}
      getRowId={quoteMatrixRowId}
      getRowAriaLabel={quoteMatrixRowLabel}
      getRowSelectAriaLabel={quoteMatrixRowSelectLabel}
      onRowSelect={(row) => selectSymbol(row.symbol)}
      selectedRowId={selectedSymbol}
      emptyText={emptyText}
      ariaLabel={tableLabel}
      caption="Arrow-key through symbols, then press Enter or Space to inspect the selected quote row."
    />
  );
});

function WorkspaceDetailActions({ controls }: { controls: WorkspaceControls }) {
  return (
    <div className="flex flex-wrap gap-2">
      <WorkspaceCommandButton
        id="open-order-book"
        controls={controls}
        icon={<LineChart className="h-3.5 w-3.5" aria-hidden="true" />}
      />
      <WorkspaceCommandButton
        id="open-replay"
        controls={controls}
        icon={<RefreshCw className="h-3.5 w-3.5" aria-hidden="true" />}
      />
      <WorkspaceCommandButton
        id="open-ticket"
        controls={controls}
        icon={<Ticket className="h-3.5 w-3.5" aria-hidden="true" />}
      />
    </div>
  );
}

function PanelStateMessage({ state }: { state: LiveQuotesPanelState }) {
  if (!state.message) {
    return null;
  }

  return (
    <p
      role={state.role}
      aria-live={state.role === "status" ? "polite" : undefined}
      className={`rounded-md border px-3 py-2 text-sm ${state.toneClass}`}
    >
      {state.message}
    </p>
  );
}

function SessionStatsBanner({ session }: { session: LiveQuotesSessionStatsViewModel }) {
  const tone = sessionStatsChangeClass[session.changeTone];

  return (
    <section
      id={session.id}
      aria-label={session.ariaLabel}
      aria-describedby={session.descriptionId}
      className="rounded-md border border-border/60 bg-secondary/25 px-3 py-2.5"
    >
      <div className="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1">
        <div className="flex items-baseline gap-3">
          <span className={cn("text-xs text-muted-foreground", usesTrackedCaps(session.periodLabel) && "uppercase tracking-wide")}>{session.periodLabel}</span>
          <span className={`font-mono text-base ${tone}`} aria-label={session.changeAriaLabel}>{session.changeLabel}</span>
        </div>
        <span className="text-xs text-muted-foreground">{session.dateLabel}</span>
      </div>
      <p id={session.descriptionId} className="sr-only">{session.description}</p>
      <div className="mt-2 grid grid-cols-2 gap-x-4 gap-y-1 font-mono text-xs sm:grid-cols-5">
        {session.stats.map((stat) => (
          <SessionStatCell key={stat.id} label={stat.label} value={stat.value} />
        ))}
      </div>
    </section>
  );
}

const sessionStatsChangeClass = {
  positive: "text-positive",
  negative: "text-danger",
  default: "text-foreground"
} as const;

function SessionStatCell({ label, value }: { label: string; value: string }) {
  return (
    <div className="flex items-baseline justify-between sm:flex-col sm:items-start">
      <span className={cn("text-xs text-muted-foreground", usesTrackedCaps(label) && "uppercase tracking-wide")}>{label}</span>
      <span className="text-foreground">{value}</span>
    </div>
  );
}

interface BboPanelProps {
  panel: LiveQuotesBboPanelViewModel;
  icon: React.ReactNode;
  onSeed?: () => void;
}

function BboPanel({ panel, icon, onSeed }: BboPanelProps) {
  const toneClass = !(panel.price > 0) ? "border-border bg-secondary/25 text-muted-foreground" : panel.tone === "positive"
    ? "border-positive/30 bg-positive/5 text-positive"
    : "border-danger/30 bg-danger/5 text-danger";
  const interactive = typeof onSeed === "function" && Number.isFinite(panel.price) && panel.price > 0;
  const interactiveClass = interactive
    ? "cursor-pointer hover:bg-secondary/40 focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40"
    : "";

  if (!interactive) {
    return (
      <div className={`rounded-md border px-3 py-3 text-left ${toneClass}`}>
        <div className="flex items-center gap-1.5 text-xs uppercase tracking-wide">
          {icon}
          <span>{panel.label}</span>
        </div>
        <div className="mt-2 font-mono text-2xl text-foreground">{panel.priceLabel}</div>
        <div className="mt-1 text-xs text-muted-foreground">{panel.sizeLabel}</div>
      </div>
    );
  }

  return (
    <button
      type="button"
      onClick={onSeed}
      aria-label={panel.seedLabel}
      className={`rounded-md border px-3 py-3 text-left transition-colors ${toneClass} ${interactiveClass}`}
    >
      <div className="flex items-center gap-1.5 text-xs uppercase tracking-wide">
        {icon}
        <span>{panel.label}</span>
      </div>
      <div className="mt-2 font-mono text-2xl text-foreground">{panel.priceLabel}</div>
      <div className="mt-1 text-xs text-muted-foreground">{panel.sizeLabel}</div>
    </button>
  );
}

interface DepthLadderProps {
  ladder: LiveQuotesDepthLadderViewModel;
  onSeedBuy?: (price: number) => void;
  onSeedSell?: (price: number) => void;
}

function DepthLadder({ ladder, onSeedBuy, onSeedSell }: DepthLadderProps) {
  return (
    <div id="live-quotes-depth-ladder" tabIndex={-1} className="grid gap-3 xl:grid-cols-[minmax(0,1fr)_minmax(17rem,0.58fr)]">
      <div className="grid grid-cols-2 gap-2 font-mono text-xs" role="group" aria-label={ladder.tableLabel}>
        <DepthLadderSide
          label="Bid size"
          valueLabel="Price"
          levels={ladder.bids}
          side="bid"
          onActivate={(level) => {
            ladder.selectLevel(level.id);
            onSeedSell?.(level.price);
          }}
        />
        <DepthLadderSide
          label="Price"
          valueLabel="Ask size"
          levels={ladder.asks}
          side="ask"
          onActivate={(level) => {
            ladder.selectLevel(level.id);
            onSeedBuy?.(level.price);
          }}
        />
      </div>
      <div id={ladder.detailPanelId} tabIndex={-1} aria-live="polite">
        {ladder.selectedDetail ? (
          <EntitySummary
            eyebrow={ladder.selectedDetail.eyebrow}
            title={ladder.selectedDetail.title}
            subtitle={ladder.selectedDetail.subtitle}
            description={ladder.selectedDetail.description}
            status={
              <Badge variant={ladder.selectedDetail.statusBadgeVariant}>
                {ladder.selectedDetail.statusLabel}
              </Badge>
            }
            fields={ladder.selectedDetail.fields}
            ariaLabel={ladder.selectedDetail.ariaLabel}
          />
        ) : (
          <section
            role="status"
            className="panel-surface h-full min-h-40 rounded-lg border-border/70 p-4 text-sm text-muted-foreground"
            aria-label={ladder.detailEmptyTitle}
          >
            <div className={eyebrowClassName(ladder.detailEmptyTitle)}>{ladder.detailEmptyTitle}</div>
            <p className="mt-2">{ladder.detailEmptyText}</p>
          </section>
        )}
      </div>
    </div>
  );
}

function DepthLadderSide({
  label,
  valueLabel,
  levels,
  side,
  onActivate
}: {
  label: string;
  valueLabel: string;
  levels: LiveQuotesDepthLevelViewModel[];
  side: "bid" | "ask";
  onActivate: (level: LiveQuotesDepthLevelViewModel) => void;
}) {
  return (
    <div>
      <div className="mb-1 flex justify-between text-muted-foreground">
        <span>{label}</span>
        <span>{valueLabel}</span>
      </div>
      {levels.map((level) => {
        const selectedClass = level.expanded
          ? "border-primary/45 bg-primary/10"
          : side === "bid"
            ? "border-transparent hover:bg-positive/10"
            : "border-transparent hover:bg-danger/10";
        return (
          <button
            type="button"
            key={level.id}
            onClick={() => onActivate(level)}
            aria-label={level.selectLabel}
            aria-controls={level.detailPanelId}
            aria-expanded={level.expanded}
            aria-pressed={level.expanded}
            className={cn(
              "relative flex w-full justify-between rounded-sm border px-2 py-1 text-left transition-colors focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40",
              selectedClass
            )}
          >
            <span
              aria-hidden="true"
              className={cn(
                "absolute inset-y-0 rounded-sm",
                side === "bid" ? "right-0 bg-positive/15" : "left-0 bg-danger/15"
              )}
              style={{ width: level.barWidth }}
            />
            {side === "bid" ? (
              <>
                <span className="relative">{level.sizeLabel}</span>
                <span className="relative text-positive">{level.priceLabel}</span>
              </>
            ) : (
              <>
                <span className="relative text-danger">{level.priceLabel}</span>
                <span className="relative">{level.sizeLabel}</span>
              </>
            )}
          </button>
        );
      })}
    </div>
  );
}

interface QuickTradeCardProps {
  symbol: string;
  vm: QuickTradeTicketViewModel;
}

const QuickTradeCard = memo(function QuickTradeCard({ symbol, vm }: QuickTradeCardProps) {
  const { fields, ticket, reviewAcknowledgement, submitCommand, status, consequence } = vm;
  const statusToneClass = quickTicketStatusClass[status.tone];
  const sideDisabledReasonId = `${fields.side.id}-disabled-reason`;
  const typeDisabledReasonId = `${fields.type.id}-disabled-reason`;
  const quantityDisabledReasonId = `${fields.quantity.id}-disabled-reason`;
  const limitPriceDisabledReasonId = `${fields.limitPrice.id}-disabled-reason`;
  const acknowledgementDisabledReasonId = `${reviewAcknowledgement.id}-disabled-reason`;
  return (
    <Card id="quick-ticket">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <TrendingUp className="h-4 w-4 text-primary" aria-hidden="true" />
          Quick trade
        </CardTitle>
        <CardDescription>
          Review the price and quantity before submitting a paper or live order for {symbol}.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <form onSubmit={vm.submitTicket} className="space-y-3" aria-label={vm.formLabel} aria-describedby={status.id}>
          <div className="grid gap-2 sm:grid-cols-2">
            <div className="flex flex-col gap-1">
              <label htmlFor={fields.side.id} className={cn("text-xs text-muted-foreground", usesTrackedCaps(fields.side.label) && "uppercase tracking-wide")}>{fields.side.label}</label>
              <Select
                id={fields.side.id}
                value={ticket.side}
                onChange={(event) => vm.updateField("side", event.target.value as "Buy" | "Sell")}
                className={vm.sideToneClass}
                aria-label={fields.side.ariaLabel}
                aria-describedby={joinDescribedByIds(fields.side.describedBy, sideDisabledReasonId)}
                disabled={fields.side.disabled}
              >
                <option value="Buy">Buy</option>
                <option value="Sell">Sell</option>
              </Select>
              <FieldSupportText
                disabledReason={fields.side.disabledReason}
                disabledReasonId={sideDisabledReasonId}
              />
            </div>
            <div className="flex flex-col gap-1">
              <label htmlFor={fields.type.id} className={cn("text-xs text-muted-foreground", usesTrackedCaps(fields.type.label) && "uppercase tracking-wide")}>{fields.type.label}</label>
              <Select
                id={fields.type.id}
                value={ticket.type}
                onChange={(event) => vm.updateField("type", event.target.value as "Market" | "Limit")}
                aria-label={fields.type.ariaLabel}
                aria-describedby={joinDescribedByIds(fields.type.describedBy, typeDisabledReasonId)}
                disabled={fields.type.disabled}
              >
                <option value="Limit">Limit</option>
                <option value="Market">Market</option>
              </Select>
              <FieldSupportText
                disabledReason={fields.type.disabledReason}
                disabledReasonId={typeDisabledReasonId}
              />
            </div>
          </div>

          <div className="grid gap-2 sm:grid-cols-2">
            <div className="flex flex-col gap-1">
              <label htmlFor={fields.quantity.id} className={cn("text-xs text-muted-foreground", usesTrackedCaps(fields.quantity.label) && "uppercase tracking-wide")}>{fields.quantity.label}</label>
              <Input
                id={fields.quantity.id}
                type="number"
                inputMode={fields.quantity.inputMode ?? undefined}
                min={fields.quantity.min ?? undefined}
                step={fields.quantity.step ?? undefined}
                placeholder={fields.quantity.placeholder ?? undefined}
                value={ticket.quantity}
                onChange={(event) => vm.updateField("quantity", event.target.value)}
                autoComplete="off"
                spellCheck={false}
                error={vm.quantityInvalid}
                aria-label={fields.quantity.ariaLabel}
                aria-describedby={joinDescribedByIds(fields.quantity.describedBy, quantityDisabledReasonId)}
                disabled={fields.quantity.disabled}
              />
              <FieldSupportText
                disabledReason={fields.quantity.disabledReason}
                disabledReasonId={quantityDisabledReasonId}
              />
            </div>
            <div className="flex flex-col gap-1">
              <label htmlFor={fields.limitPrice.id} className={cn("text-xs text-muted-foreground", usesTrackedCaps(fields.limitPrice.label) && "uppercase tracking-wide")}>
                {fields.limitPrice.label}
              </label>
              <Input
                id={fields.limitPrice.id}
                type="number"
                inputMode={fields.limitPrice.inputMode ?? undefined}
                min={fields.limitPrice.min ?? undefined}
                step={fields.limitPrice.step ?? undefined}
                placeholder={fields.limitPrice.placeholder ?? undefined}
                value={ticket.type === "Market" ? "" : ticket.limitPrice}
                onChange={(event) => vm.updateField("limitPrice", event.target.value)}
                disabled={fields.limitPrice.disabled}
                autoComplete="off"
                spellCheck={false}
                error={vm.priceInvalid}
                aria-label={fields.limitPrice.ariaLabel}
                aria-describedby={joinDescribedByIds(fields.limitPrice.describedBy, limitPriceDisabledReasonId)}
              />
              <FieldSupportText
                disabledReason={fields.limitPrice.disabledReason}
                disabledReasonId={limitPriceDisabledReasonId}
              />
            </div>
          </div>

          <QuickTicketConsequencePanel consequence={consequence} onRerun={vm.rerunChecks} />

          <div className="flex flex-col gap-1">
            <label htmlFor={vm.rationale.id} className="text-xs text-muted-foreground">{vm.rationale.label}</label>
            <Input
              id={vm.rationale.id}
              value={vm.rationale.value}
              maxLength={vm.rationale.maxLength}
              onChange={(event) => vm.setRationale(event.target.value)}
              disabled={vm.rationale.disabled}
              placeholder="Recorded with the order and shown to any approver"
              aria-describedby={`${vm.rationale.id}-hint`}
              autoComplete="off"
            />
            <span id={`${vm.rationale.id}-hint`} className="text-xs text-muted-foreground">
              {vm.rationale.problem ?? "Recorded with the order."}
            </span>
          </div>

          <label
            htmlFor={reviewAcknowledgement.id}
            className="flex items-start gap-3 rounded-md border border-border/70 bg-secondary/20 px-3 py-2 text-sm"
          >
            <input
              id={reviewAcknowledgement.id}
              type="checkbox"
              checked={reviewAcknowledgement.checked}
              disabled={reviewAcknowledgement.disabled}
              onChange={(event) => vm.setReviewAcknowledged(event.target.checked)}
              aria-describedby={joinDescribedByIds(`${reviewAcknowledgement.id}-description`, acknowledgementDisabledReasonId, status.id)}
              className="mt-1 h-4 w-4 accent-primary"
            />
            <span className="min-w-0">
              <span className="block font-medium text-foreground">{reviewAcknowledgement.label}</span>
              <span id={`${reviewAcknowledgement.id}-description`} className="mt-1 block text-xs leading-5 text-muted-foreground">
                {reviewAcknowledgement.description}
              </span>
              <FieldSupportText
                disabledReason={reviewAcknowledgement.disabledReason}
                disabledReasonId={acknowledgementDisabledReasonId}
                disabledReasonClassName="mt-1 block"
              />
            </span>
          </label>

          <Button
            type="submit"
            variant={submitCommand.variant}
            className="w-full"
            disabled={submitCommand.disabled}
            disabledReason={submitCommand.disabledReason}
            busy={submitCommand.busy}
            busyLabel={submitCommand.busyLabel}
            aria-label={submitCommand.ariaLabel}
          >
            <Send className="h-4 w-4" aria-hidden="true" />
            <span className="ml-1.5">{submitCommand.label}</span>
          </Button>

          <div
            id={status.id}
            role={status.role}
            aria-live="polite"
            aria-atomic="true"
            className={`flex min-h-[1.25rem] items-start gap-1.5 text-xs ${statusToneClass}`}
          >
            {status.showSuccessIcon ? <CheckCircle2 className="h-3.5 w-3.5" aria-hidden="true" /> : null}
            {status.showErrorIcon ? <AlertCircle className="h-3.5 w-3.5" aria-hidden="true" /> : null}
            <div className="min-w-0">
              <div>{status.message}</div>
              {status.details.length > 0 ? (
                <ul className="mt-2 list-disc space-y-1 pl-5 text-xs leading-5">
                  {status.details.map((detail) => (
                    <li key={detail}>{detail}</li>
                  ))}
                </ul>
              ) : null}
            </div>
          </div>
          {status.actions.length > 0 ? (
            <div className="flex flex-wrap gap-2" aria-label="Quick trade next actions">
              {status.actions.map((action) => (
                <Button key={action.id} asChild variant="outline" size="sm" className="bg-background/40">
                  <Link to={action.href} aria-label={action.ariaLabel}>
                    <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
                    <span>{action.label}</span>
                  </Link>
                </Button>
              ))}
            </div>
          ) : null}
          {ticket.receipt ? <QuickTicketReceiptPanel receipt={ticket.receipt} /> : null}
        </form>
      </CardContent>
    </Card>
  );
});

const quickTicketStatusClass = {
  default: "text-muted-foreground",
  success: "text-positive",
  danger: "text-danger"
} as const;

const tradeColumns: DenseDataTableColumn<LiveQuotesTradeRowViewModel>[] = [
  {
    id: "time",
    label: "Time",
    className: "font-mono",
    render: (trade) => trade.timeLabel
  },
  {
    id: "price",
    label: "Price",
    align: "right",
    className: "font-mono",
    render: (trade) => trade.priceLabel
  },
  {
    id: "size",
    label: "Size",
    align: "right",
    className: "font-mono",
    render: (trade) => trade.sizeLabel
  },
  {
    id: "aggressor",
    label: "Aggressor",
    className: "font-mono",
    render: (trade) => (
      <span className={tradeAggressorClass[trade.aggressorTone]}>{trade.aggressorLabel}</span>
    )
  },
  {
    id: "venue",
    label: "Venue / reporter",
    className: "font-mono text-muted-foreground",
    render: (trade) => trade.venueLabel
  }
];

function TradesTable({ market }: { market: LiveQuotesTradesSection }) {
  return (
    <div className="grid gap-3 grid-cols-[repeat(auto-fit,minmax(min(100%,27rem),1fr))]">
      <DenseDataTable
        columns={tradeColumns}
        rows={market.tradeDisplayRows}
        getRowId={(trade) => trade.id}
        getRowAriaLabel={(trade) => trade.ariaLabel}
        getRowSelectAriaLabel={(trade) => trade.selectAriaLabel}
        getRowAriaControls={(trade) => trade.detailPanelId}
        getRowAriaExpanded={(trade) => trade.expanded}
        onRowSelect={(trade) => market.selectTrade(trade.id)}
        selectedRowId={market.selectedTradeId}
        emptyText={market.tradesDetailEmptyText}
        ariaLabel={market.tradesTableLabel}
        caption={market.tradesTableCaption}
        virtualization={denseTableVirtualization(market.tradeDisplayRows.length)}
      />
      <div id={market.tradesDetailPanelId} tabIndex={-1} aria-live="polite" className="min-w-0 [&_dd]:basis-[16rem]">
        {market.selectedTradeDetail ? (
          <EntitySummary
            eyebrow={market.selectedTradeDetail.eyebrow}
            title={market.selectedTradeDetail.title}
            subtitle={market.selectedTradeDetail.subtitle}
            description={market.selectedTradeDetail.description}
            status={
              <Badge variant={market.selectedTradeDetail.statusBadgeVariant}>
                {market.selectedTradeDetail.statusLabel}
              </Badge>
            }
            fields={market.selectedTradeDetail.fields}
            ariaLabel={market.selectedTradeDetail.ariaLabel}
          />
        ) : (
          <section
            role="status"
            className="panel-surface h-full min-h-40 rounded-lg border-border/70 p-4 text-sm text-muted-foreground"
            aria-label={market.tradesDetailEmptyTitle}
          >
            <div className={eyebrowClassName(market.tradesDetailEmptyTitle)}>{market.tradesDetailEmptyTitle}</div>
            <p className="mt-2">{market.tradesDetailEmptyText}</p>
          </section>
        )}
      </div>
    </div>
  );
}

const tradeAggressorClass = {
  positive: "text-positive",
  negative: "text-danger",
  muted: "text-muted-foreground"
} as const;

interface PriceChartCardProps {
  viewModel: LiveQuotesPriceChartViewModel;
}

const PriceChartCard = memo(function PriceChartCard({ viewModel }: PriceChartCardProps) {
  const toneClass = chartChangeToneClass[viewModel.changeTone];

  return (
    <Card>
      <CardHeader>
        <div className="flex flex-col gap-1 sm:flex-row sm:items-end sm:justify-between">
          <div>
            <div className="eyebrow-label eyebrow-label--sentence">Recent price action</div>
            <CardTitle className="flex items-center gap-2 text-base">
              <LineChart className="h-4 w-4 text-primary" aria-hidden="true" />
              {viewModel.title}
            </CardTitle>
            <CardDescription>
              {viewModel.description}
            </CardDescription>
          </div>
          <div className="flex flex-col items-start gap-0.5 sm:items-end" aria-live="polite">
            <span className="font-mono text-2xl text-foreground">{viewModel.lastPriceLabel}</span>
            <span className={`font-mono text-xs ${toneClass}`}>{viewModel.changeLabel}</span>
          </div>
        </div>
      </CardHeader>
      <CardContent>
        {viewModel.statusMessage ? (
          <p
            role={viewModel.statusRole}
            aria-live={viewModel.statusRole === "status" ? "polite" : undefined}
            className={viewModel.statusRole === "alert" ? "text-sm text-danger" : "text-sm text-muted-foreground"}
          >
            {viewModel.statusMessage}
          </p>
        ) : (
          <div className="space-y-3">
            {viewModel.sparkline ? <PriceSparkline sparkline={viewModel.sparkline} /> : null}
            <div className="grid grid-cols-2 gap-2 sm:grid-cols-5">
              {viewModel.stats.map((stat) => (
                <ChartStat key={stat.id} label={stat.label} value={stat.value} />
              ))}
            </div>
          </div>
        )}
      </CardContent>
    </Card>
  );
});

const chartChangeToneClass = {
  positive: "text-positive",
  negative: "text-danger",
  default: "text-foreground"
} as const;

function ChartStat({ label, value }: { label: string; value: string }) {
  return (
    <div className="rounded-md border border-border/60 bg-secondary/25 px-2.5 py-1.5">
      <div className={cn("text-xs text-muted-foreground", usesTrackedCaps(label) && "uppercase tracking-wide")}>{label}</div>
      <div className="mt-0.5 font-mono text-sm text-foreground">{value}</div>
    </div>
  );
}

function PriceSparkline({ sparkline }: { sparkline: LiveQuotesSparklineViewModel }) {
  return (
    <ChartEvidenceView label="Recent trade prices" evidence={sparkline.observations} initialIndex={sparkline.latestIndex}>
      {(inspection) => (
        <svg
          viewBox={sparkline.viewBox}
          preserveAspectRatio="none"
          className="block h-44 w-full overflow-visible"
          role="group"
          aria-label={sparkline.ariaLabel}
          aria-describedby={inspection.hintId}
        >
          <line
            x1={sparkline.guideStartX}
            x2={sparkline.guideEndX}
            y1={sparkline.highGuideY}
            y2={sparkline.highGuideY}
            stroke="currentColor"
            strokeOpacity="0.15"
            strokeDasharray="4 4"
          />
          <line
            x1={sparkline.guideStartX}
            x2={sparkline.guideEndX}
            y1={sparkline.lowGuideY}
            y2={sparkline.lowGuideY}
            stroke="currentColor"
            strokeOpacity="0.15"
            strokeDasharray="4 4"
          />
          <path d={sparkline.areaPath} fill={sparkline.strokeToken} fillOpacity="0.12" stroke="none" />
          <polyline
            fill="none"
            stroke={sparkline.strokeToken}
            strokeWidth="1.75"
            strokeLinejoin="round"
            strokeLinecap="round"
            points={sparkline.points}
          />
          <circle
            cx={sparkline.lastPoint.x}
            cy={sparkline.lastPoint.y}
            r="3.25"
            fill={sparkline.strokeToken}
            stroke="currentColor"
            strokeOpacity="0.4"
            strokeWidth="1"
          />
          <text
            x={sparkline.labelX}
            y={sparkline.highLabelY}
            textAnchor="end"
            fontFamily="var(--font-data, IBM Plex Mono, ui-monospace, Consolas, monospace)"
            fontSize="10"
            fill="currentColor"
            fillOpacity="0.55"
          >
            {sparkline.highLabel}
          </text>
          <text
            x={sparkline.labelX}
            y={sparkline.lowLabelY}
            textAnchor="end"
            fontFamily="var(--font-data, IBM Plex Mono, ui-monospace, Consolas, monospace)"
            fontSize="10"
            fill="currentColor"
            fillOpacity="0.55"
          >
            {sparkline.lowLabel}
          </text>
          {sparkline.observations.map((point, index) => (
            <ChartEvidenceMark
              key={point.id}
              inspection={inspection}
              index={index}
              geometry={{ x: Number(point.x), y: Number(point.y) }}
            />
          ))}
        </svg>
      )}
    </ChartEvidenceView>
  );
}
