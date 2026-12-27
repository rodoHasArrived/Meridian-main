import { useEffect, useId, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { FileUpload } from "@/components/ui/file-upload";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { importBondMarketObservationsCsv } from "@/lib/api/bond-workflow.api";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { downloadCsv, serializeCsv } from "@/lib/csv";
import { formatEnumLabel } from "@/lib/display-labels";
import type { BondMarketCsvImportResult, BondMarketCsvIssue, BondMarketCsvRow } from "@/types/bond-workflow.types";

const MAX_BYTES = 4_000_000;
const TEMPLATE = serializeCsv(
  ["kind", "seriesKey", "economicDate", "unit", "value", "securityId", "currency", "rating", "ratingAgency", "quoteCategory", "priceBasis", "settlementDate", "revision"],
  [
    ["Quote", "EXAMPLE-EVAL", "2026-11-30", "PercentOfPar", "99.875", "00000000-0000-0000-0000-000000000001", "USD", "", "", "EvaluatedValuation", "Clean", "2026-12-02", "1"],
    ["Fixing", "SOFR", "2026-11-27", "Percent", "4.31", "", "USD", "", "", "", "", "", "1"],
    ["PrincipalFactor", "EXAMPLE-FACTOR", "2026-11-25", "PrincipalFactor", "0.84215", "00000000-0000-0000-0000-000000000001", "", "", "", "", "", "", "1"],
    ["CreditRating", "EXAMPLE-RATING", "2026-11-30", "Rating", "", "00000000-0000-0000-0000-000000000001", "", "BBB+", "Example Ratings", "", "", "", "1"]
  ]);
// The words a file must contain, shown exactly as they are typed in it.
const KIND_VALUES = ["Quote", "Fixing", "InflationIndex", "PrincipalFactor", "CreditRating"];
const STATUS_LABELS: Record<BondMarketCsvRow["status"], string> = { New: "New", Correction: "Correction", AlreadyRetained: "Already stored" };

const issueText = (issue: BondMarketCsvIssue) => (issue.row == null ? issue.message : `Row ${issue.row}: ${issue.message}`);
const issueList = (issues: BondMarketCsvIssue[]) => <ul>{issues.map((issue, index) => <li key={index}>{issueText(issue)}</li>)}</ul>;

/**
 * Stores a file of quotes, fixings, factors and ratings from a source with no connector. The file is checked first
 * and stored only on a second, explicit step; a file with any refused row is refused as a whole.
 */
export function BondMarketCsvImport({ onStored, send = importBondMarketObservationsCsv }: { onStored?: () => void; send?: typeof importBondMarketObservationsCsv }) {
  const id = useId();
  const [file, setFile] = useState<File | null>(null); const [providerId, setProviderId] = useState(""); const [sourceName, setSourceName] = useState("");
  const [reference, setReference] = useState("");
  const [result, setResult] = useState<BondMarketCsvImportResult | null>(null); const [error, setError] = useState<string | null>(null); const [pending, setPending] = useState(false);
  const active = useRef<AbortController | null>(null); useEffect(() => () => active.current?.abort(), []);
  // Any edit discards the checked result, so what is stored is always the file and source that were checked.
  // The fields are disabled while a request is in flight: a store already sent cannot be taken back by an edit.
  function edit(change: () => void) { active.current?.abort(); setPending(false); setResult(null); setError(null); change(); }

  async function run(commit: boolean) {
    active.current?.abort(); const controller = new AbortController(); active.current = controller; setError(null);
    if (!file) { setError("Choose a CSV file."); return; }
    if (![providerId, sourceName].every((value) => value.trim())) { setError("Enter the source's identifier and name."); return; }
    if (file.size > MAX_BYTES) { setError("The file is larger than 4 MB. Split it."); return; }
    setPending(true);
    try {
      const csv = await file.text(); if (controller.signal.aborted) return;
      const response = await send({ csv, providerId: providerId.trim(), sourceName: sourceName.trim(), evidenceReference: reference.trim() || file.name, commit,
        ...(commit && result?.fileSha256 ? { expectedFileSha256: result.fileSha256 } : {}) }, { signal: controller.signal });
      if (controller.signal.aborted) return;
      setResult(response); if (response.committed) onStored?.();
    } catch (failure) { if (!controller.signal.aborted) { setResult(null); setError(describeApiError(failure, "The file could not be read.").summary); } }
    finally { if (!controller.signal.aborted) setPending(false); }
  }

  const toStore = result?.accepted ? result.newCount + result.correctionCount : 0;
  return <details className="rounded border border-border p-3"><summary className="cursor-pointer text-sm font-medium">Import market inputs from a CSV file</summary><div className="mt-3 space-y-3">
    <p className="text-xs text-muted-foreground">For a pricing file, custodian factor file or ratings file from a source Meridian has no connector for. Required columns: kind (<code>{KIND_VALUES.join(", ")}</code>), seriesKey, economicDate (YYYY-MM-DD) and unit. A quote also needs securityId, currency, quoteCategory, priceBasis (Clean or Dirty) and settlementDate. Units are never guessed and a blank value is never read as zero. Storing a file selects no valuation price and posts nothing to the ledger.</p>
    <FileUpload label="Market input CSV file" accept=".csv,text/csv" multiple={false} disabled={pending} onFilesSelected={(files) => edit(() => setFile(files[0] ?? null))} />
    <FormGrid columns={2}>
      <FormRow label="Source identifier" labelFor={`${id}-provider`} hint="Lower-case letters, digits and hyphens, such as acme-pricing. Use the same one for every file from this source."><Input id={`${id}-provider`} disabled={pending} value={providerId} onChange={(e) => edit(() => setProviderId(e.target.value.toLowerCase()))} /></FormRow>
      <FormRow label="Source name" labelFor={`${id}-source`}><Input id={`${id}-source`} disabled={pending} value={sourceName} onChange={(e) => edit(() => setSourceName(e.target.value))} /></FormRow>
      <FormRow label="Delivery reference" labelFor={`${id}-reference`} hint="Where the file came from. The file name is used when this is blank."><Input id={`${id}-reference`} disabled={pending} value={reference} onChange={(e) => edit(() => setReference(e.target.value))} /></FormRow>
    </FormGrid>
    <div className="flex flex-wrap gap-2">
      <Button type="button" variant="outline" disabled={pending} onClick={() => void run(false)}>Check file</Button>
      <Button type="button" disabled={pending || !result?.accepted || result.committed || toStore === 0} onClick={() => void run(true)}>{toStore > 0 && !result?.committed ? `Store ${toStore} observations` : "Store observations"}</Button>
      <Button type="button" variant="outline" onClick={() => downloadCsv("bond-market-inputs-template.csv", TEMPLATE)}>Download CSV template</Button>
    </div>
    {error ? <StatusBanner role="alert" tone="danger" title="The file was not read" detail={error} /> : null}
    {result && !result.accepted ? <StatusBanner role="alert" tone="danger" title="Nothing was stored. Correct the file and check it again." detail={issueList(result.errors)} /> : null}
    {result?.accepted ? <StatusBanner role="status" tone={result.committed ? "success" : "info"}
      title={result.committed
        ? `${result.appendedCount} observations stored from ${result.rows} rows`
        : `${result.rows} rows read: ${result.newCount} new, ${result.correctionCount} corrections, ${result.alreadyRetainedCount} already stored. Nothing is stored yet.`}
      detail={<>{result.warnings.length ? issueList(result.warnings) : null}{result.fileSha256 ? <p className="break-all font-mono">File SHA-256 {result.fileSha256}</p> : null}</>} /> : null}
    {result?.accepted && result.previewRows.length ? <DenseDataTable ariaLabel="Rows read from the file"
      caption={`Rows read from the file${result.previewRowsOmitted ? ` · ${result.previewRowsOmitted} more not shown` : ""}`} emptyText="No rows."
      maxVisibleRows={null} rows={result.previewRows} getRowId={(row) => String(row.row)}
      columns={[
        { id: "row", label: "Row", align: "right", render: (row) => row.row },
        { id: "status", label: "Status", render: (row) => STATUS_LABELS[row.status] },
        { id: "kind", label: "Kind", render: (row) => formatEnumLabel(row.kind) },
        { id: "series", label: "Series", className: "break-all", render: (row) => row.seriesKey },
        { id: "date", label: "Economic date", render: (row) => row.economicDate },
        { id: "value", label: "Value", align: "right", className: "font-mono", render: (row) => row.rating ?? bondDecimalText(row.value) },
        { id: "unit", label: "Unit", render: (row) => `${formatEnumLabel(row.unit)}${row.currency ? ` · ${row.currency}` : ""}` },
        { id: "revision", label: "Revision", align: "right", render: (row) => row.revision }
      ]} /> : null}
  </div></details>;
}
