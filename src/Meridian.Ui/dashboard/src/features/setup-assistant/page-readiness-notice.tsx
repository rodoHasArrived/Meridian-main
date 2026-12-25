import { useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { usePageReadiness, type LoadPageReadiness } from "./page-readiness";

/**
 * Explains, above a page, why it is limited on this host and what to configure. Hiding a notice
 * lasts for this visit and only for that capability in that state, so a new problem still shows.
 */
export function PageReadinessNotice({ page, enabled = true, load }: {
  page: string;
  enabled?: boolean;
  load?: LoadPageReadiness;
}) {
  const [hidden, setHidden] = useState<ReadonlySet<string>>(new Set());
  const capabilities = usePageReadiness(page, enabled, load)
    .filter((capability) => !hidden.has(`${capability.id}:${capability.status}`));

  return capabilities.map((capability) => (
    <section
      key={capability.id}
      aria-label={capability.headline}
      className="mb-2 flex flex-wrap items-start justify-between gap-2 rounded-[2px] border border-l-[3px] border-border border-l-warning bg-warning/10 px-3 py-1 text-sm"
    >
      {/* One line until opened, so notices never push the page's own work below the fold. */}
      <div role="status" className="min-w-0 flex-1 py-1">
        <details>
          <summary className="cursor-pointer font-semibold text-[var(--orange-dim)]">{capability.headline}</summary>
          <p className="mt-1 text-xs leading-5 text-muted-foreground">{capability.steps[0]?.detail ?? capability.statusDetail}</p>
          {capability.steps.length > 0 ? (
            <>
              <p className="mt-2 font-semibold">What to set up ({capability.steps.length})</p>
              <ol className="mt-1 list-decimal space-y-2 pb-1 pl-5">
                {capability.steps.map((step, index) => (
                  <li key={step.prerequisiteId}>
                    <span className="font-semibold">{step.label}.</span>
                    {/* The line above already gives the first step's detail. */}
                    {index > 0 ? ` ${step.detail}` : null}
                    {step.remediation ? <p className="mt-1 text-muted-foreground">{step.remediation.summary}</p> : null}
                  </li>
                ))}
              </ol>
            </>
          ) : null}
        </details>
      </div>
      <div className="flex shrink-0 flex-wrap gap-2">
        <Button asChild size="sm" variant="outline">
          <Link to={WORKSTATION_ROUTE_CATALOG.settings}>Open Setup Assistant</Link>
        </Button>
        <Button
          size="sm"
          variant="ghost"
          aria-label={`Hide notice: ${capability.headline}`}
          onClick={() => setHidden((current) => new Set(current).add(`${capability.id}:${capability.status}`))}
        >
          Hide
        </Button>
      </div>
    </section>
  ));
}
