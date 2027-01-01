// Research backtest for the definition in the editor: run assumptions, then the summary, baseline
// comparison, equity curve, attribution, trades, decisions, fills and data-quality findings the
// service returns, with the charts from `strategy-builder-charts.tsx`. Nothing here records a run.
import { useId, useMemo, useState } from "react";
import { PlayCircle } from "lucide-react";
import { biasFindings } from "@/features/strategy-workspace/findings";
import { ChartCard, EquityCurve } from "@/components/charts";
import { MetricTile } from "@/components/data/metric-tile";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Checkbox } from "@/components/ui/checkbox";
import { RadioGroup } from "@/components/ui/radio-group";
import { StatusBadge } from "@/design-system/status";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatCount, formatDecimal, formatQuantity, pluralizeCount } from "@/lib/format";
import type { StrategyBuilderBacktestResponse, StrategyBuilderFill, StrategyDefinition } from "@/types";
import {
  REGIME_SERIES_HINT,
  RESEARCH_BACKTEST_NOTICE,
  SECURITY_MASTER_UNAVAILABLE_TITLE,
  STUDY_RUNNING_BLOCKER,
  USE_STORED_DIVIDENDS_HINT
} from "@/screens/strategy-builder-screen.copy";
import { WindowUseNotice } from "@/screens/strategy-builder-window-use";
import { AddButton, RowActions } from "@/screens/strategy-builder-fields";
import { BACKTEST_AXIS_WIDTH, BacktestDrawdownChart, BlockedSignals, DataCoverageStrip, SignalChartCard, TradeDistribution } from "@/screens/strategy-builder-charts";
import type { BuilderCommand } from "@/screens/strategy-builder-screen.state";
import { ChangedBarsPanel, DataCutoffField, RunDataCutoff } from "@/screens/strategy-builder-bar-versions";
import { BacktestDataBasis, WorkingSetBasisField } from "@/screens/strategy-builder-working-set";
import { RegimeBreakdown, TradeTrust } from "@/screens/strategy-builder-trust";
import { BenchmarkComparison } from "@/screens/strategy-builder-benchmark";
import {
  BASELINE_EXPLANATION,
  BASELINE_LABEL,
  buildAttributionTiles,
  buildBacktestTiles,
  buildBaselineComparison,
  buildDataQualityRows,
  buildDataSourceLines,
  buildDecisionRows,
  buildEquityChart,
  buildExitReasonRows,
  buildInstrumentStatusLines,
  buildTradeRows,
  buildTradeStatisticTiles,
  cashEventsAllowed,
  cashEventsDescription,
  CORPORATE_ACTION_OPTIONS,
  decisionSeriesNames,
  formatAmount,
  formatPrice,
  formatSeriesValue,
  formatShare,
  formatTradeReturn,
  NOT_AVAILABLE,
  splitBacktestWarnings,
  type BacktestForm,
  type BaselineComparisonRow,
  type CashEventDraft,
  type DataQualityRow,
  type DecisionRow,
  type ExitReasonRow,
  type TradeRow,
  type ValidationSummary
} from "@/screens/strategy-builder-screen.view-model";

interface BacktestPanelProps {
  selectedDay?: string | null;
  selectDay?: (day: string) => void;
  form: BacktestForm;
  formErrors: Record<string, string>;
  summary: ValidationSummary;
  busy: BuilderCommand | null;
  result: StrategyBuilderBacktestResponse | null;
  /** The definition `result` was run with; the charts read its parameters, rules and instruments. */
  resultDefinition?: StrategyDefinition | null;
  /** The definition changed after `result` was produced. */
  stale: boolean;
  error: string | null;
  onFormChange: (update: (form: BacktestForm) => BacktestForm) => void;
  onRun: () => void;
  /** Names of the definition's series, for "Split trades by series". */
  seriesNames?: readonly string[];
  /** The series `result` was split by, when it was. */
  resultRegimeSeries?: string | null;
  /** Symbols of the definition in the editor, to explain a working set that does not cover them. */
  definitionSymbols?: readonly string[];
}

type ScalarField = Exclude<keyof BacktestForm, "cashEvents" | "corporateActions" | "requireSecurityMaster" | "useStoredDividends" | "regimeSeries" | "workingSetId" | "dataReceivedThrough">;

const NO_SERIES: readonly string[] = [];

