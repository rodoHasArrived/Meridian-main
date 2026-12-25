import { useMemo, type FormEvent } from "react";
import { Link, useLocation } from "react-router-dom";
import { History } from "lucide-react";
import { ChartCard, TimeSeriesChart, type TimeSeriesMarker } from "@/components/charts";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ErrorNotice } from "@/components/ui/error-notice";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { replayHoldingsPeriod } from "@/lib/api/holdings-period-replay.api";
import { formatAmountWithCode, formatNumber, formatPercent, pluralizeCount } from "@/lib/format";
import { BASIS_CHOICE_LABELS, declaredBasis } from "@/screens/portfolio-price-basis";
import { PRICE_BASIS_CHOICES } from "@/screens/portfolio-loss-study.form";
import {
  EMPTY_PERIOD_REPLAY_FORM,
  KNOWN_PERIODS,
  PORTFOLIO_PERIOD_REPLAY_SECTION_ID,
  SEARCH_CHOICES,
  STRETCH_CHOICES,
  parsePeriodReplayForm,
  periodChoice,
  readPeriodReplayForm,
  scenarioHrefForReplay,
  withPeriodChoice,
  writePeriodReplayForm,
  type PeriodReplayForm
} from "@/screens/portfolio-period-replay.form";
import { useAddressedStudy } from "@/hooks/use-addressed-study";
import type { HoldingsPeriodReplay, HoldingsReplayHolding, HoldingsReplayMeasure, HoldingsReplayStretch } from "@/types/holdings-period-replay";

const percent = (fraction: number | null, digits = 1) => fraction === null ? "Not available" : formatPercent(fraction * 100, { maximumFractionDigits: digits, signed: true });
const signed = (value: number | null, currency: string | null) => value === null ? "Not measured" : formatAmountWithCode(value, currency, { signed: true });

type Replayed = HoldingsPeriodReplay & { current: HoldingsReplayMeasure };

interface MeasureRow {
  id: string;
  label: string;
  read: (measure: HoldingsReplayMeasure) => { value: string; note?: string | null };
}

function Measures({ replay }: { replay: Replayed }) {
  const { current, proposed, currency } = replay;
  const share = (fraction: number | null) => fraction === null ? null : `${percent(fraction)} of portfolio value`;
  const rows: MeasureRow[] = [
    { id: "end", label: "Change by the end", read: measure => ({ value: signed(measure.endChange, currency), note: share(measure.endOfPortfolio) }) },
    { id: "worst", label: "Lowest point against today", read: measure => measure.worstDate === null
      ? { value: "Never below today's value" }
      : { value: signed(measure.worstChange, currency), note: [share(measure.worstOfPortfolio), `on ${measure.worstDate}`].filter(Boolean).join(", ") } },
    { id: "fall", label: "Largest fall from a high point", read: measure => measure.fallTo === null
      ? { value: "None" }
      : { value: formatAmountWithCode(measure.largestFall, currency), note: `${measure.fallFrom} to ${measure.fallTo}` } },
    { id: "recovered", label: "Back at today's value", read: measure => ({
      value: measure.worstDate === null ? "Not needed" : measure.recoveredOn ?? "Not within the period" }) }
  ];
  const cell = (measure: HoldingsReplayMeasure, row: MeasureRow) => {
    const { value, note } = row.read(measure);
    return <>{value}{note ? <span className="block text-xs text-muted-foreground">{note}</span> : null}</>;
  };
  return (
    <DenseDataTable<MeasureRow>
      ariaLabel="Replay figures" rows={rows} getRowId={row => row.id} emptyText="No figures."
      columns={[
        { id: "label", label: "Measure", rowHeader: true, render: row => row.label },
        { id: "now", label: "Holdings now", numeric: true, render: row => cell(current, row) },
        ...(proposed ? [{ id: "after", label: "After the trades", numeric: true, render: (row: MeasureRow) => cell(proposed, row) }] : [])
      ]} />
  );
}

