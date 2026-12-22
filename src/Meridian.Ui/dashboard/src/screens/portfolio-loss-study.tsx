import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from "react";
import { TrendingDown } from "lucide-react";
import { useSearchParams } from "react-router-dom";
import { ChartCard, DivergingBars, TimeSeriesChart, divergingBarsHeight } from "@/components/charts";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ErrorNotice } from "@/components/ui/error-notice";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { studyHoldingsLosses } from "@/lib/api/holdings-loss-study.api";
import { formatAmountWithCode, formatNumber, formatPercent, pluralizeCount } from "@/lib/format";
import {
  CONFIDENCE_CHOICES,
  EMPTY_LOSS_STUDY_FORM,
  PORTFOLIO_LOSS_STUDY_SECTION_ID,
  PRICE_BASIS_CHOICES,
  SESSION_CHOICES,
  parseLossStudyForm,
  readLossStudyForm,
  writeLossStudyForm,
  type LossStudyForm
} from "@/screens/portfolio-loss-study.form";
import type { HoldingsLossDay, HoldingsLossHolding, HoldingsLossMeasure, HoldingsLossPriceBasis, HoldingsLossStudy } from "@/types/holdings-loss-study";

const CHART_ROWS = 12;
// Room the bar chart needs besides its bars: the two-series legend and the card's own plot inset.
const LEGEND_HEIGHT = 28;
const PLOT_PADDING = 24;

const BASIS_CHOICE_LABELS: Record<HoldingsLossPriceBasis, string> = {
  adjusted: "Adjusted for splits",
  "as-traded": "As traded",
  "as-stored": "As stored, adjusted or not"
};

const DECLARED_BASIS_LABELS: Record<string, string> = {
  Unknown: "adjustment not declared",
  Raw: "as traded",
  SplitAdjusted: "split-adjusted",
  DividendAdjusted: "dividend-adjusted",
  FullyAdjusted: "split- and dividend-adjusted"
};
const declaredBasis = (basis: string | null) => basis === null ? "" : DECLARED_BASIS_LABELS[basis] ?? basis;

const percent = (fraction: number, digits = 2) => formatPercent(fraction * 100, { maximumFractionDigits: digits });

/** The study's money formatter: its own currency, or a bare number when the book states none. */
function amounts(currency: string | null) {
  const signed = (value: number | null) => value === null ? "Not measured" : formatAmountWithCode(value, currency, { signed: true });
  const loss = (value: number) => value < 0 ? `Gain of ${formatAmountWithCode(-value, currency)}` : formatAmountWithCode(value, currency);
  const tick = (value: number) => formatNumber(value, { maximumFractionDigits: 0 });
  return { signed, loss, tick };
}

interface MeasureRow {
  id: string;
  label: string;
  read: (measure: HoldingsLossMeasure) => number;
}

function measureRows(confidence: number): MeasureRow[] {
  const tail = percent(1 - confidence);
  return [
    { id: "shortfall", label: `Average loss on the worst ${tail} of days (expected shortfall)`, read: measure => measure.expectedShortfall },
    { id: "var", label: `Smallest loss within that worst ${tail} (value at risk)`, read: measure => measure.valueAtRisk },
    { id: "worst", label: "Largest one-day loss", read: measure => measure.worstLoss },
    { id: "volatility", label: "Typical yearly swing (annualized volatility)", read: measure => measure.annualVolatility }
  ];
}

function Measures({ study }: { study: HoldingsLossStudy & { current: HoldingsLossMeasure } }) {
  const money = amounts(study.currency);
  const proposed = study.proposed;
  return (
    <DenseDataTable<MeasureRow>
      ariaLabel="Loss figures" rows={measureRows(study.confidence)} getRowId={row => row.id} emptyText="No figures."
      columns={[
        { id: "label", label: "Measure", rowHeader: true, render: row => row.label },
        { id: "now", label: "Holdings now", numeric: true, render: row => (
          <>
            {money.loss(row.read(study.current))}
            {row.id === "shortfall" && study.current.expectedShortfallOfPortfolio !== null
              ? <span className="block text-xs text-muted-foreground">{percent(study.current.expectedShortfallOfPortfolio)} of portfolio value</span> : null}
          </>
        ) },
        ...(proposed ? [
          { id: "after", label: "After the trades", numeric: true, render: (row: MeasureRow) => money.loss(row.read(proposed)) },
          { id: "change", label: "Change in loss", numeric: true, render: (row: MeasureRow) => money.signed(row.read(proposed) - row.read(study.current)) }
        ] : [])
      ]}
    />
  );
}

