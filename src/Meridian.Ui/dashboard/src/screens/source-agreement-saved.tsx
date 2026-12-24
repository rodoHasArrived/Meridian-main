import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { formatCount } from "@/lib/format";
import type { SourceAgreementResponse, SourceAgreementSavedDifference } from "@/types/source-agreement.types";
import { fieldLabel, formatPercent, utcTime } from "./instrument-dossier.source-agreement.view-model";

const columns: TableWorkbenchColumn<SourceAgreementSavedDifference>[] = [
  { id: "from", label: "First seen", rowHeader: true, render: row => <time dateTime={row.firstAt}>{utcTime(row.firstAt)}</time>, exportValue: row => row.firstAt },
  { id: "to", label: "Last seen", render: row => <time dateTime={row.lastAt}>{utcTime(row.lastAt)}</time>, exportValue: row => row.lastAt },
  { id: "field", label: "Field", render: row => fieldLabel(row.field), exportValue: row => row.field },
  { id: "times", label: "Times found", numeric: true, render: row => formatCount(row.occurrences), exportValue: row => row.occurrences },
  { id: "first", label: "First source", render: row => <span className="font-mono">{row.provider1} {row.value1}</span>, exportValue: row => `${row.provider1} ${row.value1}` },
  { id: "second", label: "Second source", render: row => <span className="font-mono">{row.provider2} {row.value2}</span>, exportValue: row => `${row.provider2} ${row.value2}` },
  { id: "largest", label: "Largest difference", numeric: true, render: row => formatPercent(row.relativeDifferencePercent), exportValue: row => row.relativeDifferencePercent ?? "" },
  { id: "tolerance", label: "Tolerance", numeric: true, render: row => formatPercent(row.tolerancePercent, 3), exportValue: row => row.tolerancePercent ?? "" },
  { id: "classification", label: "Classification", render: row => row.informational ? "Informational" : `Alert · ${row.severity}`, exportValue: row => row.informational ? "Informational" : row.severity }
];

/** Differences saved to disk for the day. They outlast a restart, which clears the detail above. */
export function SourceAgreementSaved({ response }: { response: SourceAgreementResponse }) {
  const saved = response.saved;
  if (!saved) return null;
  const partial = saved.rows.length < saved.rowCount;
  return <section aria-label="Saved differences" className="space-y-2">
    <h3 className="text-sm font-semibold">Saved differences · Full UTC day</h3>
    <p className="text-xs text-muted-foreground">
      Kept after a restart. Each row covers up to a minute for one pair and field, and shows its largest difference.
      {partial ? ` Showing the newest ${formatCount(saved.rows.length)} of ${formatCount(saved.rowCount)} rows. Export is unavailable for partial results.` : ""}
      {saved.unreadableRows > 0 ? ` ${formatCount(saved.unreadableRows)} saved row(s) for this day could not be read, so differences may be missing.` : ""}
    </p>
    <TableWorkbench workbenchId="source-agreement-saved" sourceKey={JSON.stringify([response.symbol, response.utcDate, response.eventType])}
      rows={saved.rows} columns={columns}
      getRowId={row => JSON.stringify([row.field, row.provider1, row.provider2, row.informational, row.firstAt])}
      ariaLabel="Saved differences between providers" emptyText="No differences are saved for this day. That does not show the sources agreed."
      sourceDescription={`Saved differences · ${response.symbol} · ${response.eventType} · ${response.utcDate} UTC`}
      completePopulation={!partial && saved.unreadableRows === 0} exportLabel="Export saved differences" />
  </section>;
}
