import { LiabilityControls } from "./liability-controls";
import { useEffect, useId, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { FileUpload } from "@/components/ui/file-upload";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { checkAssetLiabilityFinancing, readLiabilityProfileCsv } from "@/lib/api/asset-liability.api";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { downloadCsv, serializeCsv } from "@/lib/csv";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { AlmFinancingCheck, AlmFinancingRecordKind, AlmLiabilityCsvImportResult, AlmLiabilityCsvIssue, AlmLiabilityProfile } from "@/types/asset-liability.types";

const recordLabels: Record<AlmFinancingRecordKind, string> = { AccountCashForecast: "Account cash forecast", IntercompanyLoan: "Intercompany loan" };
const TEMPLATE = serializeCsv(["flowId", "paymentDate", "currency", "amount", "basis", "category", "note"], [
  ["example-1", "2027-01-31", "USD", "1250.50", "Contractual", "Loan interest", "Replace these example rows"],
  ["example-2", "2027-06-30", "USD", "40000", "Projected", "Benefit payment", "Projected rows need a stated assumption"]
]);

const issueText = (issue: AlmLiabilityCsvIssue) => (issue.row == null ? issue.message : `Row ${issue.row}: ${issue.message}`);

/** Matches prompt a review. An unchecked source is always named, so silence never reads as "no duplicates". */
export function FinancingCheckNotice({ check }: { check: AlmFinancingCheck }) {
  const unchecked = check.sources.filter((source) => !source.checked);
  const compared = check.sources.filter((source) => source.checked).map((source) => `${recordLabels[source.kind]} (${source.recordsCompared})`).join(", ");
  return <div className="space-y-2">
    {check.matches.length ? <>
      <StatusBanner tone="warning" title="Some liabilities may already be recorded in Meridian"
        detail="Review each one. The analysis uses only the liabilities in the profile, so keep a payment there once and do not also count the recorded one. Nothing was removed or changed." />
      <DenseDataTable ariaLabel="Possible duplicate financing" caption={`Possible duplicates${check.matchesOmitted ? ` · ${check.matchesOmitted} more not shown` : ""}`} emptyText="No matches."
        rows={check.matches.map((match, index) => ({ ...match, index }))} getRowId={(match) => String(match.index)}
        columns={[
          { id: "flow", label: "Liability", className: "break-all", render: (match) => match.flowId },
          { id: "date", label: "Payment date", render: (match) => match.paymentDate },
          { id: "amount", label: "Amount", align: "right", className: "font-mono", render: (match) => `${bondDecimalText(match.amount, VALUE_STATE_LABELS.unavailable)} ${match.currency}` },
          { id: "record", label: "Recorded as", className: "break-all", render: (match) => `${recordLabels[match.recordKind]} · ${match.recordName} · ${match.recordId}` },
          { id: "strength", label: "Match", render: (match) => match.strength },
          { id: "reason", label: "Why", render: (match) => match.reason }
        ]} />
    </> : compared ? <p className="text-xs text-muted-foreground">No duplicates found among the records compared: {compared}.</p> : null}
    {unchecked.length ? <StatusBanner tone="warning" title="Not every record could be checked for duplicates"
      detail={<ul>{unchecked.map((source) => <li key={source.kind}>{recordLabels[source.kind]}: {source.detail}</li>)}</ul>} /> : null}
  </div>;
}

/** Checks a run's liabilities against the records the current user can read now; the run itself is unchanged. */
export function RunFinancingCheck({ bookId, accountId, runId, check = checkAssetLiabilityFinancing }: { bookId: string; accountId: string; runId: string; check?: typeof checkAssetLiabilityFinancing }) {
  const [result, setResult] = useState<AlmFinancingCheck | null>(null); const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    const controller = new AbortController(); setResult(null); setError(null);
    check(bookId.trim(), accountId.trim(), runId, { signal: controller.signal })
      .then((next) => { if (!controller.signal.aborted) setResult(next); })
      .catch((failure) => { if (!controller.signal.aborted) setError(describeApiError(failure, "Try again by reopening the run.").summary); });
    return () => controller.abort();
  }, [bookId, accountId, runId, check]);
  if (error) return <StatusBanner tone="warning" title="Liabilities were not checked for duplicates" detail={error} />;
  return result ? <FinancingCheckNotice check={result} /> : null;
}