function PathChart({ replay }: { replay: Replayed }) {
  const { path, proposed, current, currency } = replay;
  const labels = useMemo(() => path.map(point => point.date), [path]);
  const lines = useMemo(() => [
    { label: "Holdings now", color: "var(--chart-primary)", points: path.map((point, index) => ({ index, value: point.change })) },
    ...(proposed ? [{ label: "After the trades", color: "var(--chart-crosshair)", dashed: true, points: path.map((point, index) => ({ index, value: point.proposedChange })) }] : [])
  ], [path, proposed]);
  const accessibleData = useMemo(() => ({
    columns: ["Date", "Holdings now", ...(proposed ? ["After the trades"] : [])],
    rows: path.map(point => [point.date, signed(point.change, currency), ...(proposed ? [signed(point.proposedChange, currency)] : [])])
  }), [path, proposed, currency]);
  const low = current.worstDate === null ? -1 : labels.indexOf(current.worstDate);
  const markers: TimeSeriesMarker[] = low < 0 ? [] : [{
    id: "low", index: low, value: current.worstChange, shape: "down", color: "var(--chart-drawdown)", title: `Lowest point ${signed(current.worstChange, currency)} on ${current.worstDate}`
  }];
  return (
    <ChartCard height={240} title={`Change in value through the period${currency ? ` (${currency})` : ""}`}
      subtitle={`Today's holdings, moved as prices moved from ${replay.from} to ${replay.to}.${low < 0 ? "" : " The triangle marks the lowest point."}${proposed ? " The dashed line is after the trades." : ""}`}>
      <TimeSeriesChart ariaLabel="Change in value through the period"
        ariaDescription={`${pluralizeCount(path.length, "date")}. Ends at ${signed(current.endChange, currency)}.${current.worstDate ? ` Lowest at ${signed(current.worstChange, currency)} on ${current.worstDate}.` : ""} The same figures are in the table above.`}
        accessibleData={accessibleData}
        labels={labels} series={lines} markers={markers} rightGutter={100} valueFmt={value => formatNumber(value, { maximumFractionDigits: 0 })}
        thresholds={[{ label: "Today's value", value: 0, color: "var(--chart-axis)" }]} />
    </ChartCard>
  );
}

function Stretches({ replay, busy, onReplay }: { replay: HoldingsPeriodReplay; busy: boolean; onReplay: (stretch: HoldingsReplayStretch) => void }) {
  const { search, currency } = replay;
  if (!search || (search.worst.length === 0 && !search.worstAfterTrades)) return null;
  const after = search.worstAfterTrades;
  const moved = after && !search.worst.some(stretch => stretch.from === after.from && stretch.to === after.to);
  const rows = moved ? [...search.worst, after] : search.worst;
  return (
    <section aria-label="Costliest stretches" className="space-y-2">
      <h4 className="text-sm font-semibold">Costliest {search.stretchSessions}-day stretches</h4>
      <DenseDataTable<HoldingsReplayStretch>
        ariaLabel="Costliest stretches for these holdings" rows={rows} getRowId={row => `${row.from}:${row.to}`} emptyText="No losing stretch."
        columns={[
          { id: "period", label: "Period", rowHeader: true, render: row => (
            <>{row.from} to {row.to}{row === after ? <span className="block text-xs text-muted-foreground">Costliest after the trades</span> : null}</>
          ) },
          { id: "change", label: "Holdings now", numeric: true, render: row => (
            <>{signed(row.change, currency)}{row.ofPortfolio !== null ? <span className="block text-xs text-muted-foreground">{percent(row.ofPortfolio)} of portfolio value</span> : null}</>
          ) },
          ...(rows.some(row => row.proposedChange !== null) ? [{ id: "after", label: "After the trades", numeric: true, render: (row: HoldingsReplayStretch) => signed(row.proposedChange, currency) }] : []),
          { id: "main", label: "Largest loss", render: row => row.mainSymbol ? `${row.mainSymbol} (${signed(row.mainChange, currency)})` : "" },
          { id: "open", label: "Path", render: row => row.from === replay.from && row.to === replay.to ? "Shown below"
            : <Button type="button" variant="outline" size="sm" disabled={busy} aria-label={`Replay ${row.from} to ${row.to}`} onClick={() => onReplay(row)}>Replay</Button> }
        ]} />
      <p className="text-sm text-muted-foreground">
        {formatNumber(search.compared)} stretches compared from {search.from} to {search.to}, by the change from first close to last. Those listed do not overlap.
        {moved && search.worst.length > 0 ? " The trades move the costliest stretch to a different period." : ""}
        {replay.status === "partial" ? " Replaying one can include a holding that was left out here for lack of earlier history." : ""}
      </p>
    </section>
  );
}

