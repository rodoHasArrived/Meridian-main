import { canShowReturn } from "@/lib/return-figures";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { formatRatioAsPercent, VALUE_STATE_LABELS } from "@/lib/format";
import type { PerformanceReturnFigure } from "@/types";

const METHODS: Record<string, { name: string; basis: string }> = {
  TimeWeighted: { name: "Time-weighted", basis: "How the investments did, whatever was paid in or out" },
  LinkedModifiedDietz: { name: "Time-weighted, approximate", basis: "How the investments did, estimated where no balance exists on a deposit date" },
  ModifiedDietz: { name: "Modified Dietz, approximate", basis: "How the investments did, weighting deposits by days held" },
  MoneyWeighted: { name: "Money-weighted", basis: "What your money earned, counting when it was paid in or out" }
};

export const method = (figure: PerformanceReturnFigure) => METHODS[figure.convention] ?? { name: figure.convention, basis: "Method not described" };
const sourceLabel = (source: string) => source === "brokerage-balance-snapshots" ? "Broker balances" : source;
export const formatReturn = (value: number | null | undefined) =>
  formatRatioAsPercent(value, { signed: true, minimumFractionDigits: 2, maximumFractionDigits: 2, fallback: VALUE_STATE_LABELS.unavailable });

// Only a reported or pro-forma figure is a return. Anything else is withheld, whatever value came with it.
export const isShown = (figure: PerformanceReturnFigure) => figure.value != null && canShowReturn(figure);

/** Returns by method. Only cash paid in or out is left out. The server withholds a return when holdings were transferred in the period. */
export function BrokerageReturnFigures({ figures }: { figures: PerformanceReturnFigure[] }) {
  return <section aria-label="Investment return" className="space-y-2">
    <h4 className="font-medium">Investment return</h4>
    {figures.length === 0 ? <p>Return withheld. The messages above say what is missing.</p> : <>
      <p className="text-muted-foreground">Dividends, interest, fees and withheld tax count in the return. Deposits, withdrawals and cash transfers do not.
        A return is withheld when the broker shows holdings transferred in or out during the period.</p>
      <DenseDataTable<PerformanceReturnFigure> ariaLabel="Investment return by method" rows={figures} getRowId={figure => figure.convention}
        emptyText="No return is available." columns={[
          { id: "method", label: "Method", rowHeader: true, render: figure => method(figure).name },
          { id: "return", label: "Return", numeric: true, render: figure => isShown(figure)
            ? `${formatReturn(figure.value)}${figure.status === "ProForma" ? " (includes unposted activity)" : ""}` : "Withheld" },
          { id: "annual", label: "Per year", numeric: true, render: figure => isShown(figure) && figure.annualizedValue != null
            ? formatReturn(figure.annualizedValue) : "Not stated" },
          { id: "period", label: "Period", render: figure => `${figure.periodStart} to ${figure.periodEnd}` },
          { id: "basis", label: "Basis", render: figure => `${method(figure).basis}. ${sourceLabel(figure.source)}, ${figure.currency}.` },
          { id: "reasons", label: "Read with this", render: figure => figure.reasons.length ? figure.reasons.join(" ") : "None" }
        ]} />
    </>}
  </section>;
}