function DailyChanges({ study }: { study: HoldingsLossStudy & { current: HoldingsLossMeasure } }) {
  const money = amounts(study.currency);
  const { series, proposed, current } = study;
  const labels = useMemo(() => series.map(point => point.date), [series]);
  const lines = useMemo(() => [
    { label: "Holdings now", color: "var(--chart-primary)", points: series.map((point, index) => ({ index, value: point.change })) },
    ...(proposed ? [{ label: "After the trades", color: "var(--chart-crosshair)", dashed: true,
      points: series.map((point, index) => ({ index, value: point.proposedChange })) }] : [])
  ], [series, proposed]);
  return (
    <ChartCard height={220} title="Change in value on each past day"
      subtitle={`Today's holdings, ${study.from} to ${study.to}. Look for losses that come in runs: they are harder to trade out of.${proposed ? " The dashed line is after the trades." : ""}`}>
      <TimeSeriesChart
        ariaLabel="Change in value on each past day"
        ariaDescription={`${pluralizeCount(series.length, "day")}. Largest loss ${money.loss(current.worstLoss)} on ${current.worstDate}. The worst days are listed in the table below.`}
        labels={labels} series={lines} valueFmt={money.tick} rightGutter={120}
        thresholds={[{ label: "Average bad day", value: -current.expectedShortfall, color: "var(--chart-drawdown)" }]}
      />
    </ChartCard>
  );
}

function Contributions({ study }: { study: HoldingsLossStudy }) {
  const proposed = study.proposed !== null;
  const rows = useMemo(() => [...study.holdings].sort((a, b) =>
    (b.shortfallContribution ?? -Infinity) - (a.shortfallContribution ?? -Infinity) || a.symbol.localeCompare(b.symbol)), [study.holdings]);
  const drawn = rows.filter(row => row.shortfallContribution !== null)
    .sort((a, b) => Math.abs(b.shortfallContribution!) - Math.abs(a.shortfallContribution!)).slice(0, CHART_ROWS)
    .sort((a, b) => b.shortfallContribution! - a.shortfallContribution!);
  const measured = rows.filter(row => row.shortfallContribution !== null).length;
  return (
    <section aria-label="What drives the loss" className="grid min-w-0 gap-3">
      <ChartCard height={divergingBarsHeight(drawn.length, proposed ? 2 : 1) + (proposed ? LEGEND_HEIGHT : 0) + PLOT_PADDING} title="What drives the average bad day"
        subtitle={`Each holding's part; the parts add up to the average loss. A bar to the left softened the loss.${drawn.length < measured ? ` The ${drawn.length} largest of ${measured} are drawn.` : ""}`}>
        <DivergingBars ariaLabel="Part of the average bad day by holding" ariaDescription="The same figures are in the holdings table that follows."
          series={[
            { label: "Holdings now", color: "var(--chart-primary)" },
            ...(proposed ? [{ label: "After the trades", color: "var(--chart-crosshair)" }] : [])
          ]}
          rows={drawn.map((row, index) => {
            const values = [row.shortfallContribution, ...(proposed ? [row.proposedShortfallContribution] : [])];
            return { id: `${row.symbol}:${index}`, label: row.symbol, values, valueLabels: values.map(value => value === null ? "" : formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2 })) };
          })} />
      </ChartCard>
      <DenseDataTable<HoldingsLossHolding>
        ariaLabel="Holdings in the loss study" rows={rows} getRowId={row => `${row.symbol}:${study.holdings.indexOf(row)}`} emptyText="No holdings."
        columns={[
          { id: "symbol", label: "Symbol", rowHeader: true, render: row => row.symbol },
          { id: "value", label: "Value now", numeric: true, render: row => (
            <>
              {row.marketValue === null ? "No current value" : formatAmountWithCode(row.marketValue, study.currency)}
              {row.valuedAt === "stored-close" ? <span className="block text-xs text-muted-foreground">Close of {row.valuedOn}</span> : null}
            </>
          ) },
          ...(proposed ? [{ id: "after", label: "Value after", numeric: true, render: (row: HoldingsLossHolding) => row.proposedMarketValue === null ? "No current value" : formatAmountWithCode(row.proposedMarketValue, study.currency) }] : []),
          { id: "part", label: "Part of the loss", numeric: true, render: row => row.shortfallContribution === null ? "Not measured" : formatAmountWithCode(row.shortfallContribution, study.currency) },
          ...(proposed ? [{ id: "partAfter", label: "Part after", numeric: true, render: (row: HoldingsLossHolding) => row.proposedShortfallContribution === null ? "Not measured" : formatAmountWithCode(row.proposedShortfallContribution, study.currency) }] : []),
          { id: "source", label: "Price history", render: row => row.excluded
            ? <span><Badge variant="warning" className="mr-2">Left out</Badge>{row.excluded}</span>
            : `${row.source}, ${declaredBasis(row.priceBasis)}` }
        ]} />
    </section>
  );
}