function Holdings({ replay }: { replay: HoldingsPeriodReplay }) {
  const { holdings, currency } = replay;
  const proposed = replay.proposed !== null;
  const worst = replay.current?.worstDate ?? null;
  const rows = useMemo(() => [...holdings].sort((a, b) => (a.change ?? Infinity) - (b.change ?? Infinity) || a.symbol.localeCompare(b.symbol)), [holdings]);
  const how = (row: HoldingsReplayHolding) => {
    if (row.excluded) return <span><Badge variant="warning" className="mr-2">Left out</Badge>{row.excluded}</span>;
    const follows = row.kind === "option" ? `Option on ${row.underlying}. ` : "";
    const other = row.sourceMoves.filter(move => move.source !== row.source);
    return (
      <span>
        {row.standIn ? <Badge variant="outline" className="mr-2">Moved like {row.standIn}</Badge> : null}
        {follows}{row.source}, {declaredBasis(row.priceBasis)}.
        {row.expiresOn ? " Expires during the period and keeps its exercise value." : ""}
        {other.length > 0 ? ` Other providers: ${other.map(move => `${move.source} ${percent(move.return)}`).join(", ")}.` : ""}
      </span>
    );
  };
  return (
    <DenseDataTable<HoldingsReplayHolding>
      ariaLabel="Holdings in the replay" rows={rows} getRowId={row => `${row.symbol}:${holdings.indexOf(row)}`} emptyText="No holdings."
      columns={[
        { id: "symbol", label: "Symbol", rowHeader: true, render: row => row.symbol },
        { id: "value", label: "Value now", numeric: true, render: row => row.marketValue === null ? "No current value" : formatAmountWithCode(row.marketValue, currency) },
        { id: "move", label: "Price move", numeric: true, render: row => row.periodReturn === null ? "" : percent(row.periodReturn) },
        { id: "change", label: "Change by the end", numeric: true, render: row => signed(row.change, currency) },
        ...(worst && worst !== replay.to ? [{ id: "worst", label: "At the lowest point", numeric: true, render: (row: HoldingsReplayHolding) => signed(row.changeAtWorst, currency) }] : []),
        ...(proposed ? [
          { id: "quantity", label: "Quantity after", numeric: true, render: (row: HoldingsReplayHolding) => formatNumber(row.proposedQuantity, { maximumFractionDigits: 8 }) },
          { id: "after", label: "Change after", numeric: true, render: (row: HoldingsReplayHolding) => signed(row.proposedChange, currency) }
        ] : []),
        { id: "how", label: "Price history", render: how }
      ]} />
  );
}

function Continue({ replay, form }: { replay: Replayed; form: PeriodReplayForm }) {
  const { search } = useLocation();
  const params = new URLSearchParams(search);
  const links = [
    { href: scenarioHrefForReplay(replay, "end", form, params), text: "the moves by the end" },
    ...(replay.current.worstDate && replay.current.worstDate !== replay.to ? [{ href: scenarioHrefForReplay(replay, "worst", form, params), text: "the moves at the lowest point" }] : [])
  ].filter((link): link is { href: string; text: string } => link.href !== null);
  if (links.length === 0) return null;
  return (
    <p className="text-sm">
      To see each cause, or change a move, open{" "}
      {links.map((link, index) => (
        <span key={link.text}>{index > 0 ? " or " : ""}<Link className="font-medium underline underline-offset-4" to={link.href}>{link.text}</Link></span>
      ))}{" "}
      in Moves I choose.
    </p>
  );
}

