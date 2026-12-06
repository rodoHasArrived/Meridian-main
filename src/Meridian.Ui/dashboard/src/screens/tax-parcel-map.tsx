import { useId, useMemo, useState } from "react";
import { Select } from "@/components/ui/select";
import { formatNumber, VALUE_STATE_LABELS } from "@/lib/format";
import { formatTaxAmount, isTaxDecimalText } from "@/lib/ledger-tax-results-format";
import type { LedgerDisposalTaxParcel, LedgerDisposalTaxResult } from "@/types/ledger-tax-results";

type ParcelMetric = "economicGainOrLoss" | "recognizedGainOrLoss" | "deferredLoss";
const metrics: Record<ParcelMetric, string> = {
  economicGainOrLoss: "Economic gain / loss", recognizedGainOrLoss: "Recognized gain / loss", deferredLoss: "Deferred loss"
};
const character = { LongTerm: "Long term", ShortTerm: "Short term" };

/** Conversion is exclusively for plot geometry; labels continue to use retained decimal text. */
export function taxParcelGeometry(parcels: LedgerDisposalTaxParcel[], metric: ParcelMetric) {
  return parcels.flatMap((parcel, index) => {
    const retained = parcel[metric];
    const value = isTaxDecimalText(retained) ? Number(retained) : NaN;
    return Number.isFinite(value) && Number.isFinite(parcel.holdingPeriodDays) && parcel.holdingPeriodDays >= 0
      ? [{ parcel, index, value, retained: retained! }]
      : [];
  });
}

