import type { ReactNode } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatCount, formatNumber, formatRatioAsPercent } from "@/lib/format";
import type {
  StrategyBuilderEquityGap, StrategyBuilderProviderCloseObservation, StrategyBuilderProviderComparison,
  StrategyBuilderProviderImpact, StrategyBuilderSourcePairEvidence
} from "@/types";

type Pair = StrategyBuilderProviderComparison | StrategyBuilderSourcePairEvidence;
type Point = StrategyBuilderEquityGap & { event: string };
type Observation = { date: string; label: string; detail?: ReactNode };

const amount = (value: number, signed = false) =>
  formatNumber(value, {
    signed, minimumFractionDigits: 2, maximumFractionDigits: 6,
    notation: value !== 0 && Math.abs(value) < 0.000001 ? "scientific" : "standard"
  });
const drawdown = (ratio: number | null) =>
  formatRatioAsPercent(ratio, {
    maximumFractionDigits: 4, fallback: "Not available",
    notation: ratio != null && ratio > 0 && ratio < 0.000001 ? "scientific" : "standard"
  });

export function SourceScope({ stored, selected, tolerance }: {
  stored?: string[] | null; selected: string[]; tolerance: number;
}) {
  const omitted = stored?.filter(name => !selected.includes(name));
  return <div className="space-y-1 break-words text-sm">
    <p>Requested runs · {selected.join(", ") || "None"} · Price tolerance {tolerance} bp</p>
    <p className="text-muted-foreground">Stored sources left out · {omitted ? omitted.join(", ") || "None" : "Inventory unavailable"}</p>
  </div>;
}

export function DatasetScope({ identity }: { identity?: string | null }) {
  return <p className="break-all text-xs leading-5 text-muted-foreground">
    {identity ? `Sealed dataset ${identity}` : "No sealed dataset identity recorded. A rerun may read revised history."}
  </p>;
}

function exitSignal(date: string | null, reason: string | null) {
  return date ? <><LocalDateText value={date} /> ({reason || "reason unavailable"})</> : "no exit recorded";
}

// The server selects the first example in each category. Order its calendar days without
// inferring a date from the widest gap, a missing fill list, or a later research run.
function firstObservations(pair: Pair, impact: StrategyBuilderProviderImpact) {
  const { first, second } = pair;
  const { firstDisputedClose, firstOneSidedClose, firstOneSidedEntry: entry, firstDifferentExit: exit } = impact;
  const rows: Observation[] = [];
  const unavailable: string[] = [];
  const close = (label: string, point: StrategyBuilderProviderCloseObservation) => rows.push({
    label, date: point.date, detail: <>{point.symbol} ({point.alias}) · {first} {point.firstClose ?? "no close"} · {second} {point.secondClose ?? "no close"}</>
  });
  if ("prices" in pair ? pair.prices.some(price => price.disputedDays > 0) : pair.disputedDays > 0) {
    if (firstDisputedClose?.firstClose != null && firstDisputedClose.secondClose != null)
      close("Close gap above tolerance", firstDisputedClose);
    else unavailable.push("disputed closes");
  }
  if ("prices" in pair ? pair.prices.some(price => price.onlyInFirst || price.onlyInSecond) : pair.daysOnlyInFirst || pair.daysOnlyInSecond) {
    if (firstOneSidedClose && (firstOneSidedClose.firstClose == null) !== (firstOneSidedClose.secondClose == null))
      close("One-sided close", firstOneSidedClose);
    else unavailable.push("one-sided closes");
  }
  if (entry && ((entry.takenBy === first && pair.onlyInFirst > 0) || (entry.takenBy === second && pair.onlyInSecond > 0)))
    rows.push({ label: "Entry decision", date: entry.date, detail: <>{entry.rule} · {entry.takenBy} only</> });
  else if (pair.onlyInFirst || pair.onlyInSecond) unavailable.push("one-sided entries");
  if (exit?.date && pair.exitDifferences > 0 && pair.sharedEntries > 0) rows.push({
    label: "Exit decision", date: exit.date,
    detail: <>{exit.rule} · Shared entry <LocalDateText value={exit.entryDate} /> · {first} {exitSignal(exit.firstExitDate, exit.firstExitReason)} · {second} {exitSignal(exit.secondExitDate, exit.secondExitReason)}</>
  });
  else if (pair.exitDifferences) unavailable.push("exit decisions");
  if (impact.firstFillDifference && impact.differentFillDates != null)
    rows.push({ label: "Simulated fills differ", date: impact.firstFillDifference });
  if (impact.firstDifference)
    rows.push({ label: "Equity differs at a shared close", date: impact.firstDifference.date });
  rows.sort((a, b) => a.date.localeCompare(b.date));
  return { rows, unavailable };
}

