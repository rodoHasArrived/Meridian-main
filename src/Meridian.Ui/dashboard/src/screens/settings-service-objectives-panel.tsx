// Service objectives panel of the Settings diagnostics section: what the host checks about itself,
// the latest reading, and what is not measured.
import { Gauge } from "lucide-react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ErrorNotice } from "@/components/ui/error-notice";
import { TimeText } from "@/components/ui/time-text";
import { usePolledRead } from "@/hooks/use-polled-read";
import { getServiceObjectives } from "@/lib/api/live-limits.api";
import { formatNumber, formatPercent, pluralizeCount } from "@/lib/format";
import type { ServiceObjective, ServiceObjectiveState } from "@/types/service-objectives";

const POLL_INTERVAL_MS = 30_000;

const STATE_BADGES: Record<ServiceObjectiveState, { label: string; variant: "success" | "warning" | "danger" | "outline" }> = {
  violation: { label: "Past limit", variant: "danger" },
  warning: { label: "Off target", variant: "warning" },
  healthy: { label: "On target", variant: "success" },
  "not-measured": { label: "Not measured", variant: "outline" }
};
const STATE_ORDER: ServiceObjectiveState[] = ["violation", "warning", "healthy", "not-measured"];

export function formatObjectiveValue(value: number, unit: string): string {
  switch (unit) {
    case "percent": return formatPercent(value);
    case "ratio": return formatPercent(value * 100);
    case "microseconds": return `${formatNumber(value / 1000)} ms`;
    case "milliseconds": return `${formatNumber(value / 1000)} s`;
    default: return formatNumber(value);
  }
}

function Details({ objective }: { objective: ServiceObjective }) {
  if (objective.reason) return <>{objective.reason}</>;
  if (objective.state !== "violation") return <>{objective.description}</>;
  return (
    <>
      Since <TimeText value={objective.violatedSince} />. {objective.alertRaised ? "An alert was raised." : `Raises an alert after ${formatNumber(objective.alertAfterSeconds / 60)} minutes.`}
      {objective.immediateActions.length > 0 ? <ol className="mt-1 list-decimal space-y-1 pl-5">{objective.immediateActions.map(action => <li key={action}>{action}</li>)}</ol> : null}
      <span className="mt-1 block text-xs text-muted-foreground">Runbook: {objective.runbookSection}</span>
    </>
  );
}

export function ServiceObjectivesPanel() {
  const { data, error } = usePolledRead(getServiceObjectives, POLL_INTERVAL_MS);
  const rows = [...(data?.objectives ?? [])].sort((a, b) => STATE_ORDER.indexOf(a.state) - STATE_ORDER.indexOf(b.state) || a.name.localeCompare(b.name));
  const unmeasured = rows.filter(row => row.state === "not-measured").length;
  return (
    <Card id="service-objectives" className="panel-surface scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base"><Gauge className="h-4 w-4 text-primary" aria-hidden="true" />Service objectives</CardTitle>
        <CardDescription>
          Meridian checks these about itself every 30 seconds. One that stays past its limit raises an alert in the notification center.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        {error ? <ErrorNotice error={error} title="Service objectives could not be read." /> : null}
        {data && !error ? (
          <>
            <p role="status" className="text-sm">
              {data.evaluatedAt ? <>Checked <TimeText value={data.evaluatedAt} />.</> : "Not checked yet."}
              {unmeasured > 0 ? ` ${pluralizeCount(unmeasured, "objective")} not measured now, which is not the same as healthy.` : ""}
            </p>
            <DenseDataTable<ServiceObjective> ariaLabel="Service objectives" rows={rows} getRowId={row => row.id} emptyText="No objectives are defined."
              columns={[
                { id: "name", label: "Objective", rowHeader: true, render: row => row.name },
                { id: "state", label: "State", render: row => <Badge variant={STATE_BADGES[row.state].variant}>{STATE_BADGES[row.state].label}</Badge> },
                { id: "value", label: "Now", numeric: true, render: row => row.value === null ? "Not measured" : formatObjectiveValue(row.value, row.unit) },
                { id: "target", label: "Target", numeric: true, render: row => formatObjectiveValue(row.targetValue, row.unit) },
                { id: "limit", label: "Limit", numeric: true, render: row => formatObjectiveValue(row.criticalThreshold, row.unit) },
                { id: "details", label: "Details", render: row => <Details objective={row} /> }
              ]} />
          </>
        ) : !error ? <p role="status" className="text-sm">Reading service objectives…</p> : null}
      </CardContent>
    </Card>
  );
}
