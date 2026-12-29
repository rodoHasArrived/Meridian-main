import { useId, useState } from "react";
import { PeriodComparisonPanel } from "@/components/meridian/period-comparison-panel";
import { Button } from "@/components/ui/button";
import { DatePicker } from "@/components/ui/date-picker";
import { FormRow } from "@/components/ui/form";
import { getRunAttributionPeriodComparison, type PeriodComparison } from "@/lib/api/period-comparison.api";
import type { ApiRequestOptions } from "@/lib/api";
import { defaultMaterialityPolicyForClass } from "@/lib/reporting-materiality";
import { usePeriodComparison } from "@/lib/use-period-comparison";

type AttributionComparisonService = (runId: string, periodEnd?: string | null, options?: ApiRequestOptions) => Promise<PeriodComparison>;

const ATTRIBUTION_MATERIALITY = defaultMaterialityPolicyForClass("Portfolio");

/**
 * The selected run's per-symbol P&L for a chosen month against the month before,
 * from the run's retained daily snapshots.
 */
export function RunAttributionPeriodComparison({ runId, service = getRunAttributionPeriodComparison }: {
  runId: string | null | undefined;
  service?: AttributionComparisonService;
}) {
  if (!runId) return null;
  return <SelectedRunAttribution key={runId} runId={runId} service={service} />;
}

function SelectedRunAttribution({ runId, service }: { runId: string; service: AttributionComparisonService }) {
  const dateId = useId();
  const [periodEnd, setPeriodEnd] = useState<string | null>(null);
  const comparison = usePeriodComparison(
    JSON.stringify([runId, periodEnd]),
    (options) => service(runId, periodEnd, options)
  );
  const effectiveEnd = comparison.result?.current.end;
  return (
    <div className="mt-3 space-y-3">
      <FormRow label="Comparison end date" labelFor={dateId}
        hint="Choose a date in the month to investigate. The default is the run's last recorded day.">
        <div className="flex flex-wrap items-center gap-2">
          <div className="w-56">
            <DatePicker id={dateId} value={periodEnd} placeholder="Last recorded day" onChange={setPeriodEnd} />
          </div>
          {periodEnd ? <Button type="button" size="sm" variant="outline" onClick={() => setPeriodEnd(null)}>Use last recorded day</Button> : null}
        </div>
      </FormRow>
      {periodEnd && effectiveEnd && effectiveEnd !== periodEnd ? (
        <p role="status" className="text-sm">Requested {periodEnd}; the comparison ends on {effectiveEnd} as returned by the service.</p>
      ) : null}
      <PeriodComparisonPanel title="P&L by symbol vs prior month" workbenchId="portfolio-attribution-period-comparison"
        state={comparison} onRetry={comparison.retry} policy={ATTRIBUTION_MATERIALITY} currentLabel="Selected period" />
    </div>
  );
}
