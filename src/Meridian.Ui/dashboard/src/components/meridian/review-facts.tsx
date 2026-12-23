import type { ReactNode } from "react";

/** Keep the workflow outcome independent of the dates and evidence behind it. */
export function ReviewFacts({ lifecycle, freshness, completeness, source }: {
  lifecycle: ReactNode;
  freshness: ReactNode;
  completeness: ReactNode;
  source?: ReactNode;
}) {
  return <dl className="flex flex-wrap gap-x-6 gap-y-2 border-y border-border/60 py-2 text-xs leading-5">
    <div><dt className="text-muted-foreground">Lifecycle</dt><dd className="font-medium">{lifecycle}</dd></div>
    <div><dt className="text-muted-foreground">Freshness</dt><dd>{freshness}</dd></div>
    <div><dt className="text-muted-foreground">Completeness</dt><dd>{completeness}</dd></div>
    {source && <div className="min-w-0 break-words"><dt className="text-muted-foreground">Source</dt><dd>{source}</dd></div>}
  </dl>;
}