/** Reads a CSV of liability payments into the profile above the analysis. A file with any error is refused as a whole. */
export function LiabilityCsvImport({ bookId, accountId, onImported, read = readLiabilityProfileCsv }: {
  bookId: string; accountId: string; onImported: (profile: AlmLiabilityProfile) => void; read?: typeof readLiabilityProfileCsv;
}) {
  const id = useId();
  const [file, setFile] = useState<File | null>(null); const [profileId, setProfileId] = useState(""); const [name, setName] = useState("");
  const [version, setVersion] = useState("v1"); const [source, setSource] = useState(""); const [currency, setCurrency] = useState(""); const [assumptions, setAssumptions] = useState("");
  const [result, setResult] = useState<AlmLiabilityCsvImportResult | null>(null); const [error, setError] = useState<string | null>(null); const [pending, setPending] = useState(false);
  const active = useRef<AbortController | null>(null); useEffect(() => () => active.current?.abort(), []);
  function edit(change: () => void) { active.current?.abort(); setPending(false); setResult(null); setError(null); change(); }

  async function run() {
    active.current?.abort(); const controller = new AbortController(); active.current = controller; setError(null); setResult(null);
    if (!bookId.trim() || !accountId.trim()) { setError("Enter an account and ledger book first."); return; }
    if (!file) { setError("Choose a CSV file."); return; }
    if (![profileId, name, version, source].every((value) => value.trim())) { setError("Enter a profile ID, name, version and source."); return; }
    if (file.size > 2_000_000) { setError("The file is larger than 2 MB."); return; }
    setPending(true);
    try {
      const csv = await file.text(); if (controller.signal.aborted) return;
      const response = await read(bookId.trim(), accountId.trim(), {
        csv, profileId: profileId.trim(), name: name.trim(), version: version.trim(), source: source.trim(),
        assumptions: assumptions.split("\n").map((line) => line.trim()).filter(Boolean), ...(currency.trim() ? { defaultCurrency: currency.trim() } : {})
      }, { signal: controller.signal });
      if (controller.signal.aborted) return;
      setResult(response); if (response.profile) onImported(response.profile);
    } catch (failure) { if (!controller.signal.aborted) setError(describeApiError(failure, "The file could not be read.").summary); }
    finally { if (!controller.signal.aborted) setPending(false); }
  }

  return <details className="rounded border border-border p-3"><summary className="cursor-pointer text-sm font-medium">Import liabilities from CSV</summary><div className="mt-3 space-y-3">
    <p className="text-xs text-muted-foreground">Columns: paymentDate (YYYY-MM-DD), amount and basis (Contractual or Projected) are required; currency, flowId, category and note are optional. Leave an amount blank when it is unknown. The file replaces the liability profile below, and is checked against payments and intercompany loans Meridian already records.</p>
    <FileUpload label="Liability CSV file" accept=".csv,text/csv" multiple={false} disabled={pending} onFilesSelected={(files) => edit(() => setFile(files[0] ?? null))} />
    <FormGrid columns={2}>
      <FormRow label="Profile ID" labelFor={`${id}-profile-id`}><Input id={`${id}-profile-id`} value={profileId} onChange={(e) => edit(() => setProfileId(e.target.value))} /></FormRow>
      <FormRow label="Profile name" labelFor={`${id}-name`}><Input id={`${id}-name`} value={name} onChange={(e) => edit(() => setName(e.target.value))} /></FormRow>
      <FormRow label="Profile version" labelFor={`${id}-version`}><Input id={`${id}-version`} value={version} onChange={(e) => edit(() => setVersion(e.target.value))} /></FormRow>
      <FormRow label="Source of the figures" labelFor={`${id}-source`}><Input id={`${id}-source`} value={source} onChange={(e) => edit(() => setSource(e.target.value))} /></FormRow>
      <FormRow label="Currency for the whole file" labelFor={`${id}-currency`} hint="Only when the file has no currency column."><Input id={`${id}-currency`} value={currency} onChange={(e) => edit(() => setCurrency(e.target.value.toUpperCase()))} /></FormRow>
      <FormRow label="Assumptions, one per line" labelFor={`${id}-assumptions`} hint="Required when any row is Projected."><textarea id={`${id}-assumptions`} value={assumptions} onChange={(e) => edit(() => setAssumptions(e.target.value))} className="min-h-12 w-full rounded border border-border bg-background p-2 text-xs" /></FormRow>
    </FormGrid>
    <div className="flex flex-wrap gap-2">
      <Button type="button" variant="outline" disabled={pending} onClick={() => void run()}>Import liabilities</Button>
      <Button type="button" variant="outline" onClick={() => downloadCsv("liability-template.csv", TEMPLATE)}>Download CSV template</Button>
    </div>
    {error ? <StatusBanner role="alert" tone="danger" title="Liabilities were not imported" detail={error} /> : null}
    {result && !result.profile ? <StatusBanner role="alert" tone="danger" title="Nothing was imported. Correct the file and try again." detail={<ul>{result.errors.map((issue, index) => <li key={index}>{issueText(issue)}</li>)}</ul>} /> : null}
    {result?.profile ? <StatusBanner role="status" tone="info" title={`${result.profile.flows.length} liabilities imported into the profile below`} detail={result.warnings.length ? <ul>{result.warnings.map((issue, index) => <li key={index}>{issueText(issue)}</li>)}</ul> : undefined} /> : null}
    {result?.profile && <LiabilityControls imported={result.profile} />}
    {result?.financingCheck ? <FinancingCheckNotice check={result.financingCheck} /> : null}
  </div></details>;
}