function WorstDays({ study }: { study: HoldingsLossStudy }) {
  const money = amounts(study.currency);
  if (study.worstDays.length === 0) return <p className="text-sm">No past day in the window would have lost money on these holdings.</p>;
  return (
    <DenseDataTable<HoldingsLossDay>
      ariaLabel="Worst past days for these holdings" rows={study.worstDays} getRowId={day => day.date} emptyText="No losing days."
      columns={[
        { id: "date", label: "Past day", rowHeader: true, render: day => day.date },
        { id: "change", label: "Holdings now", numeric: true, render: day => money.signed(day.change) },
        ...(study.proposed ? [{ id: "after", label: "After the trades", numeric: true, render: (day: HoldingsLossDay) => money.signed(day.proposedChange) }] : []),
        { id: "moves", label: "What moved", render: day => [
          ...day.moves.map(move => `${move.symbol} ${percent(move.return)} (${money.signed(move.change)})`),
          ...(day.otherChange !== 0 ? [`all others ${money.signed(day.otherChange)}`] : [])
        ].join(", ") }
      ]} />
  );
}

function SourceCheck({ study, onChoose, chosen, busy }: { study: HoldingsLossStudy; onChoose: (source: string) => void; chosen: string; busy: boolean }) {
  const comparison = study.sourceComparison;
  if (!comparison) return null;
  const money = amounts(study.currency);
  if (comparison.unavailable) return <Callout tone="warning" title="The data providers could not be compared">{comparison.unavailable}</Callout>;
  return (
    <section aria-label="Does the data provider change the answer" className="space-y-2">
      <h4 className="text-sm font-semibold">Does the data provider change the answer?</h4>
      <p className="text-sm">
        {comparison.symbols.join(", ")} read from each provider in turn, over the {comparison.sessions} days they all have. Meridian does not choose between them.
        {comparison.leftOut.length > 0 ? ` Not compared: ${comparison.leftOut.join(", ")}.` : ""}
      </p>
      <DenseDataTable ariaLabel="Loss figures by data provider" rows={comparison.sources} getRowId={row => row.source} emptyText="No providers."
        columns={[
          { id: "source", label: "Provider", rowHeader: true, render: row => row.source },
          { id: "basis", label: "Prices", render: row => row.priceBases.map(declaredBasis).join(", ") },
          { id: "shortfall", label: "Average bad day", numeric: true, render: row => money.loss(row.measure.expectedShortfall) },
          { id: "var", label: "Value at risk", numeric: true, render: row => money.loss(row.measure.valueAtRisk) },
          { id: "worst", label: "Largest loss", numeric: true, render: row => `${money.loss(row.measure.worstLoss)} (${row.measure.worstDate})` },
          { id: "use", label: "Read this one", render: row => row.source.toLowerCase() === chosen.toLowerCase() ? "In use"
            : <Button type="button" variant="outline" size="sm" disabled={busy} aria-label={`Study with ${row.source} prices`} onClick={() => onChoose(row.source)}>Use</Button> }
        ]} />
      {new Set(comparison.sources.map(row => row.priceBases.join())).size > 1
        ? <p className="text-sm">These providers adjust prices differently, so they can differ on dividend days without either being wrong.</p> : null}
      <p className="text-sm">
        {comparison.widestDate === null
          ? "The providers agree on every day compared."
          : `They differ most on ${comparison.widestDate}, by ${formatAmountWithCode(comparison.widestDifference, study.currency)}, mainly on ${comparison.widestSymbol}: ${comparison.sources.map((row, index) => `${row.source} ${percent(comparison.widestReturns[index] ?? 0)}`).join(", ")}.`}
      </p>
    </section>
  );
}