/** Optional series to split trades by. A choice the definition no longer declares stays listed so it can be seen and changed. */
function RegimeSeriesField({ id, form, errors, seriesNames, onFormChange }: {
  id: string;
  form: BacktestForm;
  errors: Record<string, string>;
  seriesNames: readonly string[];
  onFormChange: BacktestPanelProps["onFormChange"];
}) {
  const inputId = `${id}-regimeSeries`;
  const error = errors.regimeSeries;
  const names = [...new Set(seriesNames.filter((name) => name.trim() !== ""))];
  const missing = form.regimeSeries !== "" && !names.includes(form.regimeSeries);
  return (
    <div className="min-w-0">
      <label htmlFor={inputId} className="mb-1 block text-xs font-medium text-muted-foreground">Split trades by series</label>
      <Select id={inputId} value={form.regimeSeries} error={Boolean(error)}
        aria-describedby={[`${inputId}-hint`, error ? `${inputId}-error` : null].filter(Boolean).join(" ")}
        onChange={(event) => onFormChange((current) => ({ ...current, regimeSeries: event.target.value }))}>
        <option value="">None</option>
        {names.map((name) => <option key={name} value={name}>{name}</option>)}
        {missing ? <option value={form.regimeSeries}>{form.regimeSeries} (not in the definition)</option> : null}
      </Select>
      <p id={`${inputId}-hint`} className="mt-1 text-xs leading-5 text-muted-foreground">{REGIME_SERIES_HINT}</p>
      {error ? <p id={`${inputId}-error`} className="mt-1 text-xs leading-5 text-danger">{error}</p> : null}
    </div>
  );
}

function FormField({ id, field, label, hint, type = "text", inputMode = "decimal", form, errors, onFormChange }: {
  id: string;
  field: ScalarField;
  label: string;
  hint?: string;
  type?: "text" | "date";
  /** Keyboard for a text field: numbers by default, letters for a symbol. */
  inputMode?: "decimal" | "text";
  form: BacktestForm;
  errors: Record<string, string>;
  onFormChange: BacktestPanelProps["onFormChange"];
}) {
  const inputId = `${id}-${field}`;
  const error = errors[field];
  return (
    <div className="min-w-0">
      <label htmlFor={inputId} className="mb-1 block text-xs font-medium text-muted-foreground">{label}</label>
      <Input
        id={inputId}
        type={type}
        inputMode={type === "text" ? inputMode : undefined}
        className={type === "text" ? "font-mono" : undefined}
        value={form[field] ?? ""}
        error={Boolean(error)}
        autoComplete="off"
        aria-describedby={[hint ? `${inputId}-hint` : null, error ? `${inputId}-error` : null].filter(Boolean).join(" ") || undefined}
        onChange={(event) => onFormChange((current) => ({ ...current, [field]: event.target.value }))}
      />
      {hint ? <p id={`${inputId}-hint`} className="mt-1 text-xs leading-5 text-muted-foreground">{hint}</p> : null}
      {error ? <p id={`${inputId}-error`} className="mt-1 text-xs leading-5 text-danger">{error}</p> : null}
    </div>
  );
}

function CashEventsEditor({ form, errors, onFormChange }: Pick<BacktestPanelProps, "form" | "onFormChange"> & { errors: Record<string, string> }) {
  const headingId = useId();
  const allowed = cashEventsAllowed(form.corporateActions);
  const update = (index: number, patch: Partial<CashEventDraft>) =>
    onFormChange((current) => ({
      ...current,
      cashEvents: current.cashEvents.map((event, position) => (position === index ? { ...event, ...patch } : event))
    }));
  return (
    <section aria-labelledby={headingId} className="min-w-0 space-y-2">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="min-w-0">
          <h4 id={headingId} className="text-sm font-semibold text-foreground">
            {form.corporateActions === "SecurityMaster" ? "Additional cash events (optional)" : "Cash events (optional)"}
          </h4>
          <p className={allowed ? "text-xs leading-5 text-muted-foreground" : "text-xs leading-5 text-warning"} data-testid="cash-events-description">
            {cashEventsDescription(form.corporateActions)}
          </p>
        </div>
        {allowed ? (
          <AddButton label="Add cash event"
            onClick={() => onFormChange((current) => ({ ...current, cashEvents: [...current.cashEvents, { symbol: "", date: "", cashPerShare: "" }] }))} />
        ) : null}
      </div>
      {form.cashEvents.length === 0 ? <p className="text-sm text-muted-foreground">No cash events.</p> : null}
      {form.cashEvents.map((event, index) => {
        const subject = `Cash event ${index + 1}`;
        const rowErrors = ["symbol", "date", "cashPerShare"]
          .map((field) => errors[`cashEvents[${index}].${field}`])
          .filter((message): message is string => Boolean(message));
        return (
          <div key={`${index}/${form.cashEvents.length}`} className="rounded-[var(--radius-card)] border border-border/70 bg-secondary/15 p-3">
            <div className="flex items-start gap-2">
              <div className="grid min-w-0 flex-1 grid-cols-1 gap-2 sm:grid-cols-3">
                <Input aria-label={`${subject} symbol`} placeholder="Symbol" className="font-mono" value={event.symbol} autoComplete="off" disabled={!allowed}
                  error={Boolean(errors[`cashEvents[${index}].symbol`])} onChange={(change) => update(index, { symbol: change.target.value })} />
                <Input aria-label={`${subject} date`} type="date" value={event.date} disabled={!allowed}
                  error={Boolean(errors[`cashEvents[${index}].date`])} onChange={(change) => update(index, { date: change.target.value })} />
                <Input aria-label={`${subject} cash per share`} placeholder="Cash per share" inputMode="decimal" className="font-mono"
                  value={event.cashPerShare} autoComplete="off" disabled={!allowed} error={Boolean(errors[`cashEvents[${index}].cashPerShare`])}
                  onChange={(change) => update(index, { cashPerShare: change.target.value })} />
              </div>
              <RowActions subject={subject.toLowerCase()}
                onRemove={() => onFormChange((current) => ({ ...current, cashEvents: current.cashEvents.filter((_, position) => position !== index) }))} />
            </div>
            {rowErrors.length > 0 ? <p className="mt-1 text-xs leading-5 text-danger">{rowErrors.join(" ")}</p> : null}
          </div>
        );
      })}
    </section>
  );
}

