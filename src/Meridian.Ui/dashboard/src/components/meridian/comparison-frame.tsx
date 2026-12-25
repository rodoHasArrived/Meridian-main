import { VALUE_STATE_LABELS } from "@/lib/format";

/** One side of a comparison. `name` is what the figures' column is called, e.g. "Current" or "Recorded by now". */
export interface ComparisonFramePeriod {
  name: string;
  /** The date or period compared; null when none could be established. */
  label: string | null;
  start?: string | null;
  end?: string | null;
  /** What a reader must know about completeness, e.g. "not final". */
  state?: string | null;
}

export interface ComparisonFrameModel {
  scope: string;
  currency: string | null;
  basis: string | null;
  current: ComparisonFramePeriod;
  prior: ComparisonFramePeriod;
}

function periodText({ label, start, end, state }: ComparisonFramePeriod): string {
  if (!label) return VALUE_STATE_LABELS.unavailable;
  return `${label}${start && end ? ` (${start} to ${end})` : ""}${state ? ` · ${state}` : ""}`;
}

/**
 * What a comparison table compares: its scope, currency, basis, two sides and how the variance is
 * taken. For tables whose variance is the first side minus the second; others describe themselves.
 */
export function ComparisonFrame({ frame }: { frame: ComparisonFrameModel }) {
  const { scope, currency, basis, current, prior } = frame;
  const facts = [
    ["Scope", scope],
    ["Currency", currency || "Not stated"],
    ["Basis", basis || "Not stated"],
    [current.name, periodText(current)],
    [prior.name, periodText(prior)],
    ["Variance", `${current.name} minus ${prior.name.charAt(0).toLowerCase()}${prior.name.slice(1)}`]
  ];
  return <div role="group" aria-label="What is compared">
    <dl className="flex flex-wrap gap-x-6 gap-y-2 border-y border-border/60 py-2 text-xs leading-5">
      {facts.map(([term, detail]) => <div key={term} className="min-w-0 break-words">
        <dt className="text-muted-foreground">{term}</dt><dd>{detail}</dd>
      </div>)}
    </dl>
  </div>;
}
