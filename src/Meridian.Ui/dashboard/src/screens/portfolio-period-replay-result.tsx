import { useMemo } from "react";
import { Link, useLocation } from "react-router-dom";
import { ChartCard, TimeSeriesChart, type TimeSeriesMarker } from "@/components/charts";
import { FinancialValue } from "@/components/meridian/financial-value";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { formatAmountWithCode, formatNumber, formatPercent, pluralizeCount } from "@/lib/format";
import { declaredBasis } from "@/screens/portfolio-price-basis";
import { scenarioHrefForReplay, type PeriodReplayForm } from "@/screens/portfolio-period-replay.form";
import type { HoldingsPeriodReplay, HoldingsReplayHolding, HoldingsReplayMeasure, HoldingsReplayStretch } from "@/types/holdings-period-replay";

const percent = (fraction: number | null, digits = 1) => fraction === null ? "Not available" : formatPercent(fraction * 100, { maximumFractionDigits: digits, signed: true });
const signed = (value: number | null, currency: string | null) => value === null ? "Not measured" : formatAmountWithCode(value, currency, { signed: true });

type Replayed = HoldingsPeriodReplay & { current: HoldingsReplayMeasure };

interface MeasureRow {
  id: string;
  label: string;
  read: (measure: HoldingsReplayMeasure) => { value: string; note?: string | null };
}

/** What the replay started from: today's holdings, or those of the day it was kept. */
interface Start { holdings: string; value: string; whose: string; from: string; line: string }
const NOW: Start = { holdings: "Holdings now", value: "Value now", whose: "Today's holdings", from: "today", line: "Today's value" };
const THEN: Start = { holdings: "Holdings then", value: "Value then", whose: "The kept holdings", from: "the start", line: "Value at the start" };

function Measures({ replay, start }: { replay: Replayed; start: Start }) {
  const { current, proposed, currency } = replay;
  const share = (fraction: number | null) => fraction === null ? null : `${percent(fraction)} of portfolio value`;
  const rows: MeasureRow[] = [
    { id: "end", label: "Change by the end", read: measure => ({ value: signed(measure.endChange, currency), note: share(measure.endOfPortfolio) }) },
    { id: "worst", label: `Lowest point against ${start.from}`, read: measure => measure.worstDate === null
      ? { value: `Never below ${start.line.toLowerCase()}` }
      : { value: signed(measure.worstChange, currency), note: [share(measure.worstOfPortfolio), `on ${measure.worstDate}`].filter(Boolean).join(", ") } },
    { id: "fall", label: "Largest fall from a high point", read: measure => measure.fallTo === null
      ? { value: "None" }
      : { value: formatAmountWithCode(measure.largestFall, currency), note: `${measure.fallFrom} to ${measure.fallTo}` } },
    { id: "recovered", label: `Back at ${start.line.toLowerCase()}`, read: measure => ({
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
        { id: "now", label: start.holdings, numeric: true, render: row => cell(current, row) },
        ...(proposed ? [{ id: "after", label: "After the trades", numeric: true, render: (row: MeasureRow) => cell(proposed, row) }] : [])
      ]} />
  );
}

function PathChart({ replay, start }: { replay: Replayed; start: Start }) {
  const { path, proposed, current, currency } = replay;
  const labels = useMemo(() => path.map(point => point.date), [path]);
  const lines = useMemo(() => [
    { label: start.holdings, color: "var(--chart-primary)", points: path.map((point, index) => ({ index, value: point.change })) },
    ...(proposed ? [{ label: "After the trades", color: "var(--chart-crosshair)", dashed: true, points: path.map((point, index) => ({ index, value: point.proposedChange })) }] : [])
  ], [path, proposed, start]);
  const accessibleData = useMemo(() => ({
    columns: ["Date", start.holdings, ...(proposed ? ["After the trades"] : [])],
    rows: path.map(point => [point.date, signed(point.change, currency), ...(proposed ? [signed(point.proposedChange, currency)] : [])])
  }), [path, proposed, currency, start]);
  const low = current.worstDate === null ? -1 : labels.indexOf(current.worstDate);
  const markers: TimeSeriesMarker[] = low < 0 ? [] : [{
    id: "low", index: low, value: current.worstChange, shape: "down", color: "var(--chart-drawdown)", title: `Lowest point ${signed(current.worstChange, currency)} on ${current.worstDate}`
  }];
  return (
    <ChartCard height={240} title={`Change in value through the period${currency ? ` (${currency})` : ""}`}
      subtitle={`${start.whose}, moved as prices moved from ${replay.from} to ${replay.to}.${low < 0 ? "" : " The triangle marks the lowest point."}${proposed ? " The dashed line is after the trades." : ""}`}>
      <TimeSeriesChart ariaLabel="Change in value through the period"
        ariaDescription={`${pluralizeCount(path.length, "date")}. Ends at ${signed(current.endChange, currency)}.${current.worstDate ? ` Lowest at ${signed(current.worstChange, currency)} on ${current.worstDate}.` : ""} The same figures are in the table above.`}
        accessibleData={accessibleData}
        labels={labels} series={lines} markers={markers} rightGutter={100} valueFmt={value => formatNumber(value, { maximumFractionDigits: 0 })}
        thresholds={[{ label: start.line, value: 0, color: "var(--chart-axis)" }]} />
    </ChartCard>
  );
}

function Stretches({ replay, start, live }: { replay: HoldingsPeriodReplay; start: Start; live?: { busy: boolean; onReplay: (stretch: HoldingsReplayStretch) => void } }) {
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
          { id: "change", label: start.holdings, numeric: true, render: row => (
            <>{signed(row.change, currency)}{row.ofPortfolio !== null ? <span className="block text-xs text-muted-foreground">{percent(row.ofPortfolio)} of portfolio value</span> : null}</>
          ) },
          ...(rows.some(row => row.proposedChange !== null) ? [{ id: "after", label: "After the trades", numeric: true, render: (row: HoldingsReplayStretch) => signed(row.proposedChange, currency) }] : []),
          { id: "main", label: "Largest loss", render: row => row.mainSymbol ? `${row.mainSymbol} (${signed(row.mainChange, currency)})` : "" },
          { id: "open", label: "Path", render: row => row.from === replay.from && row.to === replay.to ? "Shown below"
            : live ? <Button type="button" variant="outline" size="sm" disabled={live.busy} aria-label={`Replay ${row.from} to ${row.to}`} onClick={() => live.onReplay(row)}>Replay</Button> : "Not kept" }
        ]} />
      <p className="text-sm text-muted-foreground">
        {formatNumber(search.compared)} stretches compared from {search.from} to {search.to}, by the change from first close to last. Those listed do not overlap.
        {moved && search.worst.length > 0 ? " The trades move the costliest stretch to a different period." : ""}
        {replay.status === "partial" ? " Replaying one can include a holding that was left out here for lack of earlier history." : ""}
      </p>
    </section>
  );
}

