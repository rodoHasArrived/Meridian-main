import { useEffect, useRef } from "react";
import { Button } from "@/components/ui/button";
import type { SourceAgreementDisagreement } from "@/types/source-agreement.types";
import { fieldLabel, formatPercent, utcTime } from "./instrument-dossier.source-agreement.view-model";

type Difference = SourceAgreementDisagreement;

function thirdSource({ inputs, provider1, provider2 }: Difference) {
  return inputs && inputs.triggerProvider !== provider1 && inputs.triggerProvider !== provider2;
}

export const inputFilters = [
  { value: "apart", label: "Different event times", matches: (row: Difference) => row.inputs && /[1-9]/.test(row.inputs.separationMilliseconds) },
  { value: "same", label: "Same event time", matches: (row: Difference) => row.inputs && !/[1-9]/.test(row.inputs.separationMilliseconds) },
  { value: "third", label: "Third source triggered", matches: thirdSource },
  { value: "missing", label: "Inputs unavailable", matches: (row: Difference) => !row.inputs }
];

function utcDate(value: string) {
  return new Date(value).toISOString().slice(0, 10);
}

function instant(value: string) {
  return <time dateTime={value} className="tabular-nums">{utcDate(value)} {utcTime(value)}</time>;
}

export function ObservationInputs({ row, close }: { row: Difference; close: () => void }) {
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => { heading.current?.focus(); }, [row]);
  const pair = row.inputs;
  if (!pair) return null;

  return <section aria-label="Observation inputs" className="space-y-2 border border-border bg-card p-3 text-sm">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h4 ref={heading} tabIndex={-1} className="scroll-mt-32 font-semibold focus-visible:outline">
        {fieldLabel(row.field)} inputs · {pair.separationMilliseconds} ms apart
      </h4>
      <Button variant="outline" size="sm" onClick={close}>Back to difference</Button>
    </div>
    <p className="break-words">Triggered by {pair.triggerProvider} at {instant(row.observedAt)}.
      {thirdSource(row) && " The trigger came from outside this pair."}</p>
    {[pair.firstAt, pair.secondAt].some(at => utcDate(at) !== utcDate(row.observedAt)) &&
      <p className="font-medium">An input falls outside the selected UTC day. Verify ticker identity on that date before using the value.</p>}
    <dl className="grid gap-x-4 gap-y-2 sm:grid-cols-2">
      {[[row.provider1, pair.firstValue, pair.firstAt], [row.provider2, pair.secondValue, pair.secondAt]].map(([provider, value, at]) =>
        <div key={provider} className="min-w-0 border-t border-border pt-2">
          <dt className="break-words font-medium">{provider}</dt>
          <dd className="break-all font-mono text-base tabular-nums">{value}</dd>
          <dd className="text-xs text-muted-foreground">{instant(at)}</dd>
        </div>)}
    </dl>
    <p className="tabular-nums">Absolute difference {pair.absoluteDifference} · Relative {formatPercent(row.relativeDifferencePercent, 6)} · Recorded tolerance {formatPercent(row.tolerancePercent, 6)} · {row.informational ? "Informational" : "Alert"}</p>
    <p className="text-xs text-muted-foreground">
      {row.field === "Volume" ? "Reported quantities. Unit equivalence is unverified." : "Reported prices. Currency and price basis are unverified."}
      {" "}The interval compares event times. Network latency is unknown. Matching times cannot establish that these are the same market event.
    </p>
  </section>;
}
