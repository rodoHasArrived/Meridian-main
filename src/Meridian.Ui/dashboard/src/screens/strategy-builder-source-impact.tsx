import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatCount, formatNumber, formatRatioAsPercent } from "@/lib/format";
import type { StrategyBuilderEquityGap, StrategyBuilderProviderComparison } from "@/types";

type Pair = Pick<StrategyBuilderProviderComparison, "first" | "second" | "impact" | "netPnlDifference">;
type Point = StrategyBuilderEquityGap & { event: string };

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

/** The same bounded server evidence in the current study and a saved revision. */
export function SourceImpact({ pair }: { pair: Pair }) {
  const { first, second, impact } = pair;
  if (!impact) return <p className="text-sm text-muted-foreground">
    {first} and {second} have no recorded equity path or fill comparison.
  </p>;

  const { widestDifference, firstDifference, lastShared, firstFillDifference, differentFillDates } = impact;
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
      <summary className="cursor-pointer font-medium">
        {first} vs {second} · {impact.incomplete ? "Incomplete comparison" : impact.needsReview ? "Review equity and fills" : "Equity and fills match"}
        {widestDifference ? ` · Widest gap ${amount(widestDifference.difference, true)}` : null}
      </summary>
      <div className="mt-2 min-w-0 space-y-2">
        <p>Simulated account units, {second} minus {first}. Full-run maximum drawdown was {drawdown(impact.firstMaxDrawdown)} for {first} and {drawdown(impact.secondMaxDrawdown)} for {second}.</p>
        <p>Shared sessions with all closes · {formatCount(impact.sharedDates)}. Sessions with different equity · {formatCount(impact.differentDates)}.
          {impact.firstOnlyDates || impact.secondOnlyDates ? <> Only in {first} · {formatCount(impact.firstOnlyDates)}. Only in {second} · {formatCount(impact.secondOnlyDates)}.</> : null}
          {impact.ambiguousDates ? <> Dates excluded for incomplete or duplicate observations · {formatCount(impact.ambiguousDates)}.</> : null}
        </p>
        {impact.firstRepeatedSessions || impact.secondRepeatedSessions ? (
          <p>Repeated sessions in {[impact.firstRepeatedSessions && first, impact.secondRepeatedSessions && second].filter(Boolean).join(", ")} may change simulated fills and marks.</p>
        ) : null}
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