function Holdings({ replay, start }: { replay: HoldingsPeriodReplay; start: Start }) {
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
        { id: "value", label: start.value, numeric: true, render: row => row.marketValue === null ? "No current value" : <FinancialValue value={row.marketValue} currency={currency ?? undefined} decimals={2} condition="estimated" reason="Quantity at the observed price." /> },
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

/** A replay's figures as the host calculated them, for a run just made or one kept earlier. */
export function ReplayResult({ replay, live }: {
  replay: HoldingsPeriodReplay;
  /** Set for a run just made: its inputs, and how to replay another stretch it found. */
  live?: { form: PeriodReplayForm; busy: boolean; onReplay: (stretch: HoldingsReplayStretch) => void };
}) {
  const { current } = replay;
  const start = live ? NOW : THEN;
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
      <Stretches replay={replay} start={start} live={live} />
      {current ? (
        <>
          <Measures replay={{ ...replay, current }} start={start} />
          <PathChart replay={{ ...replay, current }} start={start} />
          {live ? <Continue replay={{ ...replay, current }} form={live.form} /> : null}
        </>
      ) : null}
      {replay.holdings.length > 0 ? <Holdings replay={replay} start={start} /> : null}
      {replay.methodology.length + replay.limitations.length > 0 ? (
        <TechnicalDetails label="How this is worked out, and what it leaves out">
          <ul className="list-disc space-y-1 pl-5 text-sm">{[...replay.methodology, ...replay.limitations].map(item => <li key={item}>{item}</li>)}</ul>
          {replay.inputDigest ? <p className="mt-2 break-all text-xs text-muted-foreground">Inputs SHA-256 {replay.inputDigest} ({replay.modelVersion}). Two results with this value used the same holdings, prices, history and assumptions.</p> : null}
        </TechnicalDetails>
      ) : null}
    </section>
  );
}