function Result({ study, chosen, busy, onChoose }: { study: HoldingsLossStudy; chosen: string; busy: boolean; onChoose: (source: string) => void }) {
  const { current } = study;
  const left = study.holdings.filter(row => row.excluded && row.quantity !== 0);
  return (
    <section aria-label="Loss study" className="grid min-w-0 gap-4">
      <div role="status" className="space-y-1 rounded-md border p-3 text-sm">
        <p className="flex flex-wrap items-center gap-2">
          {study.status === "unavailable" ? <Badge variant="warning">No figure</Badge> : null}
          {study.status === "partial" ? <Badge variant="warning">{left.length} left out</Badge> : null}
          {study.reading === "small-sample" ? <Badge variant="warning">Few bad days to go on</Badge> : null}
          <span>{study.summary}</span>
        </p>
        {current ? (
          <p className="text-xs text-muted-foreground">
            {study.from} to {study.to}. The averages rest on {formatNumber(study.tailSessions, { maximumFractionDigits: 1 })} days.
            {study.sessions + study.skippedSessions < study.requestedSessions ? ` You asked for ${study.requestedSessions} days; stored history covers ${study.sessions + study.skippedSessions}.` : ""}
            {study.skippedSessions > 0 ? ` ${pluralizeCount(study.skippedSessions, "day")} skipped because a holding had no close.` : ""}
            {study.currency === null ? " The book does not state its currency." : ""}
          </p>
        ) : null}
        {study.status === "partial" ? (
          <p>
            {study.coveredGrossShare !== null ? `The figures cover ${percent(study.coveredGrossShare, 1)} of gross holdings by value. ` : ""}
            They say nothing about {left.map(row => row.symbol).join(", ")}, which could make the loss larger or smaller.
          </p>
        ) : null}
      </div>
      {study.proposalUnavailable ? <Callout tone="warning" title="The trades were not included">{study.proposalUnavailable}</Callout> : null}
      {study.checks.length > 0 ? (
        <Callout tone="warning" title="Check these before relying on the figures">
          <ul className="list-disc space-y-1 pl-5">{study.checks.map(check => <li key={check}>{check}</li>)}</ul>
        </Callout>
      ) : null}
      {current ? (
        <>
          <Measures study={{ ...study, current }} />
          <DailyChanges study={{ ...study, current }} />
        </>
      ) : null}
      <SourceCheck study={study} chosen={chosen} busy={busy} onChoose={onChoose} />
      {current ? <Contributions study={study} /> : study.holdings.length > 0 ? (
        <ul aria-label="Why holdings were left out" className="list-disc space-y-1 pl-5 text-sm">
          {study.holdings.filter(row => row.excluded).map((row, index) => <li key={`${row.symbol}:${index}`}><span className="font-medium">{row.symbol}:</span> {row.excluded}</li>)}
        </ul>
      ) : null}
      {current ? (
        <section aria-label="Worst past days" className="space-y-2">
          <h4 className="text-sm font-semibold">Worst past days</h4>
          <WorstDays study={study} />
        </section>
      ) : null}
      <TechnicalDetails label="What this does and does not say">
        <ul className="list-disc space-y-1 pl-5 text-sm">{study.limitations.map(item => <li key={item}>{item}</li>)}</ul>
        {study.inputDigest ? <p className="mt-2 break-all text-xs text-muted-foreground">Inputs SHA-256 {study.inputDigest}. Two studies with this value read the same holdings, values and price moves.</p> : null}
      </TechnicalDetails>
    </section>
  );
}

/**
 * Replays stored daily price moves on the current holdings: how bad the worst past days would have
 * been, what caused it, whether the data provider changes the answer, and what a trade would do to
 * it. It reads only; no order is created. The inputs live in the address, so a study reopens.
 */