/** The same bounded server evidence in the current study and a saved revision. */
export function SourceImpact({ pair }: { pair: Pair }) {
  const { first, second, impact } = pair;
  // The current study already shows these counts alongside its full entry table.
  const recordedDecisions = !("prices" in pair) && (
    <p>Entry decisions · Both {formatCount(pair.sharedEntries)} · Only {first} {formatCount(pair.onlyInFirst)} · Only {second} {formatCount(pair.onlyInSecond)}.
      {" "}Different exit decisions on shared entries · {formatCount(pair.exitDifferences)}.</p>
  );
  if (!impact) return <>
    {recordedDecisions}
    <p className="text-sm text-muted-foreground">
      {first} and {second} have no recorded equity path or fill comparison. No session sequence was retained.
    </p>
  </>;

  const { widestDifference, firstDifference, lastShared, firstFillDifference, differentFillDates } = impact;
  const { rows: observations, unavailable } = firstObservations(pair, impact);
  const rows: Point[] = [];
  if (firstDifference) rows.push({ event: "First difference", ...firstDifference });
  if (widestDifference) rows.push({ event: "Widest gap", ...widestDifference });
  if (lastShared) rows.push({ event: "Last shared close", ...lastShared });
  const columns: DenseDataTableColumn<Point>[] = [
    { id: "event", label: "Equity", rowHeader: true, render: (row) => row.event },
    { id: "date", label: "Session", render: (row) => <LocalDateText value={row.date} /> },
    { id: "first", label: first, numeric: true, render: (row) => amount(row.firstEquity) },
    { id: "second", label: second, numeric: true, render: (row) => amount(row.secondEquity) },
    { id: "gap", label: "Difference", numeric: true, render: (row) => amount(row.difference, true) }
  ];

  return (
    <details className="min-w-0 rounded-[var(--radius-card)] border border-border/70 p-3 text-sm leading-6">
      <summary className="cursor-pointer font-medium [overflow-wrap:anywhere] focus-visible:outline focus-visible:outline-2 focus-visible:outline-[var(--interaction-focus)]">
        {first} vs {second} · {impact.incomplete ? "Incomplete comparison" : impact.needsReview ? "Review equity and fills" : "Equity and fills match"}
        {widestDifference ? ` · Widest gap ${amount(widestDifference.difference, true)}` : null}
        {observations.length > 0 && " · First differences by session"}
      </summary>
      <div className="mt-2 min-w-0 space-y-2">
        {recordedDecisions}
        {impact.firstRepeatedSessions || impact.secondRepeatedSessions ? (
          <p>Repeated sessions in {[impact.firstRepeatedSessions && first, impact.secondRepeatedSessions && second].filter(Boolean).join(", ")} may change simulated fills and marks. The last bar read sets the close.</p>
        ) : null}
        {unavailable.length > 0 && (
          <p>First sessions unavailable for {unavailable.join(", ")}.</p>
        )}
        {observations.length > 0 && <>
          <ol aria-label={`First differences for ${first} and ${second}`} className="divide-y divide-border/70 tabular-nums">
            {observations.map(({ date, label, detail }) => (
              <li key={label} className="grid min-w-0 gap-x-3 py-1 sm:grid-cols-[7rem_minmax(0,1fr)]">
                <LocalDateText value={date} className="text-muted-foreground" />
                <span className="[overflow-wrap:anywhere]"><strong className="font-medium">{label}</strong>{detail && <> · {detail}</>}</span>
              </li>
            ))}
          </ol>
          <p className="text-xs leading-5 text-muted-foreground">One example per category from its earliest observed session. Dates cannot establish cause or the order of events within a session. Check that the instruments and price bases match.</p>
        </>}
        <p>Simulated account units, {second} minus {first}. Full-run maximum drawdown was {drawdown(impact.firstMaxDrawdown)} for {first} and {drawdown(impact.secondMaxDrawdown)} for {second}.</p>
        <p>Shared sessions with all closes · {formatCount(impact.sharedDates)}. Sessions with different equity · {formatCount(impact.differentDates)}.
          {impact.firstOnlyDates || impact.secondOnlyDates ? <> Only in {first} · {formatCount(impact.firstOnlyDates)}. Only in {second} · {formatCount(impact.secondOnlyDates)}.</> : null}
          {impact.ambiguousDates ? <> Dates excluded for incomplete or duplicate observations · {formatCount(impact.ambiguousDates)}.</> : null}
        </p>
        <DenseDataTable ariaLabel={`Equity observations for ${first} and ${second}`} columns={columns} rows={rows}
          getRowId={(row) => row.event} emptyText="No shared session with complete observations." />
        <p>Simulated fills · {first} {formatCount(impact.firstFillCount)} · {second} {formatCount(impact.secondFillCount)}.{" "}
          {differentFillDates == null ? "Fill comparison unavailable because a list is missing or truncated." :
            <>Dates with different fills {formatCount(differentFillDates)}{firstFillDifference ? <>, first on <LocalDateText value={firstFillDifference} /></> : null}.</>}
        </p>
        <p className="tabular-nums">P&amp;L difference before commissions {amount(impact.beforeCommissionDifference, true)} less the change in commissions {amount(impact.commissionDifference, true)} gives a net difference of {amount(pair.netPnlDifference, true)}.</p>
        <p className="text-xs leading-5 text-muted-foreground">Fill matching uses date, symbol, quantity, price and commission. The last shared close can precede a run’s end. Differences alone cannot identify the correct source.</p>
      </div>
    </details>
  );
}