const NO_INSTRUMENTS: StrategyDefinition["instruments"] = [];

function BacktestResults({ result, definition, stale, regimeSeries, dataCutoff, onFormChange, selectedDay, selectDay }: {
  selectedDay?: string | null;
  selectDay?: (day: string) => void;
  dataCutoff: string;
  onFormChange: BacktestPanelProps["onFormChange"];
  result: StrategyBuilderBacktestResponse;
  definition: StrategyDefinition | null;
  stale: boolean;
  regimeSeries: string | null;
}) {
  const tiles = useMemo(() => (result.summary ? buildBacktestTiles(result.summary) : []), [result.summary]);
  const chart = useMemo(() => buildEquityChart(result.equity), [result.equity]);
  const [hover, setHover] = useState<number | null>(null);
  const selectedIndex = chart && selectedDay ? chart.labels.indexOf(selectedDay) : -1;
  const crosshair = hover !== null && chart && hover < chart.points.length ? hover : selectedIndex >= 0 ? selectedIndex : null;
  const decisions = useMemo(() => buildDecisionRows(result.journal), [result.journal]);
  const seriesNames = useMemo(() => decisionSeriesNames(result.seriesNames, decisions), [result.seriesNames, decisions]);
  const fills = useMemo(() => (result.fills ?? []).map((fill, index) => ({ ...fill, id: `${fill.date}:${index}` })), [result.fills]);
  const instruments = useMemo(() => buildInstrumentStatusLines(result.validation), [result.validation]);
  const blockingFindings = result.validation.diagnostics.filter((diagnostic) => diagnostic.severity === "Error");
  const warnings = useMemo(() => splitBacktestWarnings(
    [...result.warnings ?? [], ...biasFindings(result.biasWarnings)], result.dataQuality
  ), [result.warnings, result.dataQuality, result.biasWarnings]);
  const comparison = useMemo(
    () => (result.summary ? buildBaselineComparison(result.summary, result.baseline) : []),
    [result.summary, result.baseline]
  );
  const attributionTiles = useMemo(() => buildAttributionTiles(result.attribution), [result.attribution]);
  const tradeRows = useMemo(() => buildTradeRows(result.trades), [result.trades]);
  const statistics = result.tradeStatistics ?? null;
  const hasTradeStatistics = statistics !== null && statistics.closedTrades + statistics.unfinishedTrades > 0;
  const statisticTiles = useMemo(() => buildTradeStatisticTiles(statistics), [statistics]);
  const exitReasons = useMemo(() => buildExitReasonRows(statistics), [statistics]);
  const dataQualityRows = useMemo(() => buildDataQualityRows(result.dataQuality), [result.dataQuality]);
  const dataSources = useMemo(() => buildDataSourceLines(result.dataSources), [result.dataSources]);

  const comparisonColumns = useMemo<DenseDataTableColumn<BaselineComparisonRow>[]>(() => [
    { id: "metric", label: "Figure", rowHeader: true, render: (row) => row.label },
    { id: "strategy", label: "Strategy", numeric: true, render: (row) => row.strategy },
    { id: "baseline", label: BASELINE_LABEL, numeric: true, render: (row) => row.baseline },
    { id: "difference", label: "Strategy less baseline", numeric: true, render: (row) => row.difference ?? NOT_AVAILABLE }
  ], []);

  const exitReasonColumns = useMemo<DenseDataTableColumn<ExitReasonRow>[]>(() => [
    { id: "reason", label: "Exit reason", rowHeader: true, sortValue: (row) => row.reason, render: (row) => <code className="font-mono">{row.reason}</code> },
    { id: "trades", label: "Closed trades", numeric: true, sortValue: (row) => row.trades, render: (row) => formatCount(row.trades) },
    { id: "wins", label: "Wins", numeric: true, sortValue: (row) => row.wins, render: (row) => formatCount(row.wins) },
    { id: "winRate", label: "Win rate", numeric: true, sortValue: (row) => row.winRate, render: (row) => formatShare(row.winRate) },
    { id: "relativePnl", label: "Relative P&L", numeric: true, sortValue: (row) => row.relativePnl, render: (row) => formatDecimal(row.relativePnl, 2, { signed: true }) },
    { id: "averageReturn", label: "Average return", numeric: true, sortValue: (row) => row.averageReturn, render: (row) => formatTradeReturn(row.averageReturn) }
  ], []);

  const tradeColumns = useMemo<DenseDataTableColumn<TradeRow>[]>(() => [
    { id: "rule", label: "Rule", rowHeader: true, sortValue: (row) => row.rule, render: (row) => row.rule },
    { id: "status", label: "Status", sortValue: (row) => row.status, render: (row) => <Badge variant={row.statusVariant}>{row.status}</Badge> },
    { id: "entryDate", label: "Entry", sortValue: (row) => row.entryDate, render: (row) => <LocalDateText value={row.entryDate} /> },
    { id: "exitDate", label: "Exit", sortValue: (row) => row.exitDate, render: (row) => <LocalDateText value={row.exitDate} fallback={NOT_AVAILABLE} /> },
    { id: "exitReason", label: "Exit reason", sortValue: (row) => row.exitReason, render: (row) => (row.exitReason ? <code className="font-mono">{row.exitReason}</code> : NOT_AVAILABLE) },
    { id: "holdingDays", label: "Holding days", numeric: true, sortValue: (row) => row.holdingDays, render: (row) => formatCount(row.holdingDays) },
    { id: "notional", label: "Notional", numeric: true, sortValue: (row) => row.notional, render: (row) => formatAmount(row.notional) },
    {
      id: "relativePnl", label: "Relative P&L", numeric: true, sortValue: (row) => row.relativePnl,
      render: (row) => (
        <>
          {formatDecimal(row.relativePnl, 2, { signed: true })}
          {!row.final && row.relativePnl !== null ? <span className="ml-1 text-xs text-muted-foreground">(marked)</span> : null}
        </>
      )
    },
    { id: "return", label: "Return", numeric: true, sortValue: (row) => row.return, render: (row) => formatTradeReturn(row.return) },
    { id: "commissions", label: "Commissions", numeric: true, sortValue: (row) => row.commissions, render: (row) => formatAmount(row.commissions) },
    {
      id: "legs", label: "Legs",
      render: (row) => (row.legs.length === 0 ? NOT_AVAILABLE : (
        <ul className="space-y-0.5">
          {row.legs.map((leg) => (
            <li key={leg.id} className="whitespace-nowrap">
              <code className="font-mono">{leg.instrument}</code> {leg.side} · entry {leg.entryQuantity} / exit {leg.exitQuantity}
            </li>
          ))}
        </ul>
      ))
    }
  ], []);

  const dataQualityColumns = useMemo<DenseDataTableColumn<DataQualityRow>[]>(() => [
    { id: "instrument", label: "Instrument", rowHeader: true, sortValue: (row) => row.instrument, render: (row) => <code className="font-mono">{row.instrument}</code> },
    { id: "coverage", label: "Coverage", numeric: true, sortValue: (row) => row.coverage, render: (row) => formatShare(row.coverage) },
    { id: "printedDays", label: "Days with a bar", numeric: true, sortValue: (row) => row.printedDays, render: (row) => `${formatCount(row.printedDays)} of ${formatCount(row.tradingDays)}` },
    { id: "carriedForwardDays", label: "Carried forward", numeric: true, sortValue: (row) => row.carriedForwardDays, render: (row) => formatCount(row.carriedForwardDays) },
    { id: "staleDays", label: "Stale", numeric: true, sortValue: (row) => row.staleDays, render: (row) => formatCount(row.staleDays) },
    { id: "daysBeforeFirstBar", label: "Before first bar", numeric: true, sortValue: (row) => row.daysBeforeFirstBar, render: (row) => formatCount(row.daysBeforeFirstBar) },
    { id: "zeroVolumeDays", label: "Zero volume", numeric: true, sortValue: (row) => row.zeroVolumeDays, render: (row) => formatCount(row.zeroVolumeDays) },
    { id: "firstBar", label: "First bar", sortValue: (row) => row.firstBar, render: (row) => <LocalDateText value={row.firstBar} fallback={NOT_AVAILABLE} /> },
    { id: "lastBar", label: "Last bar", sortValue: (row) => row.lastBar, render: (row) => <LocalDateText value={row.lastBar} fallback={NOT_AVAILABLE} /> },
    { id: "wholeCentCloseShare", label: "Whole-cent closes", numeric: true, sortValue: (row) => row.wholeCentCloseShare, render: (row) => formatShare(row.wholeCentCloseShare) },
    { id: "suspectAdjustedYears", label: "Years that look adjusted", render: (row) => row.suspectAdjustedYears || "None" }
  ], []);

  const decisionColumns = useMemo<DenseDataTableColumn<DecisionRow>[]>(() => [
    { id: "date", label: "Date", rowHeader: true, sortValue: (row) => row.date, render: (row) => <LocalDateText value={row.date} /> },
    { id: "rule", label: "Rule", render: (row) => row.rule ?? NOT_AVAILABLE },
    { id: "action", label: "Action", render: (row) => <Badge variant={row.variant}>{row.action}</Badge> },
    { id: "reason", label: "Reason", render: (row) => (row.reason ? <code className="font-mono">{row.reason}</code> : NOT_AVAILABLE) },
    { id: "notional", label: "Notional", numeric: true, sortValue: (row) => row.notional, render: (row) => formatAmount(row.notional) },
    ...(decisions.some((row) => row.selection) ? [{ id: "selection", label: "Selection", render: (row: DecisionRow) => row.selection ?? NOT_AVAILABLE }] : []),
    ...seriesNames.map((name): DenseDataTableColumn<DecisionRow> => ({
      id: `series:${name}`,
      label: name,
      numeric: true,
      hideable: true,
      sortValue: (row) => row.series[name],
      render: (row) => formatSeriesValue(row.series[name])
    }))
  ], [decisions, seriesNames]);

  const fillColumns = useMemo<DenseDataTableColumn<StrategyBuilderFill & { id: string }>[]>(() => [
    { id: "date", label: "Date", rowHeader: true, sortValue: (row) => row.date, render: (row) => <LocalDateText value={row.date} /> },
    { id: "symbol", label: "Symbol", sortValue: (row) => row.symbol, render: (row) => <code className="font-mono">{row.symbol}</code> },
    { id: "quantity", label: "Quantity", numeric: true, sortValue: (row) => row.quantity, render: (row) => formatQuantity(row.quantity) },
    { id: "price", label: "Price", numeric: true, sortValue: (row) => row.price, render: (row) => formatPrice(row.price) },
    { id: "commission", label: "Commission", numeric: true, sortValue: (row) => row.commission, render: (row) => formatAmount(row.commission) }
  ], []);

  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-backtest-results">
      {result.error ? (
        <div role="alert" className="rounded-[2px] border border-danger/60 border-l-[3px] bg-danger/10 px-3.5 py-3">
          <p className="font-semibold text-foreground">The backtest did not complete</p>
          <p className="mt-0.5 text-sm leading-5 text-foreground">{result.error}</p>
        </div>
      ) : null}
      {!result.summary && blockingFindings.length > 0 ? (
        <Callout tone="danger" title="The service found errors in the definition">
          {blockingFindings.map((finding) => (finding.path ? `${finding.path}: ${finding.message}` : finding.message)).join(" ")}
        </Callout>
      ) : null}
      {stale ? (
        <Callout tone="warning" title="These results are from an earlier version of the definition">
          The definition has changed since this backtest ran. Run it again to see results for what is in the editor now.
        </Callout>
      ) : null}
      {result.validation.securityMasterAvailable === false ? (
        <Callout tone="warning" title={SECURITY_MASTER_UNAVAILABLE_TITLE}>
          This run did not check instruments against the Security Master and applied no recorded dividends or splits.
        </Callout>
      ) : null}
      {instruments.length > 0 ? (
        <section aria-label="Instruments in this run" className="min-w-0">
          <h4 className="text-sm font-semibold text-foreground">Instruments as the Security Master saw them</h4>
          <ul className="mt-1 flex flex-wrap gap-x-4 gap-y-1 text-sm">
            {instruments.map((line) => (
              <li key={line.id} className="flex items-center gap-2">
                <code className="font-mono text-foreground">{line.alias ? `${line.alias} · ${line.symbol}` : line.symbol}</code>
                <StatusBadge status={line.severity} label={line.label} />
              </li>
            ))}
          </ul>
        </section>
      ) : null}
      <WindowUseNotice use={result.windowUse} />
      {warnings.dataQuality.length > 0 ? (
        <section aria-label="Data quality warnings" className="rounded-[2px] border border-warning/60 border-l-[3px] border-l-warning bg-warning/10 px-3.5 py-3">
          <h4 className="text-sm font-semibold text-foreground">
            {pluralizeCount(warnings.dataQuality.length, "data quality finding")} to weigh before trusting this result
          </h4>
          <ul className="mt-1 list-disc space-y-0.5 pl-5 text-sm leading-5 text-foreground">
            {warnings.dataQuality.map((warning, index) => <li key={`${index}-${warning}`}>{warning}</li>)}
          </ul>
        </section>
      ) : null}
      {warnings.other.length > 0 ? (
        <section aria-label="Backtest warnings" className="rounded-[2px] border border-border border-l-[3px] border-l-warning bg-warning/10 px-3.5 py-3">
          <h4 className="text-sm font-semibold text-foreground">What was applied, and what limits how far this result can be trusted</h4>
          <ul className="mt-1 list-disc space-y-0.5 pl-5 text-sm leading-5 text-foreground">
            {warnings.other.map((warning, index) => <li key={`${index}-${warning}`}>{warning}</li>)}
          </ul>
        </section>
      ) : null}

      {result.summary ? (
        <>
          <section aria-label="Backtest summary" className="grid gap-3 [grid-template-columns:repeat(auto-fit,minmax(11rem,1fr))]">
            {tiles.map((tile) => (
              <MetricTile key={tile.id} label={tile.label} value={tile.value} tone={tile.tone} ariaLabel={`${tile.label}: ${tile.value}`} />
            ))}
          </section>
          <p className="text-xs leading-5 text-muted-foreground">
            Amounts are in the currency of the stored prices; the result does not state one. Returns are relative to initial capital and
            drawdown to peak equity.
          </p>
          <BenchmarkComparison metrics={result.benchmark} />

          {comparison.length > 0 ? (
            <section aria-label="Strategy and baseline" className="min-w-0 space-y-2">
              <h4 className="text-sm font-semibold text-foreground">Strategy and baseline</h4>
              <p className="text-xs leading-5 text-muted-foreground">{BASELINE_EXPLANATION}</p>
              <DenseDataTable ariaLabel="Strategy and baseline figures" columns={comparisonColumns} rows={comparison} getRowId={(row) => row.id}
                emptyText="No baseline was run." />
            </section>
          ) : null}

          <div className="min-w-0 space-y-3" data-testid="strategy-builder-equity-and-drawdown">
          {chart ? (
            <ChartCard
              title="Equity curve"
              subtitle={chart.baselinePoints
                ? "Portfolio value at each day's close, with the baseline: the same strategy without its trade rules"
                : "Portfolio value at each day's close"}
              height={chart.baselinePoints ? 290 : 260}
            >
              <EquityCurve
                ariaLabel="Backtest equity curve"
                leftGutter={BACKTEST_AXIS_WIDTH}
                crosshairIndex={crosshair}
                crosshairLabel="Explore daily equity. Use arrow keys, then Enter to select a day."
                onCrosshairChange={selectDay ? setHover : undefined}
                onPointActivate={selectDay ? index => selectDay(chart.labels[index]) : undefined}
                ariaDescription={chart.description}
                accessibleData={chart.accessibleData}
                series={[
                  { label: chart.baselinePoints ? "Strategy" : "Equity", color: "var(--chart-equity, #2E7655)", points: chart.points },
                  ...(chart.baselinePoints
                    ? [{ label: `${BASELINE_LABEL} (without trade rules)`, color: "var(--chart-axis, #606870)", points: chart.baselinePoints, dashed: true, area: false }]
                    : [])
                ]}
                labels={chart.labels}
                valueFmt={formatAmount}
                showLegend={chart.baselinePoints !== null}
              />
            </ChartCard>
          ) : (
            <p className="text-sm text-muted-foreground">There are too few days to draw an equity curve.</p>
          )}
          {chart && selectDay && <p role="status" className="text-xs text-muted-foreground">
            {selectedIndex >= 0 ? <>Selected close · {chart.labels[selectedIndex]} · {formatAmount(chart.points[selectedIndex])}
              {" · "}{fills.filter(fill => fill.date === selectedDay).length} fills</> :
              "Select a close with the pointer or use arrow keys and Enter on the equity chart."}
          </p>}
          <BacktestDrawdownChart equity={result.equity} />
          </div>

          <SignalChartCard result={result} definition={definition} />
          <BlockedSignals breakdown={result.signalBreakdown} />

          {attributionTiles.length > 0 ? (
            <section aria-label="Attribution" className="min-w-0 space-y-2">
              <h4 className="text-sm font-semibold text-foreground">Where the result came from</h4>
              <div className="grid gap-3 [grid-template-columns:repeat(auto-fit,minmax(11rem,1fr))]">
                {attributionTiles.map((tile) => (
                  <MetricTile key={tile.id} label={tile.label} value={tile.value} tone={tile.tone} delta={tile.context} trend="flat"
                    ariaLabel={tile.context ? `${tile.label}: ${tile.value}, ${tile.context}` : `${tile.label}: ${tile.value}`} />
                ))}
              </div>
              <p className="text-xs leading-5 text-muted-foreground">
                Rule contribution is net P&amp;L less the baseline's net P&amp;L: what the trade rules added or cost. Closed-trade P&amp;L sums each
                closed trade's gain or loss against not having traded, and need not equal it: trades shift positions, which changes later
                income and price exposure.
              </p>
            </section>
          ) : null}

          {hasTradeStatistics ? (
            <section aria-label="Trade statistics" className="min-w-0 space-y-2">
              <h4 className="text-sm font-semibold text-foreground">Trade statistics</h4>
              <div className="grid gap-3 [grid-template-columns:repeat(auto-fit,minmax(11rem,1fr))]">
                {statisticTiles.map((tile) => (
                  <MetricTile key={tile.id} label={tile.label} value={tile.value} tone={tile.tone} ariaLabel={`${tile.label}: ${tile.value}`} />
                ))}
              </div>
              <p className="text-xs leading-5 text-muted-foreground">
                Statistics cover closed trades only; trades still open or exiting when the run ended are counted as unfinished. Returns are
                relative P&amp;L as a fraction of the trade's notional, and a win is a closed trade that beat not having traded.
              </p>
              <DenseDataTable ariaLabel="Closed trades by exit reason" columns={exitReasonColumns} rows={exitReasons} getRowId={(row) => row.id}
                emptyText="No trades closed in this period." />
            </section>
          ) : null}

          <TradeTrust significance={result.tradeSignificance} />
          <RegimeBreakdown regimes={result.regimes} series={regimeSeries} />

          <TradeDistribution trades={result.trades} statistics={statistics} />

          {Array.isArray(result.trades) ? (
            <section aria-label="Trades" className="min-w-0 space-y-2">
              <h4 className="text-sm font-semibold text-foreground">Trades</h4>
              <p className="text-xs leading-5 text-muted-foreground">
                Every trade the rules opened, in entry order. Relative P&amp;L is the gain or loss against not having traded, after
                commissions and without dividends received or forgone; for a trade still open or exiting it is marked at the latest close.
                Legs show shares filled on entry and shares filled reversing the leg.
              </p>
              <DenseDataTable ariaLabel="Backtest trades" columns={tradeColumns} rows={tradeRows} getRowId={(row) => row.id}
                emptyText="The rules opened no trades in this period." />
            </section>
          ) : null}

          <section aria-label="Decisions" className="min-w-0 space-y-2">
            <h4 className="text-sm font-semibold text-foreground">Decisions</h4>
            <p className="text-xs leading-5 text-muted-foreground">
              Only days on which something was decided are listed, with each series value for that day.
            </p>
            <DenseDataTable ariaLabel="Backtest decisions" columns={decisionColumns} rows={decisions} getRowId={(row) => row.id}
              emptyText="No decisions were taken in this period." />
          </section>

          <section aria-label="Fills" className="min-w-0 space-y-2">
            <h4 className="text-sm font-semibold text-foreground">Fills</h4>
            <DenseDataTable ariaLabel="Backtest fills" columns={fillColumns} rows={fills} getRowId={(row) => row.id}
              emptyText="No orders were filled in this period." />
          </section>
        </>
      ) : null}

      {result.dataQuality && dataQualityRows.length > 0 ? (
        <section aria-label="Data quality" className="min-w-0 space-y-2">
          <h4 className="text-sm font-semibold text-foreground">Data quality by instrument</h4>
          <p className="text-xs leading-5 text-muted-foreground">
            {pluralizeCount(result.dataQuality.tradingDays, "trading day")} in the run; on {formatCount(result.dataQuality.daysWithCarriedPrice)} of
            them at least one instrument's price was carried forward. Coverage is days with a bar as a share of trading days. A low share of
            whole-cent closes suggests back-adjusted prices rather than prices as traded.
          </p>
          <DataCoverageStrip daily={result.daily} instruments={definition?.instruments ?? NO_INSTRUMENTS} />
          <DenseDataTable ariaLabel="Data quality by instrument" columns={dataQualityColumns} rows={dataQualityRows} getRowId={(row) => row.id}
            emptyText="No instruments were reported." />
        </section>
      ) : null}
      {result.summary ? <BacktestDataBasis evidence={result.workingSet} /> : null}
      <RunDataCutoff receivedThrough={result.dataReceivedThroughUtc} current={dataCutoff} onFormChange={onFormChange} />
      {dataSources.length > 0 ? (
        <section aria-label="Where the bars came from" className="min-w-0 space-y-1" data-testid="strategy-builder-data-sources">
          <h4 className="text-sm font-semibold text-foreground">Where the bars came from</h4>
          <ul className="space-y-0.5 text-sm leading-5 text-foreground">
            {dataSources.map((line) => (
              <li key={line.symbol}>
                <code className="font-mono">{line.symbol}</code>: {line.sources}
                {line.mixed ? <span className="ml-1 text-warning">More than one source: compare them before relying on signals near a change.</span> : null}
              </li>
            ))}
          </ul>
        </section>
      ) : null}
    </div>
  );
}

