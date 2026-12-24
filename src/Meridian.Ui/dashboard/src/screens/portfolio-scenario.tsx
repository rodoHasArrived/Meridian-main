import { useMemo, type FormEvent } from "react";
import { Waypoints } from "lucide-react";
import { ChartCard, DivergingBars, ValueHeatmap, divergingBarsHeight } from "@/components/charts";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { AsOfText } from "@/components/ui/as-of-text";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ErrorNotice } from "@/components/ui/error-notice";
import { Input } from "@/components/ui/input";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { evaluateHoldingsScenario } from "@/lib/api/holdings-scenario.api";
import { formatAmountWithCode, formatNumber, formatPercent } from "@/lib/format";
import {
  EMPTY_SCENARIO_FORM,
  PORTFOLIO_SCENARIO_SECTION_ID,
  parseScenarioForm,
  readScenarioForm,
  writeScenarioForm,
  type ScenarioForm
} from "@/screens/portfolio-scenario.form";
import { useAddressedStudy } from "@/hooks/use-addressed-study";
import type { HoldingsScenario, HoldingsScenarioBreach, HoldingsScenarioHolding, HoldingsScenarioLossLimit, HoldingsScenarioMeasure } from "@/types/holdings-scenario";

const CHART_ROWS = 12;
const LEGEND_HEIGHT = 28;
const PLOT_PADDING = 24;

const fraction = (value: number, digits = 1) => formatPercent(value * 100, { maximumFractionDigits: digits });
const signedPercent = (value: number) => formatPercent(value, { maximumFractionDigits: 2, signed: true });

interface MeasureRow {
  id: string;
  label: string;
  note?: string;
  read: (measure: HoldingsScenarioMeasure) => number;
  always?: boolean;
}

const MEASURE_ROWS: MeasureRow[] = [
  { id: "change", label: "Change in value", read: measure => measure.change, always: true },
  { id: "price", label: "From prices alone", read: measure => measure.priceEffect, always: true },
  { id: "volatility", label: "From option volatility alone", read: measure => measure.volatilityEffect },
  { id: "rate", label: "From interest rates alone", read: measure => measure.rateEffect },
  { id: "time", label: "From time passing alone", read: measure => measure.timeEffect },
  { id: "interaction", label: "Only when they change together", read: measure => measure.interaction }
];

type Evaluated = HoldingsScenario & { current: HoldingsScenarioMeasure };

function Effects({ scenario }: { scenario: Evaluated }) {
  const { current, proposed, currency } = scenario;
  const money = (value: number) => formatAmountWithCode(value, currency, { signed: true });
  const rows = MEASURE_ROWS.filter(row => row.always || row.read(current) !== 0 || (proposed !== null && row.read(proposed) !== 0));
  const cell = (measure: HoldingsScenarioMeasure, row: MeasureRow) => (
    <>
      {money(row.read(measure))}
      {row.id === "change" && measure.ofPortfolio !== null
        ? <span className="block text-xs text-muted-foreground">{fraction(measure.ofPortfolio)} of portfolio value</span> : null}
    </>
  );
  const bent = (measure: HoldingsScenarioMeasure | null) => measure !== null && Math.abs(measure.priceEffect - measure.straightLineChange) >= 0.01;
  return (
    <section aria-label="Change in value and its causes" className="space-y-2">
      <DenseDataTable<MeasureRow>
        ariaLabel="Change in value by cause" rows={rows} getRowId={row => row.id} emptyText="No figures."
        columns={[
          { id: "label", label: "Cause", rowHeader: true, render: row => row.label },
          { id: "now", label: "Holdings now", numeric: true, render: row => cell(current, row) },
          ...(proposed ? [
            { id: "after", label: "After the trades", numeric: true, render: (row: MeasureRow) => cell(proposed, row) },
            { id: "difference", label: "Difference", numeric: true, render: (row: MeasureRow) => money(row.read(proposed) - row.read(current)) }
          ] : [])
        ]} />
      {bent(current) || bent(proposed) ? (
        <p className="text-sm">
          Options bend the result. If each kept today&apos;s sensitivity, prices alone would change the value by {money(current.straightLineChange)}
          {proposed ? <>, or {money(proposed.straightLineChange)} after the trades</> : null}.
        </p>
      ) : null}
    </section>
  );
}

function breachText(breach: HoldingsScenarioBreach, limit: HoldingsScenarioLossLimit, falling: boolean): string {
  switch (breach.status) {
    case "already-reached": return "Reached before prices move";
    case "reached": return signedPercent(breach.priceChangePercent ?? 0);
    case "not-reached": return `Not reached by ${signedPercent(falling ? limit.searchedFromPercent : limit.searchedToPercent)}`;
  }
}

