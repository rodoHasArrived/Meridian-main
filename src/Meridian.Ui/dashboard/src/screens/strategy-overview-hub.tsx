import { Select } from "@/components/ui/select";
import { investigationPath, runContext } from "@/lib/run-context";
import { strategyPerformance } from "@/lib/strategy-performance";
import { WorkspaceTaskWorkbench } from "@/components/meridian/workspace-task-workbench";
import { Link, useLocation, useNavigate } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { Sparkline } from "@/components/charts/Sparkline";
import { formatNumber, VALUE_STATE_LABELS } from "@/lib/format";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { buildRunLeaderboard } from "@/screens/strategy-run-leaderboard";
import type { StrategyRunLibraryState } from "@/screens/strategy-screen.view-model";

// Domain-specific projections and components shared by the screen composition.


export const strategyHubRoutes = [
  {
    id: "designer",
    title: "Design strategies",
    description: "Compose cells, inspect field vocabulary, and review backtest proof.",
    href: "/strategy/designer",
    action: "Open Designer"
  },
  {
    id: "builder",
    title: "Build a strategy definition",
    description: "Describe rules as data, check them as you type, and run a research backtest.",
    href: "/strategy/builder",
    action: "Open Builder"
  },
  {
    id: "lab",
    title: "Inspect PlotTool",
    description: "Check observation availability and inspect study results.",
    href: "/strategy/lab",
    action: "Open Strategy Lab"
  },
  {
    id: "promotions",
    title: "Review retained runs",
    description: "Compare candidates and review paper-promotion evidence.",
    href: "/strategy/promotions",
    action: "Open Promotions"
  },
  {
    id: "quant-lab",
    title: "Run Quant Lab",
    description: "Compile scripts against controlled price, statistics, and backtest APIs.",
    href: "/strategy/quant-lab",
    action: "Open Quant Lab"
  },
  {
    id: "covered-call",
    title: "Model covered calls",
    description: "Configure a chain preview and review backtest payoff evidence.",
    href: "/strategy/covered-call",
    action: "Open Covered Call"
  }
] as const;


/** Top runs by Sharpe (UX Phase D). The card is a table, so it is its own text alternative to the trend lines. */
export function RunLeaderboard({ runs }: { runs: StrategyRunLibraryState["runs"] }) {
  const model = buildRunLeaderboard(runs);
  const rows = [...model.ranked.map((row, index) => ({ ...row, rank: index + 1 })), ...model.unranked.map((row) => ({ ...row, rank: null }))];
  if (rows.length === 0) return null;
  // A value no run retains is said once in the note, not as a column of blanks.
  const showDrawdown = rows.some((row) => row.maxDrawdown !== null);
  const showTrend = rows.some((row) => row.trendValues !== null);
  const missing = [!showDrawdown ? "maximum drawdown" : null, !showTrend ? "an equity trend" : null].filter(Boolean).join(" or ");
  type Row = (typeof rows)[number];
  const columns: DenseDataTableColumn<Row>[] = [
    { id: "rank", label: "Rank", numeric: true, render: (row) => row.rank ?? <span className="text-xs text-muted-foreground">Not ranked</span> },
    { id: "run", label: "Run", rowHeader: true, render: (row) => (
      <span><Link to={row.href} className="font-medium text-primary underline-offset-2 hover:underline">{row.strategyName}</Link>
        <span className="block font-mono text-xs text-muted-foreground">{row.id}</span></span>) },
    { id: "sharpe", label: "Sharpe", numeric: true, render: (row) => <span title={row.sharpeMethodology ?? undefined}>{row.sharpeText}</span> },
    { id: "pnl", label: "P&L", numeric: true, render: (row) => row.pnlText },
    { id: "return", label: "Return", numeric: true, render: (row) => row.returnText },
    ...(showDrawdown ? [{ id: "drawdown", label: "Max drawdown", numeric: true, render: (row: Row) => row.maxDrawdown === null ? VALUE_STATE_LABELS.unavailable : formatNumber(row.maxDrawdown) }] : []),
    ...(showTrend ? [{ id: "trend", label: "Equity trend", render: (row: Row) => row.trendValues ? <Sparkline points={row.trendValues} width={96} height={24} /> : VALUE_STATE_LABELS.unavailable }] : [])
  ];
  return (
    <section aria-labelledby="strategy-run-leaderboard-title" className="rounded-lg border border-border/70 bg-card px-4 py-3" data-chart-table="run-leaderboard">
      <h2 id="strategy-run-leaderboard-title" className="text-sm font-semibold">Run leaderboard</h2>
      <p className="text-xs text-muted-foreground">
        {model.mixedMethods ? "Ranking unavailable because the runs use different Sharpe methods."
          : model.ranked.length ? `Top ${model.ranked.length} retained ${model.ranked.length === 1 ? "run" : "runs"} by Sharpe (${model.ranked[0]!.sharpeMethodology}).`
            : "Ranking unavailable because no run retains a documented Sharpe ratio."}
        {showDrawdown ? " Drawdown is the retained amount in the run's own denomination." : ""}{missing ? ` These runs do not retain ${missing}.` : ""}
      </p>
      <div className="mt-2">
        <DenseDataTable columns={columns} rows={rows} getRowId={(row) => row.id} ariaLabel={model.ranked.length ? "Strategy runs ranked by Sharpe" : "Retained strategy runs without ranking"} emptyText="No retained runs." />
      </div>
    </section>
  );
}