export function StrategyBuilderBacktestPanel({
  form, formErrors, summary, busy, result, resultDefinition = null, stale, error, onFormChange, onRun,
  seriesNames = NO_SERIES, resultRegimeSeries = null, definitionSymbols = NO_SERIES, selectedDay, selectDay
}: BacktestPanelProps) {
  const id = useId();
  const running = busy === "running";
  const blocker = running ? "The backtest is running."
    : busy === "studying" ? STUDY_RUNNING_BLOCKER
    : busy !== null ? "Wait for the current request to finish."
    : summary.checking ? "Wait for the definition to be checked."
    : !summary.runnable ? "The definition is not runnable. Fix its errors first."
    : null;
  const field = { id, form, errors: formErrors, onFormChange };

  return (
    <Card role="region" aria-label="Research backtest" className="min-w-0" data-testid="strategy-builder-backtest">
      <CardHeader>
        <CardTitle>Research backtest</CardTitle>
        <CardDescription>{RESEARCH_BACKTEST_NOTICE}</CardDescription>
      </CardHeader>
      <CardContent className="space-y-4 p-4">
        <form
          className="space-y-4"
          aria-label="Backtest settings"
          noValidate
          onSubmit={(event) => {
            event.preventDefault();
            if (!blocker) onRun();
          }}
        >
          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
            <FormField {...field} field="from" label="From date" type="date" />
            <FormField {...field} field="to" label="To date" type="date" />
            <FormField {...field} field="initialCash" label="Initial cash" />
            <FormField {...field} field="maxParticipationRate" label="Max participation rate"
              hint="Fraction of a day's volume one order may fill: 0.10 is 10%. 0 removes the cap." />
            <FormField {...field} field="slippageBasisPoints" label="Slippage (bps)" />
            <FormField {...field} field="commissionPerShare" label="Commission per share" hint="0 for none." />
            <FormField {...field} field="commissionMinimum" label="Minimum commission per order" />
            <RegimeSeriesField id={id} form={form} errors={formErrors} seriesNames={seriesNames} onFormChange={onFormChange} />
            <FormField {...field} field="benchmarkSymbol" label="Benchmark symbol" inputMode="text"
              hint="Optional, for example SPY. The run is measured against its stored daily bars; it is never traded." />
          </div>
          <WorkingSetBasisField form={form} error={formErrors.workingSetId} symbols={definitionSymbols} onFormChange={onFormChange} />
          <DataCutoffField form={form} error={formErrors.dataReceivedThrough} onFormChange={onFormChange} />
          <ChangedBarsPanel form={form} symbols={definitionSymbols} />
          <fieldset className="min-w-0 rounded-[var(--radius-card)] border border-border/70 p-3">
            <legend className="px-1 text-sm font-semibold text-foreground">Corporate actions</legend>
            <p className="mb-2 text-xs leading-5 text-muted-foreground">Where dividends and splits come from in this run.</p>
            <RadioGroup
              aria-label="Corporate actions"
              value={form.corporateActions}
              options={CORPORATE_ACTION_OPTIONS.map((option) => ({ value: option.value, label: option.label, hint: option.hint }))}
              onChange={(value) => {
                const chosen = CORPORATE_ACTION_OPTIONS.find((option) => option.value === value);
                if (chosen) onFormChange((current) => ({ ...current, corporateActions: chosen.value }));
              }}
            />
            <div className="mt-3">
              <Checkbox
                checked={form.requireSecurityMaster}
                label="Require every instrument to be in the Security Master"
                hint="The run is refused unless every instrument resolves."
                onCheckedChange={(checked) => onFormChange((current) => ({ ...current, requireSecurityMaster: checked }))}
              />
            </div>
            <div className="mt-3">
              <Checkbox
                checked={form.useStoredDividends}
                label="Use imported dividend histories"
                hint={USE_STORED_DIVIDENDS_HINT}
                onCheckedChange={(checked) => onFormChange((current) => ({ ...current, useStoredDividends: checked }))}
              />
            </div>
          </fieldset>
          <CashEventsEditor form={form} errors={formErrors} onFormChange={onFormChange} />
          <div className="flex flex-wrap items-center gap-3">
            <Button type="submit" busy={running} busyLabel="Running backtest" disabled={blocker !== null} disabledReason={blocker}>
              <PlayCircle className="h-4 w-4" aria-hidden="true" />
              <span className="ml-1.5">Run research backtest</span>
            </Button>
            {blocker && !running ? <span className="text-xs text-muted-foreground">{blocker}</span> : null}
          </div>
        </form>

        <div aria-live="polite">
          {error ? (
            <div role="alert" className="rounded-[2px] border border-danger/60 border-l-[3px] bg-danger/10 px-3.5 py-3">
              <p className="font-semibold text-foreground">The backtest could not be run</p>
              <p className="mt-0.5 text-sm leading-5 text-foreground">{error}</p>
            </div>
          ) : null}
        </div>
        {result ? <BacktestResults result={result} definition={resultDefinition} stale={stale} regimeSeries={resultRegimeSeries}
          selectedDay={selectedDay} selectDay={selectDay}
          dataCutoff={form.dataReceivedThrough} onFormChange={onFormChange} /> : null}
      </CardContent>
    </Card>
  );
}