function LossLimit({ scenario }: { scenario: HoldingsScenario }) {
  const limit = scenario.lossLimit;
  if (scenario.lossLimitUnavailable) return <Callout tone="warning" title="The loss could not be looked for">{scenario.lossLimitUnavailable}</Callout>;
  if (!limit) return null;
  const rows = [
    { id: "falling", label: "If prices fall", now: limit.falling, after: limit.proposedFalling, falling: true },
    { id: "rising", label: "If prices rise", now: limit.rising, after: limit.proposedRising, falling: false }
  ];
  return (
    <section aria-label="Price move that reaches the loss" className="space-y-2">
      <h4 className="text-sm font-semibold">What it takes to lose {formatPercent(limit.lossPercent, { maximumFractionDigits: 2 })} ({formatAmountWithCode(limit.lossAmount, scenario.currency)})</h4>
      <DenseDataTable ariaLabel="Price move that reaches the loss" rows={rows} getRowId={row => row.id} emptyText="No figures."
        columns={[
          { id: "direction", label: "Direction", rowHeader: true, render: row => row.label },
          { id: "now", label: "Holdings now", numeric: true, render: row => breachText(row.now, limit, row.falling) },
          ...(limit.proposedFalling ? [{ id: "after", label: "After the trades", numeric: true, render: (row: typeof rows[number]) => row.after ? breachText(row.after, limit, row.falling) : "" }] : [])
        ]} />
      <p className="text-sm text-muted-foreground">
        Every symbol moves by the same amount, with this scenario&apos;s volatility, interest rate and days.
        {scenario.status === "partial" ? " Holdings left out are not counted, so the real answer may be nearer." : ""}
      </p>
    </section>
  );
}

function Grid({ scenario }: { scenario: HoldingsScenario }) {
  const { grid, currency } = scenario;
  if (!grid) return null;
  const whole = (value: number) => formatNumber(value, { maximumFractionDigits: 0, signed: value !== 0 });
  const rows = grid.priceChangePercents.map(value => `Prices ${signedPercent(value)}`);
  const columns = grid.volatilityChangePoints.map(value => grid.volatilityChangePoints.length === 1 ? "Change in value"
    : value === 0 ? "Volatility unchanged" : `${formatNumber(value, { signed: true })} points`);
  const heatmap = (label: string, read: (cell: { change: number; proposedChange: number | null }) => number | null) => (
    <ValueHeatmap ariaLabel={label} rowTitle="Prices" columnTitle={grid.volatilityChangePoints.length === 1 ? "result" : "option volatility"}
      rowLabels={rows} columnLabels={columns} scale="diverging" valueFmt={whole}
      cells={grid.cells.map(row => row.map(cell => {
        const value = read(cell);
        return value === null ? null : { value, text: whole(value) };
      }))} />
  );
  return (
    <section aria-label="Change in value across other conditions" className="space-y-3">
      <h4 className="text-sm font-semibold">How it varies{currency ? ` (${currency})` : ""}</h4>
      {scenario.proposed ? <p className="text-sm font-medium">Holdings now</p> : null}
      {heatmap("Change in value of holdings now", cell => cell.change)}
      {scenario.proposed ? (
        <>
          <p className="text-sm font-medium">After the trades</p>
          {heatmap("Change in value after the trades", cell => cell.proposedChange)}
        </>
      ) : null}
      <p className="text-sm text-muted-foreground">Every symbol moves by the same amount here. This scenario&apos;s interest rate change and days are kept.</p>
    </section>
  );
}