function Result({ replay, form, busy, onReplay }: { replay: HoldingsPeriodReplay; form: PeriodReplayForm; busy: boolean; onReplay: (stretch: HoldingsReplayStretch) => void }) {
  const { current } = replay;
  const left = replay.holdings.filter(row => row.excluded && row.quantity !== 0);
  const noHistory = left.filter(row => row.leftOut === "history");
  return (
    <section aria-label="Period replay" className="grid min-w-0 grid-cols-[minmax(0,1fr)] gap-4">
      <div role="status" className="space-y-1 rounded-md border p-3 text-sm">
        <p className="flex flex-wrap items-center gap-2">
          <Badge variant="outline">Hypothetical</Badge>
          {replay.status === "unavailable" ? <Badge variant="warning">No figure</Badge> : null}
          {replay.status === "partial" ? <Badge variant="warning">{left.length} left out</Badge> : null}
          <span>{replay.summary}</span>
        </p>
        {current ? (
          <p className="text-xs text-muted-foreground">
            {pluralizeCount(replay.sessions, "price move")} replayed.
            {replay.skippedSessions > 0 ? ` ${pluralizeCount(replay.skippedSessions, "date")} not shown because a holding had no close.` : ""}
            {replay.currency === null ? " The book does not state its currency." : ""}
          </p>
        ) : null}
        {replay.status === "partial" ? (
          <p>
            {replay.coveredGrossShare !== null ? `The figures cover ${formatPercent(replay.coveredGrossShare * 100, { maximumFractionDigits: 1 })} of gross holdings by value. ` : ""}
            They say nothing about {left.map(row => row.symbol).join(", ")}, which could make the loss larger or smaller.
          </p>
        ) : null}
        {noHistory.length > 0 ? (
          <p>To include {noHistory.map(row => row.symbol).join(", ")}, backfill the period or enter a stand-in: a symbol with history that you expect to move alike.</p>
        ) : null}
      </div>
      {replay.proposalUnavailable ? <Callout tone="warning" title="The trades were not included">{replay.proposalUnavailable}</Callout> : null}
      {replay.checks.length > 0 ? (
        <Callout tone="warning" title="Check these before relying on the figures">
          <ul className="list-disc space-y-1 pl-5">{replay.checks.map(check => <li key={check}>{check}</li>)}</ul>
        </Callout>
      ) : null}
      <Stretches replay={replay} busy={busy} onReplay={onReplay} />
      {current ? (
        <>
          <Measures replay={{ ...replay, current }} />
          <PathChart replay={{ ...replay, current }} />
          <Continue replay={{ ...replay, current }} form={form} />
        </>
      ) : null}
      {replay.holdings.length > 0 ? <Holdings replay={replay} /> : null}
      {replay.methodology.length + replay.limitations.length > 0 ? (
        <TechnicalDetails label="How this is worked out, and what it leaves out">
          <ul className="list-disc space-y-1 pl-5 text-sm">{[...replay.methodology, ...replay.limitations].map(item => <li key={item}>{item}</li>)}</ul>
          {replay.inputDigest ? <p className="mt-2 break-all text-xs text-muted-foreground">Inputs SHA-256 {replay.inputDigest} ({replay.modelVersion}). Two results with this value used the same holdings, prices, history and assumptions.</p> : null}
        </TechnicalDetails>
      ) : null}
    </section>
  );
}

const PERIOD_REPLAY = {
  empty: EMPTY_PERIOD_REPLAY_FORM,
  read: readPeriodReplayForm,
  write: writePeriodReplayForm,
  parse: parsePeriodReplayForm,
  send: replayHoldingsPeriod
};

/**
 * Carries the current holdings, options included, through a past period's price moves: where they
 * would end, how low they would go first, and which holdings caused it. It can also find the stretch
 * of stored history that would have cost these holdings the most. It reads only; no order is
 * created. The inputs live in the address, so a replay reopens.
 */
