import { useMemo } from "react";
import { liabilityControls } from "@/lib/alm-liability-controls";
import type { AlmLiabilityProfile, AssetLiabilityAnalysisResult } from "@/types/asset-liability.types";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";

function figures(group: { count: number; missing: number; known: string | null }) {
  return group.count ? `${group.count} · ${group.known ?? "Unavailable"}${group.missing ? " · " + group.missing + " missing" : ""}` : "No payments";
}

export function LiabilityControls({ run, imported }: { run: AssetLiabilityAnalysisResult; imported?: never } | { imported: AlmLiabilityProfile; run?: never }) {
  const controls = useMemo(() => run ? liabilityControls(run.liabilities, run) : liabilityControls(imported.flows), [run, imported]);
  const title = run ? "Retained liability totals" : "Last CSV import totals";
  if (!controls) return <p className="text-xs">{title} unavailable. Check payment identifiers, dates, currencies, bases and exact amounts.</p>;
  const missing = controls.rows.some(row => row.all.missing);
  return <section aria-label={title} className="space-y-1 text-xs">
    <p className="font-medium">{title} · {run?.runId ?? imported?.profileId} {imported?.version}</p>
    {imported && <p>Compare with the source file. Later edits to the profile are excluded.</p>}
    {run && (controls.issues.length ? <div role="alert">
      <p>Check the base ladder before relying on funding results.</p>
      <ul>{controls.issues.slice(0, 5).map(issue => <li key={issue}>{issue}</li>)}</ul>
      {controls.issues.length > 5 && <p>{controls.issues.length - 5} more differences</p>}
    </div> : <p>Known payments and missing counts agree by base period. Overdue payments fall in the first period.</p>)}
    {missing && <p>Incomplete schedule. Known subtotals exclude missing amounts.</p>}
    <details open={!!imported || missing || controls.issues.length > 0}>
      <summary className="cursor-pointer">Payment count · known amount · missing count when applicable</summary>
      <p>Undiscounted amounts in each currency. {run && "Only the comparison rounds each period total to currency precision."} Check the original source separately for omissions.</p>
      <DenseDataTable ariaLabel={title} emptyText="No payments." rows={controls.rows} getRowId={row => row.key}
        columns={[
          { id: "basis", label: "Currency and basis", render: row => row.key },
          { id: "all", label: "Full schedule", render: row => figures(row.all) },
          ...(run ? (["included", "later"] as const).map(id => ({
            id, label: id === "included" ? "Through horizon" : "After horizon",
            render: (row: typeof controls.rows[number]) => figures(row[id]!)
          })) : [])
        ]} />
    </details>
  </section>;
}