function Holdings({ scenario }: { scenario: HoldingsScenario }) {
  const { holdings, currency } = scenario;
  const proposed = scenario.proposed !== null;
  const money = (value: number | null) => value === null ? "Not measured" : formatAmountWithCode(value, currency, { signed: true });
  const size = (row: HoldingsScenarioHolding) => Math.max(Math.abs(row.change ?? 0), proposed ? Math.abs(row.proposedChange ?? 0) : 0);
  const rows = useMemo(() => [...holdings].sort((a, b) => (a.change ?? Infinity) - (b.change ?? Infinity) || a.symbol.localeCompare(b.symbol)), [holdings]);
  const measured = rows.filter(row => row.change !== null);
  const drawn = [...measured].sort((a, b) => size(b) - size(a)).slice(0, CHART_ROWS).sort((a, b) => a.change! - b.change!);
  const label = (value: number | null) => value === null ? "" : formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  return (
    <section aria-label="Change by holding" className="grid min-w-0 gap-3">
      {drawn.length > 0 ? (
        <ChartCard height={divergingBarsHeight(drawn.length, proposed ? 2 : 1) + (proposed ? LEGEND_HEIGHT : 0) + PLOT_PADDING} title="Change by holding"
          subtitle={`A bar to the left is a loss.${drawn.length < measured.length ? ` The ${drawn.length} largest of ${measured.length} are drawn.` : ""}`}>
          <DivergingBars ariaLabel="Change in value by holding" ariaDescription="The same figures are in the holdings table that follows." accessibleData="shown-in-page"
            series={[
              { label: "Holdings now", color: "var(--chart-primary)" },
              ...(proposed ? [{ label: "After the trades", color: "var(--chart-crosshair)" }] : [])
            ]}
            rows={drawn.map((row, index) => {
              const values = [row.change, ...(proposed ? [row.proposedChange] : [])];
              return { id: `${row.symbol}:${index}`, label: row.symbol, values, valueLabels: values.map(label) };
            })} />
        </ChartCard>
      ) : null}
      <DenseDataTable<HoldingsScenarioHolding>
        ariaLabel="Holdings in the scenario" rows={rows} getRowId={row => `${row.symbol}:${holdings.indexOf(row)}`} emptyText="No holdings."
        columns={[
          { id: "symbol", label: "Symbol", rowHeader: true, render: row => row.symbol },
          { id: "value", label: "Value now", numeric: true, render: row => row.marketValue === null ? "No current value" : formatAmountWithCode(row.marketValue, currency) },
          { id: "change", label: "Change", numeric: true, render: row => money(row.change) },
          ...(proposed ? [
            { id: "quantity", label: "Quantity after", numeric: true, render: (row: HoldingsScenarioHolding) => formatNumber(row.proposedQuantity, { maximumFractionDigits: 8 }) },
            { id: "after", label: "Change after", numeric: true, render: (row: HoldingsScenarioHolding) => money(row.proposedChange) }
          ] : []),
          { id: "how", label: "How it was repriced", render: row => row.excluded
            ? <span><Badge variant="warning" className="mr-2">Left out</Badge>{row.excluded}</span>
            : row.kind === "option"
              ? `Option on ${row.underlying} at ${formatNumber(row.underlyingPrice, { maximumFractionDigits: 4 })}, moved ${signedPercent(row.priceChangePercent ?? 0)}. Volatility ${fraction(row.impliedVolatility ?? 0)} now, ${fraction(row.scenarioVolatility ?? 0)} in the scenario.`
              : row.kind === null ? "Not repriced." : `Moves with its price, ${signedPercent(row.priceChangePercent ?? 0)}.` }
        ]} />
    </section>
  );
}

function Result({ scenario }: { scenario: HoldingsScenario }) {
  const { current } = scenario;
  const left = scenario.holdings.filter(row => row.excluded && row.quantity !== 0);
  return (
    <section aria-label="Scenario result" className="grid min-w-0 gap-4">
      <div role="status" className="space-y-1 rounded-md border p-3 text-sm">
        <p className="flex flex-wrap items-center gap-2">
          <Badge variant="outline">Hypothetical</Badge>
          {scenario.status === "unavailable" ? <Badge variant="warning">No figure</Badge> : null}
          {scenario.status === "partial" ? <Badge variant="warning">{left.length} left out</Badge> : null}
          <span>{scenario.summary}</span>
        </p>
        {current ? (
          <p className="text-xs text-muted-foreground">
            {scenario.pricesFrom && scenario.pricesTo
              ? scenario.pricesFrom === scenario.pricesTo
                ? <>Starts from prices observed <AsOfText value={scenario.pricesTo} />.</>
                : <>Starts from prices observed <AsOfText value={scenario.pricesFrom} /> to <AsOfText value={scenario.pricesTo} />.</>
              : "The source does not say when every price was observed."}
            {scenario.currency === null ? " The book does not state its currency." : ""}
          </p>
        ) : null}
        {scenario.status === "partial" ? (
          <p>
            {scenario.coveredGrossShare !== null ? `The figures cover ${fraction(scenario.coveredGrossShare)} of gross holdings by value. ` : ""}
            They say nothing about {left.map(row => row.symbol).join(", ")}, which could make the loss larger or smaller.
          </p>
        ) : null}
      </div>
      {scenario.proposalUnavailable ? <Callout tone="warning" title="The trades were not included">{scenario.proposalUnavailable}</Callout> : null}
      {scenario.checks.length > 0 ? (
        <Callout tone="warning" title="Check these before relying on the figures">
          <ul className="list-disc space-y-1 pl-5">{scenario.checks.map(check => <li key={check}>{check}</li>)}</ul>
        </Callout>
      ) : null}
      {current ? (
        <>
          <Effects scenario={{ ...scenario, current }} />
          <LossLimit scenario={scenario} />
          <Grid scenario={scenario} />
        </>
      ) : null}
      {scenario.holdings.length > 0 ? <Holdings scenario={scenario} /> : null}
      {scenario.methodology.length > 0 ? (
        <TechnicalDetails label="How this is worked out, and what it leaves out">
          <ul className="list-disc space-y-1 pl-5 text-sm">{[...scenario.methodology, ...scenario.limitations].map(item => <li key={item}>{item}</li>)}</ul>
          {scenario.inputDigest ? <p className="mt-2 break-all text-xs text-muted-foreground">Inputs SHA-256 {scenario.inputDigest} ({scenario.modelVersion}). Two results with this value used the same holdings, prices and assumptions.</p> : null}
        </TechnicalDetails>
      ) : null}
    </section>
  );
}

