// Research backtest for the definition in the editor: run assumptions, then the summary, equity
// curve, decisions and fills the service returns. Nothing here records a run.
import { useId, useMemo } from "react";
import { PlayCircle } from "lucide-react";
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
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatQuantity } from "@/lib/format";
import type { StrategyBuilderBacktestResponse, StrategyBuilderFill } from "@/types";
import { RESEARCH_BACKTEST_NOTICE, SECURITY_MASTER_UNAVAILABLE_TITLE } from "@/screens/strategy-builder-screen.copy";
import { AddButton, RowActions } from "@/screens/strategy-builder-fields";
import type { BuilderCommand } from "@/screens/strategy-builder-screen.state";
import {
  buildBacktestTiles,
  buildDecisionRows,
  buildEquityChart,
  buildInstrumentStatusLines,
  cashEventsAllowed,
  cashEventsDescription,
  CORPORATE_ACTION_OPTIONS,
  decisionSeriesNames,
  formatAmount,
  formatPrice,
  formatSeriesValue,
  NOT_AVAILABLE,
  type BacktestForm,
  type CashEventDraft,
  type DecisionRow,
  type ValidationSummary
} from "@/screens/strategy-builder-screen.view-model";

interface BacktestPanelProps {
  form: BacktestForm;
  formErrors: Record<string, string>;
  summary: ValidationSummary;
  busy: BuilderCommand | null;
  result: StrategyBuilderBacktestResponse | null;
  /** The definition changed after `result` was produced. */
  stale: boolean;
  error: string | null;
  onFormChange: (update: (form: BacktestForm) => BacktestForm) => void;
  onRun: () => void;
}

type ScalarField = Exclude<keyof BacktestForm, "cashEvents" | "corporateActions" | "requireSecurityMaster">;

function FormField({ id, field, label, hint, type = "text", form, errors, onFormChange }: {
  id: string;
  field: ScalarField;
  label: string;
  hint?: string;
  type?: "text" | "date";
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
        inputMode={type === "text" ? "decimal" : undefined}
        className={type === "text" ? "font-mono" : undefined}
        value={form[field]}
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

function BacktestResults({ result, stale }: { result: StrategyBuilderBacktestResponse; stale: boolean }) {
  const tiles = useMemo(() => (result.summary ? buildBacktestTiles(result.summary) : []), [result.summary]);
  const chart = useMemo(() => buildEquityChart(result.equity), [result.equity]);
  const decisions = useMemo(() => buildDecisionRows(result.journal), [result.journal]);
  const seriesNames = useMemo(() => decisionSeriesNames(result.seriesNames, decisions), [result.seriesNames, decisions]);
  const fills = useMemo(() => (result.fills ?? []).map((fill, index) => ({ ...fill, id: `${fill.date}:${index}` })), [result.fills]);
  const instruments = useMemo(() => buildInstrumentStatusLines(result.validation), [result.validation]);
  const blockingFindings = result.validation.diagnostics.filter((diagnostic) => diagnostic.severity === "Error");

  const decisionColumns = useMemo<DenseDataTableColumn<DecisionRow>[]>(() => [
    { id: "date", label: "Date", rowHeader: true, sortValue: (row) => row.date, render: (row) => <LocalDateText value={row.date} /> },
    { id: "rule", label: "Rule", render: (row) => row.rule ?? NOT_AVAILABLE },
    { id: "action", label: "Action", render: (row) => <Badge variant={row.variant}>{row.action}</Badge> },
    { id: "reason", label: "Reason", render: (row) => (row.reason ? <code className="font-mono">{row.reason}</code> : NOT_AVAILABLE) },
    { id: "notional", label: "Notional", numeric: true, sortValue: (row) => row.notional, render: (row) => formatAmount(row.notional) },
    ...seriesNames.map((name): DenseDataTableColumn<DecisionRow> => ({
      id: `series:${name}`,
      label: name,
      numeric: true,
      hideable: true,
      sortValue: (row) => row.series[name],
      render: (row) => formatSeriesValue(row.series[name])
    }))
  ], [seriesNames]);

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
      {(result.warnings ?? []).length > 0 ? (
        <section aria-label="Backtest warnings" className="rounded-[2px] border border-border border-l-[3px] border-l-warning bg-warning/10 px-3.5 py-3">
          <h4 className="text-sm font-semibold text-foreground">What was applied, and what limits how far this result can be trusted</h4>
          <ul className="mt-1 list-disc space-y-0.5 pl-5 text-sm leading-5 text-foreground">
            {(result.warnings ?? []).map((warning, index) => <li key={`${index}-${warning}`}>{warning}</li>)}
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

          {chart ? (
            <ChartCard title="Equity curve" subtitle="Portfolio value at each day's close" height={260}>
              <EquityCurve
                ariaLabel="Backtest equity curve"
                ariaDescription={chart.description}
                accessibleData={chart.accessibleData}
                series={[{ label: "Equity", color: "var(--chart-equity, #2E7655)", points: chart.points }]}
                labels={chart.labels}
                valueFmt={formatAmount}
                showLegend={false}
              />
            </ChartCard>
          ) : (
            <p className="text-sm text-muted-foreground">There are too few days to draw an equity curve.</p>
          )}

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
    </div>
  );
}

export function StrategyBuilderBacktestPanel({ form, formErrors, summary, busy, result, stale, error, onFormChange, onRun }: BacktestPanelProps) {
  const id = useId();
  const running = busy === "running";
  const blocker = running ? "The backtest is running."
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
          </div>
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
        {result ? <BacktestResults result={result} stale={stale} /> : null}
      </CardContent>
    </Card>
  );
}