export function StrategyOverviewHub({ vm }: { vm: StrategyRunLibraryState }) {
  const { search, pathname } = useLocation();
  const navigate = useNavigate();
  const context = runContext(search);
  const mode = context.get("modeFilter");
  const runs = vm.runs.filter(run => !mode || run.mode === mode).map((run) => {
    const performance = strategyPerformance(run);
    return {
      id: run.id,
      title: run.strategyName,
      description: `${run.id} · ${run.engine} · ${run.mode} · ${run.dataset}`,
      status: run.status,
      href: investigationPath(run.id, search),
      replaceQuery: true,
      actionLabel: "Investigate result",
      facts: [
        { label: "Run", value: run.id },
        { label: "Engine", value: run.engine },
        { label: "Mode", value: run.mode },
        { label: "Dataset", value: run.dataset },
        { label: "Window", value: run.window },
        { label: "P&L", value: performance.pnl },
        { label: "Return", value: performance.totalReturn },
        { label: "Sharpe", value: performance.sharpe },
        { label: "Updated", value: run.lastUpdated },
        { label: "Notes", value: run.notes }
      ]
    };
  });
  return (
    <section className="space-y-3" aria-label="Strategy run workbench">
      <Link className="inline-flex items-center font-semibold text-primary underline" to="/strategy/library">Open strategy library</Link>
      <RunLeaderboard runs={vm.runs} />
      <div className="flex flex-wrap items-center gap-3">
        <label>Run mode <Select value={mode ?? ""} onChange={event => {
          const next = new URLSearchParams(search);
          next.delete("strategyRun");
          if (event.target.value) next.set("modeFilter", event.target.value);
          else next.delete("modeFilter");
          navigate({ pathname, search: next.toString() });
        }}><option value="">All modes</option>{["backtest", "paper", "live"].map(value => <option key={value}>{value}</option>)}</Select></label>
        <Link className="text-primary underline" to={{ pathname: "/strategy/promotions", search }}>Compare runs and review promotions →</Link>
      </div>
      <WorkspaceTaskWorkbench title="Retained strategy runs" description="Select a run to inspect its source, results, and next review action. Comparison and promotion controls remain in the run library." items={runs} stateKey="strategyRun" emptyText="No retained runs are available yet. Open a focused lab to create or inspect strategy evidence." />
      <div className="workspace-task-health" role="status">
        <strong>PlotTool analytics</strong>
        <Badge variant={vm.plotTool.workspace.statusBadgeVariant}>{vm.plotTool.workspace.statusBadgeLabel}</Badge>
        <Link to="/strategy/lab" className="text-xs font-semibold text-primary underline">Inspect study availability</Link>
      </div>
      <TechnicalDetails label="Run coverage and analytics status">
        <section aria-label={vm.runHistorySummary.ariaLabel} className="workspace-task-facts">
          {vm.runHistorySummary.cards.map((card) => <div key={card.id}><strong>{card.label}: {card.value}</strong><p>{card.detail}</p></div>)}
        </section>
      </TechnicalDetails>
      <details className="workspace-task-disclosure">
        <summary>Strategy authoring and analysis tools</summary>
        <WorkspaceTaskWorkbench title="Strategy tasks" description="Open the focused authoring, analytics, or promotion workflow." items={strategyHubRoutes.map((route) => ({ ...route, actionLabel: route.action }))} stateKey="strategyTask" />
      </details>
    </section>
  );
}