const SCENARIO = {
  empty: EMPTY_SCENARIO_FORM,
  read: readScenarioForm,
  write: writeScenarioForm,
  parse: parseScenarioForm,
  send: evaluateHoldingsScenario
};

const NUMBER_FIELDS: { key: keyof ScenarioForm; label: string; placeholder?: string }[] = [
  { key: "price", label: "Price change (%)" },
  { key: "volatility", label: "Option volatility change (points)" },
  { key: "days", label: "Days that pass" },
  { key: "rate", label: "Interest rate change (basis points)" },
  { key: "optionRate", label: "Interest rate for options now (%)" },
  { key: "dividendYield", label: "Dividend yield for options (%)" },
  { key: "lossLimit", label: "Loss to look for (% of portfolio)", placeholder: "Optional" }
];

/**
 * Reprices the current holdings, options included, under conditions the operator chooses: what
 * changes, why, how it varies, what would reach a chosen loss, and what a trade would do to it. It
 * reads only; no order is created. The inputs live in the address, so a scenario reopens.
 */
export function PortfolioScenarioPanel({ shown = true }: { shown?: boolean }) {
  const { form, setForm, problems, busy, error, result, start, edited } = useAddressedStudy(SCENARIO, shown);

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    start(form);
  }

  const set = (key: keyof ScenarioForm) => (event: { target: { value: string } }) =>
    setForm(current => ({ ...current, [key]: event.target.value }));

  return (
    <Card id={PORTFOLIO_SCENARIO_SECTION_ID} className="panel-surface min-w-0 scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <Waypoints className="h-4 w-4 text-primary" aria-hidden="true" />
          What if the market moves
        </CardTitle>
        <CardDescription>
          See what your current holdings, options included, would gain or lose if prices, volatility or interest rates changed,
          what fall would reach a loss you choose, and how a trade or hedge would change it. Nothing is ordered or saved.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <form aria-label="Scenario inputs" onSubmit={submit} className="space-y-3">
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
            {NUMBER_FIELDS.map(field => (
              <label key={field.key} className="grid gap-1 text-sm">
                {field.label}
                <Input value={form[field.key]} onChange={set(field.key)} placeholder={field.placeholder} autoComplete="off" />
              </label>
            ))}
          </div>
          <div className="grid gap-3 lg:grid-cols-2">
            <label className="grid gap-1 text-sm">
              Symbols that move differently (optional): symbol and % change
              <Input value={form.symbols} onChange={set("symbols")} placeholder="AAPL -40, MSFT -10" autoComplete="off" />
            </label>
            <label className="grid gap-1 text-sm">
              Trades to try (optional): symbol and quantity, minus to sell
              <Input value={form.trades} onChange={set("trades")} placeholder="AAPL -50, SPY270618P00500000 2" autoComplete="off" />
            </label>
          </div>
          <div className="flex flex-wrap items-center gap-3">
            <Button type="submit" size="sm" busy={busy} busyLabel="Repricing holdings…">Reprice holdings</Button>
            {edited ? <p role="status" className="text-sm text-muted-foreground">The figures below are from the previous inputs.</p> : null}
          </div>
        </form>
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before repricing" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}
        {error ? <ErrorNotice error={error} title="The scenario could not run." onRetry={() => start(form)} /> : null}
        {result ? <Result scenario={result.value} /> : null}
      </CardContent>
    </Card>
  );
}
