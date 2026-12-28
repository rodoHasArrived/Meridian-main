import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import type { ArrangementCoverage } from "@/types/financial-arrangement-obligations.types";

export function ArrangementCoverageResults({ result }: { result: ArrangementCoverage }) {
  return (
    <>
      {result.currencies.map((c) => (
        <div key={c.currency} className="grid min-w-0 gap-1">
          <p role="status" className="font-semibold tabular-nums">{c.currency} · {c.firstShortfall
            ? `First shortfall ${c.firstShortfall} · Extra opening cash needed ${bondDecimalText(c.additionalOpeningCash)} · Peak gap on ${c.peakShortfallDate}`
            : "All modeled payments covered"}</p>
          {c.days.filter((d) => d.extraCashIfFundingMissed != null).map((d) => (
            <p key={d.date}>Without the {bondDecimalText(d.funding)} contribution on {d.date}, opening cash needs rise by {bondDecimalText(d.extraCashIfFundingMissed)} {c.currency}.</p>
          ))}
          {c.days.some((d) => !/^0(?:\.0+)?$/.test(d.projectedFromCurve) || !/^0(?:\.0+)?$/.test(d.projectedFromAssumedDraws)) &&
            <p>Projected amounts are already included in the payments shown.</p>}
          <DenseDataTable rows={c.days} getRowId={(d) => d.date} caption={null} ariaLabel={c.currency + " cash coverage"}
            emptyText="No payments." columns={[
              { id: "date", label: "Date", render: (d) => d.date },
              { id: "funding", label: "Funding", align: "right", render: (d) => bondDecimalText(d.funding) },
              { id: "interest", label: "Interest", align: "right", render: (d) => bondDecimalText(d.interest) },
              { id: "principal", label: "Principal", align: "right", render: (d) => bondDecimalText(d.principal) },
              { id: "fees", label: "Fees", align: "right", render: (d) => bondDecimalText(d.fees) },
              { id: "curve", label: "From curve", align: "right", render: (d) => bondDecimalText(d.projectedFromCurve) },
              { id: "draws", label: "From assumed draws", align: "right", render: (d) => bondDecimalText(d.projectedFromAssumedDraws) },
              { id: "headroom", label: "Headroom", align: "right", render: (d) => bondDecimalText(d.headroom) }
            ]} />
        </div>
      ))}
      <p className="text-muted-foreground">{result.methodology}</p>
    </>
  );
}