export function PortfolioLossStudyPanel() {
  const [searchParams, setSearchParams] = useSearchParams();
  const fundAccountId = searchParams.get("fundAccountId") ?? searchParams.get("accountId");
  const [form, setForm] = useState<LossStudyForm>(() => readLossStudyForm(searchParams) ?? EMPTY_LOSS_STUDY_FORM);
  const [problems, setProblems] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [result, setResult] = useState<{ study: HoldingsLossStudy; form: LossStudyForm } | null>(null);
  const request = useRef<AbortController | null>(null);

  const run = useCallback((next: LossStudyForm) => {
    request.current?.abort();
    setError(null);
    const parsed = parseLossStudyForm(next);
    if (parsed.ok === false) {
      setProblems(parsed.problems);
      setResult(null);
      setBusy(false);
      return false;
    }
    setProblems([]);
    setBusy(true);
    const controller = new AbortController();
    request.current = controller;
    studyHoldingsLosses(parsed.request, fundAccountId, { signal: controller.signal })
      .then(study => {
        if (controller.signal.aborted) return;
        setResult({ study, form: next });
        setBusy(false);
      })
      .catch(cause => {
        if (controller.signal.aborted) return;
        setResult(null);
        setError(cause);
        setBusy(false);
      });
    return true;
  }, [fundAccountId]);

  // Open the study an address names, again when navigation names another, and again when the account
  // changes: figures for one account must not stay on screen under another. A study started here
  // writes its own address, which must not start it twice.
  const asked = readLossStudyForm(searchParams);
  const askedKey = asked ? JSON.stringify(asked) : "";
  const started = useRef<{ key: string; run: typeof run } | null>(null);
  useEffect(() => {
    if (started.current?.key === askedKey && started.current.run === run) return;
    started.current = { key: askedKey, run };
    request.current?.abort();
    setResult(null);
    setError(null);
    setProblems([]);
    setBusy(false);
    const next = askedKey ? JSON.parse(askedKey) as LossStudyForm : null;
    setForm(next ?? EMPTY_LOSS_STUDY_FORM);
    if (next) run(next);
  }, [askedKey, run]);
  useEffect(() => () => {
    request.current?.abort();
    started.current = null;
  }, []);

  function start(next: LossStudyForm) {
    setForm(next);
    if (!run(next)) return;
    const address = writeLossStudyForm(searchParams, next);
    started.current = { key: JSON.stringify(readLossStudyForm(address)), run };
    setSearchParams(address, { replace: true, preventScrollReset: true });
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    start(form);
  }

  const set = (key: keyof LossStudyForm) => (event: { target: { value: string } }) =>
    setForm(current => ({ ...current, [key]: event.target.value }));
  const sources = [...new Set([...(result?.study.holdings.filter(row => row.storedSources.length > 1).flatMap(row => row.storedSources) ?? []), ...(form.barSource ? [form.barSource] : [])])].sort();
  const edited = result !== null && JSON.stringify(result.form) !== JSON.stringify(form);

  return (
    <Card id={PORTFOLIO_LOSS_STUDY_SECTION_ID} className="panel-surface min-w-0 scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <TrendingDown className="h-4 w-4 text-primary" aria-hidden="true" />
          Losses on past market days
        </CardTitle>
        <CardDescription>
          See what your current holdings would have lost on the worst days in your stored price history, which holdings caused it,
          and how a trade would change it. Nothing is ordered or saved.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <form aria-label="Loss study inputs" onSubmit={submit} className="space-y-3">
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
            <label className="grid gap-1 text-sm">
              Past days
              <Select value={form.sessions} onChange={set("sessions")}>
                {SESSION_CHOICES.map(value => <option key={value} value={value}>{formatNumber(Number(value))}</option>)}
              </Select>
            </label>
            <label className="grid gap-1 text-sm">
              Look at the worst
              <Select value={form.confidence} onChange={set("confidence")}>
                {CONFIDENCE_CHOICES.map(value => <option key={value} value={value}>{percent(1 - Number(value))} of days</option>)}
              </Select>
            </label>
            <label className="grid gap-1 text-sm">
              Closing prices
              <Select value={form.priceBasis} onChange={set("priceBasis")}>
                {PRICE_BASIS_CHOICES.map(value => <option key={value} value={value}>{BASIS_CHOICE_LABELS[value]}</option>)}
              </Select>
            </label>
            {sources.length > 0 ? (
              <label className="grid gap-1 text-sm">
                Provider, where several are stored
                <Select value={form.barSource} onChange={set("barSource")}>
                  <option value="">Choose a provider</option>
                  {sources.map(source => <option key={source} value={source}>{source}</option>)}
                </Select>
              </label>
            ) : null}
          </div>
          <label className="grid gap-1 text-sm">
            Trades to try (optional): symbol and quantity, minus to sell
            <Input value={form.trades} onChange={set("trades")} placeholder="AAPL -50, MSFT 20" autoComplete="off" />
          </label>
          <div className="flex flex-wrap items-center gap-3">
            <Button type="submit" size="sm" busy={busy} busyLabel="Reading price history…">Study holdings</Button>
            {edited ? <p role="status" className="text-sm text-muted-foreground">The figures below are from the previous inputs.</p> : null}
          </div>
        </form>
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before studying" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}
        {error ? <ErrorNotice error={error} title="The loss study could not run." onRetry={() => start(form)} /> : null}
        {result ? <Result study={result.study} chosen={result.form.barSource} busy={busy} onChoose={source => start({ ...form, barSource: source })} /> : null}
      </CardContent>
    </Card>
  );
}