export function PortfolioPeriodReplayPanel({ shown = true }: { shown?: boolean }) {
  const { form, setForm, problems, busy, error, result, start, edited } = useAddressedStudy(PERIOD_REPLAY, shown);

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    start(form);
  }

  const set = (key: keyof PeriodReplayForm) => (event: { target: { value: string } }) =>
    setForm(current => ({ ...current, [key]: event.target.value }));
  const sources = [...new Set([...(result?.value.holdings.filter(row => row.storedSources.length > 1).flatMap(row => row.storedSources) ?? []), ...(form.barSource ? [form.barSource] : [])])].sort();

  return (
    <Card id={PORTFOLIO_PERIOD_REPLAY_SECTION_ID} className="panel-surface min-w-0 scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <History className="h-4 w-4 text-primary" aria-hidden="true" />
          Replay a past period
        </CardTitle>
        <CardDescription>
          See what your current holdings, options included, would do if a past period happened again: how low they would go, where they would end,
          and which stretch of stored history would have cost them the most. Nothing is ordered or saved.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <form aria-label="Period replay inputs" onSubmit={submit} className="space-y-3">
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
            <label className="grid gap-1 text-sm">
              Period
              <Select value={periodChoice(form)} onChange={event => setForm(current => withPeriodChoice(current, event.target.value))}>
                <option value="worst">Find the costliest stretch</option>
                {KNOWN_PERIODS.map(period => <option key={period.id} value={period.id}>{period.label}</option>)}
                <option value="dates">Two dates I choose</option>
              </Select>
            </label>
            {form.mode === "worst" ? (
              <>
                <label className="grid gap-1 text-sm">
                  Length of the stretch
                  <Select value={form.stretch} onChange={set("stretch")}>
                    {STRETCH_CHOICES.map(choice => <option key={choice.value} value={choice.value}>{choice.label}</option>)}
                  </Select>
                </label>
                <label className="grid gap-1 text-sm">
                  Past days to look through
                  <Select value={form.search} onChange={set("search")}>
                    {SEARCH_CHOICES.map(value => <option key={value} value={value}>{formatNumber(Number(value))}</option>)}
                  </Select>
                </label>
              </>
            ) : (
              <>
                <label className="grid gap-1 text-sm">First date<Input type="date" value={form.from} onChange={set("from")} /></label>
                <label className="grid gap-1 text-sm">Last date<Input type="date" value={form.to} onChange={set("to")} /></label>
              </>
            )}
            <label className="grid gap-1 text-sm">
              Closing prices
              <Select value={form.priceBasis} onChange={set("priceBasis")}>
                {PRICE_BASIS_CHOICES.map(value => <option key={value} value={value}>{BASIS_CHOICE_LABELS[value]}</option>)}
              </Select>
            </label>
            <label className="grid gap-1 text-sm">Option volatility change (points)<Input value={form.volatility} onChange={set("volatility")} autoComplete="off" /></label>
            <label className="grid gap-1 text-sm">Interest rate for options now (%)<Input value={form.optionRate} onChange={set("optionRate")} autoComplete="off" /></label>
            <label className="grid gap-1 text-sm">Dividend yield for options (%)<Input value={form.dividendYield} onChange={set("dividendYield")} autoComplete="off" /></label>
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
          <div className="grid gap-3 lg:grid-cols-2">
            <label className="grid gap-1 text-sm">
              Stand-ins for missing history (optional): symbol, then the one it moves like
              <Input value={form.standIns} onChange={set("standIns")} placeholder="ABNB QQQ, SPX SPY" autoComplete="off" />
            </label>
            <label className="grid gap-1 text-sm">
              Trades to try (optional): symbol and quantity, minus to sell
              <Input value={form.trades} onChange={set("trades")} placeholder="AAPL -50, SPY270618P00500000 2" autoComplete="off" />
            </label>
          </div>
          {form.mode === "dates" && !["worst", "dates"].includes(periodChoice(form))
            ? <p className="text-xs text-muted-foreground">These dates are the S&amp;P 500&apos;s closing high and the low that followed. Your holdings may have turned on other days.</p> : null}
          <div className="flex flex-wrap items-center gap-3">
            <Button type="submit" size="sm" busy={busy} busyLabel="Replaying price history…">Replay holdings</Button>
            {edited ? <p role="status" className="text-sm text-muted-foreground">The figures below are from the previous inputs.</p> : null}
          </div>
        </form>
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before replaying" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}
        {error ? <ErrorNotice error={error} title="The replay could not run." onRetry={() => start(form)} /> : null}
        {result ? (
          <Result replay={result.value} form={result.form} busy={busy}
            onReplay={stretch => start({ ...result.form, mode: "dates", from: stretch.from, to: stretch.to })} />
        ) : null}
      </CardContent>
    </Card>
  );
}