export function TaxParcelMap({ disposal, currency, initialMetric = "economicGainOrLoss" }: { disposal: LedgerDisposalTaxResult; currency: string; initialMetric?: ParcelMetric }) {
  const id = useId();
  const [metric, setMetric] = useState<ParcelMetric>(initialMetric);
  const [selection, setSelection] = useState<LedgerDisposalTaxParcel | null>(null);
  const selected = selection && disposal.parcels.includes(selection) ? selection : null;
  const points = useMemo(() => taxParcelGeometry(disposal.parcels, metric), [disposal.parcels, metric]);
  const largest = points.reduce<typeof points[number] | null>((current, point) => !current || Math.abs(point.value) > Math.abs(current.value) ? point : current, null);
  const magnitude = Math.abs(largest?.value ?? 0) || 1;
  const scaleMagnitude = Math.abs(largest?.value ?? 0);
  const scaleLabel = formatNumber(scaleMagnitude, { maximumFractionDigits: 2, notation: scaleMagnitude > 0 && (scaleMagnitude < 0.01 || scaleMagnitude >= 1e15) ? "scientific" : "compact" });
  const maxDays = points.reduce((max, point) => Math.max(max, point.parcel.holdingPeriodDays), 1);
  const x = (days: number) => 154 + (days / maxDays) * 526;
  const y = (value: number) => 132 - (value / magnitude) * 86;
  const omitted = disposal.parcels.length - points.length;

  return <section aria-labelledby={`${id}-title`} className="space-y-3 rounded-[2px] border border-border bg-secondary/10 p-3">
    <div className="flex flex-wrap items-start justify-between gap-3">
      <div>
        <h4 id={`${id}-title`} className="text-sm font-semibold">Tax parcel amount map</h4>
        <p className="mt-1 text-xs text-muted-foreground">Retained holding periods and tax character. Plot positions are approximate; selected amounts retain every supplied digit.</p>
      </div>
      <label className="grid gap-1 text-xs text-muted-foreground">Parcel amount
        <Select aria-label="Tax parcel amount metric" value={metric} onChange={(event) => { setMetric(event.target.value as ParcelMetric); setSelection(null); }}>
          {Object.entries(metrics).map(([key, label]) => <option key={key} value={key}>{label}</option>)}
        </Select>
      </label>
    </div>
    <p className="text-xs text-muted-foreground">○ Retained long term · □ Retained short term · Result status: {disposal.state}</p>
    {points.length > 0 ? <div className="overflow-x-auto">
      <svg viewBox="0 0 740 268" className="h-64 w-full min-w-[540px]" role="group" aria-label={`${metrics[metric]} by retained holding-period days`}>
        <g aria-hidden="true" fill="currentColor" className="text-muted-foreground" fontSize="12">
          <line x1="154" x2="690" y1="46" y2="46" stroke="currentColor" strokeOpacity="0.18" />
          <line x1="154" x2="690" y1="132" y2="132" stroke="currentColor" strokeDasharray="4 3" />
          <line x1="154" x2="690" y1="218" y2="218" stroke="currentColor" strokeOpacity="0.18" />
          <text x="145" y="49" textAnchor="end">≈ +{scaleLabel} {currency}</text>
          <text x="145" y="135" textAnchor="end">0 · zero baseline</text>
          <text x="145" y="221" textAnchor="end">≈ −{scaleLabel} {currency}</text>
          <text x="154" y="239">0 days</text>
          <text x="680" y="239" textAnchor="end">{maxDays} days</text>
          <text x="420" y="260" textAnchor="middle">Retained holding-period days</text>
        </g>
        {points.map((point) => <g
          key={`${point.parcel.lotId}-${point.index}`} role="button" tabIndex={0}
          aria-label={`Inspect tax parcel ${point.index + 1}: ${point.parcel.lotId}, ${character[point.parcel.character]}, ${point.parcel.holdingPeriodDays} days, ${metrics[metric]} ${formatTaxAmount(point.retained, currency)}`}
          aria-pressed={selected === point.parcel}
          className="cursor-pointer text-primary focus-visible:outline focus-visible:outline-2 focus-visible:outline-primary"
          onClick={() => setSelection(point.parcel)}
          onKeyDown={(event) => { if (event.key === "Enter" || event.key === " ") { event.preventDefault(); setSelection(point.parcel); } }}
        >
          {point.parcel.character === "LongTerm"
            ? <circle cx={x(point.parcel.holdingPeriodDays)} cy={y(point.value)} r="7" fill="currentColor" stroke="hsl(var(--background))" strokeWidth="2" />
            : <rect x={x(point.parcel.holdingPeriodDays) - 7} y={y(point.value) - 7} width="14" height="14" fill="currentColor" stroke="hsl(var(--background))" strokeWidth="2" />}
          {selected === point.parcel ? <circle cx={x(point.parcel.holdingPeriodDays)} cy={y(point.value)} r="12" fill="none" stroke="currentColor" strokeWidth="2" /> : null}
        </g>)}
      </svg>
    </div> : <p className="text-xs text-muted-foreground">No parcels have a valid retained holding period and selected amount to plot.</p>}
    {omitted > 0 ? <p className="text-xs text-warning">{omitted} parcel(s) omitted from the plot because the selected amount or holding period has no finite plot coordinate. Retained evidence remains in the parcel details. Missing amounts are not zero.</p> : null}
    <label className="grid max-w-md gap-1 text-xs text-muted-foreground">Inspect a parcel, including overlapping points
      <Select aria-label="Inspect retained tax parcel" value={selected ? String(disposal.parcels.indexOf(selected)) : ""} onChange={(event) => setSelection(event.target.value === "" ? null : disposal.parcels[Number(event.target.value)] ?? null)}>
        <option value="">Select a parcel</option>
        {disposal.parcels.map((parcel, index) => <option key={`${parcel.lotId}-${index}`} value={index}>Parcel {index + 1} · {character[parcel.character]} · {parcel.holdingPeriodDays} days</option>)}
      </Select>
    </label>
    {selected ? <div className="space-y-2 rounded-[2px] border border-border bg-background p-3" role="region" aria-label="Selected retained tax parcel">
      <p className="break-all font-mono text-xs">{selected.lotId} · {character[selected.character]} · Result: {disposal.state}</p>
      <dl className="grid gap-3 text-xs sm:grid-cols-3">
        {Object.entries(metrics).map(([key, label]) => <div key={key}><dt className="text-muted-foreground">{label}</dt><dd className="mt-1 font-mono">{formatTaxAmount(selected[key as ParcelMetric], currency)}</dd></div>)}
        <div><dt className="text-muted-foreground">Holding-period start</dt><dd>{selected.holdingPeriodStart}{selected.holdingPeriodCarried ? " · Carried holding period" : ""}</dd></div>
        <div><dt className="text-muted-foreground">Replacement window ends</dt><dd>{disposal.replacementWindowEnd ?? VALUE_STATE_LABELS.unavailable}</dd></div>
      </dl>
    </div> : null}
  </section>;
}
