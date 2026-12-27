import { useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Select } from "@/components/ui/select";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { subtractExactDecimals, sumExactDecimals } from "@/lib/exact-financial-value";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { AlmFundingStressCurrency, AlmStressMovement } from "@/types/asset-liability.types";

// Effective dates are retained ISO calendar days. Only a removal or a later date
// contributes zero. An unknown amount due by the selected close stays unknown.
function changeThrough(m: AlmStressMovement, date: string) {
  const base = m.originalEffectiveDate <= date ? m.originalAmount : "0";
  const stress = m.stressedEffectiveDate === null || m.stressedEffectiveDate > date ? "0" : m.stressedAmount;
  return subtractExactDecimals(stress, base);
}

export function StressEvidence({ scenario, row }: { scenario: string; row: AlmFundingStressCurrency }) {
  const [expanded, setExpanded] = useState(false);
  const [selected, setSelected] = useState("");
  const title = `${scenario} · ${row.currency} stress movements`;
  const breach = row.firstShortfallDate;
  const movements = row.movements;
  if (!movements) return <p className="text-xs">{title} · Movement evidence unavailable for this run.</p>;
  if (movements.some((m) => m.currency !== row.currency || m.scenario !== scenario)) {
    return <p className="text-xs">{title} · Movement evidence does not match this scenario and currency.</p>;
  }
  const dates = [...new Set([
    ...(breach ? [breach] : []),
    ...(row.reserveBreachEpisodes ?? []).flatMap((e) => [e.breachDate, e.worstShortfallDate, ...(e.recoveryDate ? [e.recoveryDate] : [])])
  ])].sort();
  const cutoff = dates.includes(selected) ? selected : dates[0];
  const rows = expanded ? movements.map((movement, index) => ({
    movement, index, change: cutoff ? changeThrough(movement, cutoff) : null
  })) : [];
  const changes = rows.map((item) => item.change);
  const net = row.isComplete && row.closingLiquidityChange != null && changes.length && changes.every((value) => value !== null)
    ? sumExactDecimals(changes) : null;
  return <details className="text-xs" onToggle={(event) => setExpanded(event.currentTarget.open)}>
    <summary className="cursor-pointer">{title} ({movements.length}){!row.isComplete && " · Incomplete coverage"}</summary>
    {expanded && <>
      {row.issues.map((issue, index) => <p key={index}>{issue}</p>)}
      {row.reserveBreachEpisodes?.map((episode) => <p key={episode.breachDate}>
        Breach {episode.breachDate} · Worst known gap {bondDecimalText(episode.worstShortfall)} {row.currency} on {episode.worstShortfallDate}
        {" · "}{episode.status} {episode.recoveryDate}
      </p>)}
      {cutoff && movements.length > 0 && <div className="my-2 space-y-1">
        <label>Compare cash through
          <Select aria-label={`${title} through date`} value={cutoff} onChange={(event) => setSelected(event.target.value)}>
            {dates.map((date) => <option key={date} value={date}>{date}</option>)}
          </Select>
        </label>
        <p aria-live="polite">Cash change through {cutoff} · {bondDecimalText(net)} {row.currency}</p>
        <p className="text-muted-foreground">Stress minus base through the selected day, including same-day flows.
          Negative values reduce liquidity. The change excludes opening cash and is distinct from the reserve gap.</p>
      </div>}
      {movements.length === 0 ? <p>No identified flows in this window.</p> :
        <DenseDataTable
          ariaLabel={title}
          emptyText="No identified flows in this window."
          maxVisibleRows={null}
          rows={rows}
          getRowId={(row) => String(row.index)}
          columns={[
            { id: "flow", label: "Flow / security", render: ({ movement: m }) => `${m.flowId} ${m.securityId ?? ""} · ${m.basis}` },
            { id: "scheduled", label: "Scheduled", render: ({ movement: m }) => m.paymentDate },
            { id: "base", label: "Base date / signed cash", className: "font-mono", render: ({ movement: m }) =>
              `${m.originalEffectiveDate} · ${bondDecimalText(m.originalAmount, VALUE_STATE_LABELS.unavailable)}` },
            { id: "stress", label: "Stress date / signed cash", className: "font-mono", render: ({ movement: m }) => m.stressedEffectiveDate
              ? `${m.stressedEffectiveDate} · ${bondDecimalText(m.stressedAmount, VALUE_STATE_LABELS.unavailable)}` : "Removed" },
            { id: "change", label: "Cash change", align: "right", className: "font-mono",
              render: ({ change }) => cutoff ? bondDecimalText(change) : "No breach date" },
            { id: "reason", label: "Reason", render: ({ movement: m }) => {
              const displaced = m.securityId && breach && cutoff === breach && m.originalEffectiveDate <= breach &&
                (!m.stressedEffectiveDate || m.stressedEffectiveDate > breach);
              return <>{m.reason}{displaced && <strong> · Missing at first breach on {breach}</strong>}</>;
            } }
          ]}
        />}
    </>}
  </details>;
}
