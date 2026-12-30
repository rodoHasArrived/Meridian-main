import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { formatAmountWithCode, formatNumber } from "@/lib/format";
import type { HoldingsLossShape, HoldingsLossStudy } from "@/types/holdings-loss-study";

interface Row {
  key: keyof HoldingsLossShape;
  label: string;
  money: boolean;
}

const rows: Row[] = [
  { key: "meanLoss", label: "Mean daily loss", money: true },
  { key: "standardDeviation", label: "Standard deviation", money: true },
  { key: "skewness", label: "Skewness", money: false },
  { key: "excessKurtosis", label: "Excess kurtosis", money: false }
];

export function DailyLossDistribution({ study }: { study: HoldingsLossStudy }) {
  const d = study.distribution;
  if (!d?.current || d.method !== "distribution/1" || d.convention !== "Equal sessions, population moments (N)" || d.sessions !== study.sessions ||
      d.currency !== study.currency || d.from !== study.from || d.to !== study.to ||
      d.skippedSessions !== study.skippedSessions || d.coveredGrossShare !== study.coveredGrossShare) {
    return <p className="text-sm text-muted-foreground">Daily loss distribution unavailable for this study.</p>;
  }

  function cell(row: Row, shape: HoldingsLossShape | null, signed = false) {
    const item = shape?.[row.key];
    if (signed && shape) {
      for (const operand of [study.distribution?.current, study.distribution?.proposed]) {
        const source = operand?.[row.key];
        if (source?.unavailable != null || source?.value == null || !Number.isFinite(source.value))
          return source?.unavailable ?? "Not measured";
      }
    }
    if (item?.unavailable != null || item?.value == null || !Number.isFinite(item.value))
      return item?.unavailable ?? study.distribution?.comparisonUnavailable ?? "Not measured";
    // Avoid a signed zero at display precision. Keep the server's unrounded estimate.
    const display = Math.abs(item.value) < (row.money ? 0.005 : 0.0005) ? 0 : item.value;
    return row.money ? formatAmountWithCode(display, study.currency, { signed })
      : formatNumber(display, { signed, minimumFractionDigits: 3, maximumFractionDigits: 3 });
  }

  return (
    <section aria-label="Daily loss distribution" className="grid min-w-0 gap-1">
      <h4 className="text-sm font-semibold">Daily loss distribution</h4>
      <p className="text-xs text-muted-foreground">
        Today’s holdings replayed over {d.sessions} stored sessions ({d.currency || "currency unknown"}).
        Positive means loss. Gains and flat days count too. {d.convention}. {d.method}.
      </p>
      <DenseDataTable<Row>
        ariaLabel="Daily loss distribution" rows={rows} getRowId={row => row.key} emptyText="No figures."
        columns={[
          { id: "label", label: "Measure", rowHeader: true, render: row => row.label },
          { id: "now", label: "Holdings now", numeric: true, render: row => cell(row, d.current) },
          ...(study.proposed ? [
            { id: "after", label: "After the trades", numeric: true, render: (row: Row) => cell(row, d.proposed) },
            { id: "change", label: "Proposed minus current", numeric: true, render: (row: Row) =>
              cell(row, d.proposed && d.currency?.trim() && d.comparisonUnavailable == null ? d.change : null, true) }
          ] : [])
        ]}
      />
      <p className="text-xs text-muted-foreground">
        {study.reading === "small-sample" ? "Limited evidence. " : ""}
        Shape can be unstable. A lower value alone does not imply less risk. This replay is neither account performance nor a forecast.
      </p>
    </section>
  );
}
