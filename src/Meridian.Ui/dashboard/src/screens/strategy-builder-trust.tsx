// How far a backtest's trades can be trusted: whether their average return is distinguishable
// from zero, how the result is spread over calendar years, and (when the run was asked to split
// them) how trades entered in each regime did. Each section is absent when the response does not
// carry its figures, as with a service that predates them.
import { useMemo } from "react";
import { ChartCard, DivergingBars, divergingBarsHeight, IntervalBar } from "@/components/charts";
import { MetricTile } from "@/components/data/metric-tile";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { formatCount, formatDecimal } from "@/lib/format";
import type { StrategyBuilderPeriodResult, StrategyBuilderRegimeResult, StrategyBuilderTradeSignificance } from "@/types";
import { formatShare, formatTradeReturn, NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import {
  buildRegimeBars,
  buildRegimeRows,
  buildTradeTrust,
  buildYearlyBars,
  buildYearlyRows,
  formatMeanReturn,
  type RegimeRow,
  type YearlyRow
} from "@/screens/strategy-builder-trust.view-model";

const signed = (value: number | null) => formatDecimal(value, 2, { signed: true });

/** The verdict sentence, the figures behind it and the interval against zero. */
export function TradeTrust({ significance }: { significance: StrategyBuilderTradeSignificance | null | undefined }) {
  const model = useMemo(() => buildTradeTrust(significance), [significance]);
  if (!model) return null;
  return (
    <section aria-label="How far to trust the trades" className="min-w-0 space-y-2" data-testid="strategy-builder-trade-trust">
      <h4 className="text-sm font-semibold text-foreground">How far to trust the trades</h4>
      {model.verdict ? (
        <p className="rounded-[2px] border border-border border-l-[3px] border-l-primary bg-secondary/25 px-3.5 py-3 text-base font-semibold leading-6 text-foreground"
          data-testid="strategy-builder-trust-verdict">
          {model.verdict}
        </p>
      ) : null}
      <div className="grid gap-3 [grid-template-columns:repeat(auto-fit,minmax(11rem,1fr))]">
        {model.tiles.map((tile) => (
          <MetricTile key={tile.id} label={tile.label} value={tile.value} tone={tile.tone} ariaLabel={`${tile.label}: ${tile.value}`} />
        ))}
      </div>
      {model.interval ? (
        <div className="max-w-3xl">
          <ChartCard title="Mean return per trade and its 95% interval" subtitle="The dashed rule is zero: an interval that crosses it cannot rule out no edge" height={84}>
            <IntervalBar ariaLabel="Mean return per closed trade with its 95% interval" ariaDescription={model.interval.description}
              accessibleData={model.interval.accessibleData} low={model.interval.low} high={model.interval.high} mean={model.interval.mean}
              valueFmt={formatMeanReturn} />
          </ChartCard>
        </div>
      ) : null}
      <p className="text-xs leading-5 text-muted-foreground">
        The mean is the average return on notional of the closed trades. The interval and the share of resamples above zero come from
        resampling those trades; the t-statistic is the mean divided by its standard error. None of it allows for parameters having been
        chosen on this same period.
      </p>
    </section>
  );
}

/** The run by calendar year, with a bar per year of what the rules added or cost. */
export function YearlyBreakdown({ yearly }: { yearly: readonly StrategyBuilderPeriodResult[] | null | undefined }) {
  const rows = useMemo(() => buildYearlyRows(yearly), [yearly]);
  const bars = useMemo(() => buildYearlyBars(rows), [rows]);
  const columns = useMemo<DenseDataTableColumn<YearlyRow>[]>(() => [
    { id: "year", label: "Year", rowHeader: true, sortValue: (row) => row.year, render: (row) => String(row.year) },
    { id: "netPnl", label: "Net P&L", numeric: true, sortValue: (row) => row.netPnl, render: (row) => signed(row.netPnl) },
    { id: "baselineNetPnl", label: "Baseline", numeric: true, sortValue: (row) => row.baselineNetPnl, render: (row) => signed(row.baselineNetPnl) },
    { id: "ruleContribution", label: "Rule contribution", numeric: true, sortValue: (row) => row.ruleContribution, render: (row) => signed(row.ruleContribution) },
    { id: "closedTrades", label: "Closed trades", numeric: true, sortValue: (row) => row.closedTrades, render: (row) => formatCount(row.closedTrades) },
    { id: "wins", label: "Wins", numeric: true, sortValue: (row) => row.wins, render: (row) => formatCount(row.wins) },
    { id: "tradePnl", label: "Trade P&L", numeric: true, sortValue: (row) => row.tradePnl, render: (row) => signed(row.tradePnl) }
  ], []);
  if (!Array.isArray(yearly) || rows.length === 0) return null;
  const barsTitle = bars?.measure === "netPnl" ? "Net P&L by year" : "Rule contribution by year";
  return (
    <section aria-label="By year" className="min-w-0 space-y-2" data-testid="strategy-builder-yearly">
      <h4 className="text-sm font-semibold text-foreground">By year</h4>
      <p className="text-xs leading-5 text-muted-foreground">
        Net P&amp;L is the change in equity over the part of each year the run covers. Closed trades are counted in the year they finished
        closing, and trade P&amp;L is their combined gain or loss against not having traded. A result carried by one or two years deserves
        less trust than one spread across them.
      </p>
      <div className="grid gap-3 xl:grid-cols-[minmax(0,3fr)_minmax(0,2fr)]">
        <div className="min-w-0">
          <DenseDataTable ariaLabel="Result by year" columns={columns} rows={rows} getRowId={(row) => row.id} emptyText="The run covered no full day." />
        </div>
        {bars ? (
          <div className="min-w-0">
            <ChartCard title={barsTitle} subtitle="Gains to the right of the line, losses to the left" height={divergingBarsHeight(bars.rows.length) + 16}>
              <DivergingBars ariaLabel={barsTitle} ariaDescription={bars.description} accessibleData={bars.accessibleData} rows={bars.rows} />
            </ChartCard>
          </div>
        ) : null}
      </div>
    </section>
  );
}

/** Closed trades by the regime they were entered in; only for a run asked to split them. */
export function RegimeBreakdown({ regimes, series }: {
  regimes: readonly StrategyBuilderRegimeResult[] | null | undefined;
  /** The series the run was asked to split by, when known. */
  series?: string | null;
}) {
  const rows = useMemo(() => buildRegimeRows(regimes), [regimes]);
  const bars = useMemo(() => buildRegimeBars(rows), [rows]);
  const columns = useMemo<DenseDataTableColumn<RegimeRow>[]>(() => [
    { id: "label", label: "Regime", rowHeader: true, sortValue: (row) => row.label, render: (row) => row.label },
    { id: "closedTrades", label: "Closed trades", numeric: true, sortValue: (row) => row.closedTrades, render: (row) => formatCount(row.closedTrades) },
    { id: "wins", label: "Wins", numeric: true, sortValue: (row) => row.wins, render: (row) => formatCount(row.wins) },
    { id: "winRate", label: "Win rate", numeric: true, sortValue: (row) => row.winRate, render: (row) => (row.winRate === null ? NOT_AVAILABLE : formatShare(row.winRate)) },
    { id: "tradePnl", label: "Trade P&L", numeric: true, sortValue: (row) => row.tradePnl, render: (row) => signed(row.tradePnl) },
    { id: "averageReturn", label: "Average return", numeric: true, sortValue: (row) => row.averageReturn, render: (row) => formatTradeReturn(row.averageReturn) }
  ], []);
  if (!rows) return null;
  return (
    <section aria-label="By regime" className="min-w-0 space-y-2" data-testid="strategy-builder-regimes">
      <h4 className="text-sm font-semibold text-foreground">By regime</h4>
      <p className="text-xs leading-5 text-muted-foreground">
        Closed trades split by the value of {series ? <code className="font-mono">{series}</code> : "the chosen series"} on the day each was
        entered: above zero, at or below zero, or missing. Trade P&amp;L is the gain or loss against not having traded.
      </p>
      <div className="grid gap-3 xl:grid-cols-[minmax(0,3fr)_minmax(0,2fr)]">
        <div className="min-w-0">
          <DenseDataTable ariaLabel="Closed trades by regime" columns={columns} rows={rows} getRowId={(row) => row.id}
            emptyText="No trades closed in this period, so there is nothing to split." />
        </div>
        {bars ? (
          <div className="min-w-0">
            <ChartCard title="Trade P&L by regime" subtitle="Gains to the right of the line, losses to the left" height={Math.max(96, divergingBarsHeight(bars.rows.length) + 16)}>
              <DivergingBars ariaLabel="Trade P&L by regime" ariaDescription={bars.description} accessibleData={bars.accessibleData} rows={bars.rows} />
            </ChartCard>
          </div>
        ) : null}
      </div>
    </section>
  );
}
