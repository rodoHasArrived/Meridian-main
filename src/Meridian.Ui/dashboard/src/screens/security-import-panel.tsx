import { VALUE_STATE_LABELS } from "@/lib/format";
import { useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { describeApiError, isApiError } from "@/lib/api-errors";
import { SecurityImportBatch } from "./security-import-batch";
import { isBatchId, planSecurityImport, type ImportOutcome, type SecurityImportFile, type SecurityImportPlan } from "@/lib/api/security-import.api";

const labels: Record<ImportOutcome, string> = {
  Create: "New", Unchanged: "Unchanged", AmendProposal: "Changed", Ambiguous: "Ambiguous",
  Invalid: "Invalid", Refused: "Refused", Duplicate: "Duplicate"
};
const pageSize = 50;

export function SecurityImportPanel() {
  const [file, setFile] = useState<File>();
  const [reviewed, setReviewed] = useState<SecurityImportFile>();
  const [plan, setPlan] = useState<SecurityImportPlan>();
  const [batchBusy, setBatchBusy] = useState(false);
  const [reserved, setReserved] = useState(false);
  const [generation, setGeneration] = useState(0);
  const initial = new URLSearchParams(window.location.search).get("securityImportBatch") ?? "";
  const initialId = generation === 0 && isBatchId(initial) ? initial : undefined;
  const [busy, setBusy] = useState(false);
  const [attempted, setAttempted] = useState(false);
  const [staged, setStaged] = useState(false);
  const [error, setError] = useState("");
  const [page, setPage] = useState(0);
  const [filter, setFilter] = useState<"all" | "review" | "new">("all");
  const running = useRef(false);

  function reset(selected?: File) {
    setFile(selected);
    setGeneration(current => current + 1);
    setReserved(false);
    setReviewed(undefined);
    setPlan(undefined);
    setAttempted(false);
    setStaged(false);
    setError("");
    setPage(0);
    setFilter("all");
  }

  async function execute(stage: boolean) {
    if (!file || batchBusy || running.current || (stage && (!reviewed || attempted || reserved))) return;
    running.current = true;
    setBusy(true);
    setError("");
    setPage(0);
    setFilter("all");
    if (stage) setAttempted(true);
    else reset(file);
    try {
      const fileExtension = file.name.match(/\.(csv|json)$/i)?.[0]?.toLowerCase();
      if (!fileExtension || file.size === 0) {
        setError("Choose a non-empty CSV or JSON file.");
        return;
      }
      // The second request uses the exact contents reviewed, even if the local file changed.
      const payload = stage ? reviewed! : { fileExtension, fileContent: await file.text() };
      const result = await planSecurityImport(payload, stage);
      setPlan(result);
      if (stage) setStaged(true);
      else setReviewed(payload);
    } catch (failure) {
      if (isApiError(failure) && [401, 403].includes(failure.status)) {
        setError(stage ? "Creating drafts requires ModifySecurityMaster permission." : "You do not have permission to preview this file.");
      } else if (stage) {
        setError("Staging was interrupted. Some drafts may already exist. Check pending revisions before previewing this file again.");
      } else setError(describeApiError(failure, "The file could not be previewed. Check the format and try again.").summary);
    } finally {
      running.current = false;
      setBusy(false);
    }
  }

  const newRows = plan?.rows.filter(row => row.disposition === "Create") ?? [];
  const eligible = newRows.filter(row => row.batchEligible ?? row.issues.length === 0);
  const eligibleNumbers = new Set(eligible.map(row => row.sourceRowNumber));
  const drafts = newRows.filter(row => row.pendingRevisionId).length;
  const results = plan ? [
    ...plan.rows.map(row => ({
      number: row.sourceRowNumber, identifier: row.primaryIdentifier, outcome: row.disposition === "Create" && !eligibleNumbers.has(row.sourceRowNumber) ? "Warning" : labels[row.disposition],
      draft: row.pendingRevisionId, details: [
        row.message, ...row.issues.map(issue => [issue.code, issue.message, issue.suggestedAction].filter(Boolean).join(" ")),
        row.changedFields.length ? "Changed fields " + row.changedFields.join(", ") : "",
        row.matchedSecurityId, ...row.candidateSecurityIds.filter(id => id !== row.matchedSecurityId)
      ].filter(Boolean).join(" · ")
    })),
    ...plan.parseRefusals.map(row => ({
      number: row.sourceRowNumber, identifier: null, outcome: "Parse error", draft: null, details: row.message
    }))
  ].sort((a, b) => a.number - b.number) : [];
  const needsReview = results.filter(row => row.outcome !== "New" && row.outcome !== "Unchanged");
  const visible = filter === "review" ? needsReview : filter === "new" ? results.filter(row => row.outcome === "New") : results;
  const pageCount = Math.ceil(visible.length / pageSize);
  return <details open={initialId ? true : undefined} className="rounded-md border p-3 text-sm">
    <summary className="cursor-pointer font-semibold">Import securities from CSV or JSON</summary>
    <div className="mt-3 space-y-3">
      <p>Preview the file against current identifiers and terms. Only new securities can become drafts. Review changes and conflicts individually.</p>
      <div className="flex flex-wrap items-end gap-3">
        <label className="min-w-0">Security file<Input type="file" accept=".csv,.json" disabled={busy || batchBusy}
          onChange={event => reset(event.target.files?.[0])} /></label>
        <Button type="button" variant="outline" size="sm" disabled={!file || busy || batchBusy} onClick={() => void execute(false)}>Preview file</Button>
      </div>
      {error && <p role="alert">{error}</p>}
      {busy && <p role="status">{attempted ? "Staging creation drafts…" : "Checking file…"}</p>}
      {plan?.fileError && <div role="alert">{[...new Set([plan.fileError, ...plan.parseErrors])].map(message => <p key={message}>{message}</p>)}</div>}
      {plan && !plan.fileError && (
        <p role="status" className="break-words">{file?.name} · {results.length} {results.length === 1 ? "row" : "rows"} · {newRows.length} new · {needsReview.length} {needsReview.length === 1 ? "needs" : "need"} review
          {staged ? ` · ${drafts} ${drafts === 1 ? "draft" : "drafts"} staged. Review and publication are still required.` : " · Preview only."}</p>
      )}
      <SecurityImportBatch key={generation} initialId={initialId} disabled={busy} start={setBatchBusy}
        file={attempted ? undefined : reviewed} eligibleRows={eligible.map(row => row.sourceRowNumber)}
        reserve={() => setReserved(true)} staged={result => {
          setPlan(result);
          setAttempted(true);
          setStaged(true);
          setPage(0);
          setFilter("all");
        }} />
      {eligible.length > 500 && <p>Batch review supports up to 500 eligible rows. Split this file to use it.</p>}
      {plan && !plan.fileError && <>
        {newRows.length > 0 && !attempted && !reserved && (newRows.length > 1 ? (
          <details>
            <summary className="w-fit cursor-pointer">Stage drafts for individual review</summary>
            <div className="mt-2 flex flex-wrap items-center gap-3">
              <p>Each new security needs a separate submission and approval. This rechecks every row, including hidden rows.</p>
              <Button type="button" size="sm" variant="outline" disabled={busy || batchBusy} onClick={() => void execute(true)}>
                Stage {newRows.length} individual drafts
              </Button>
            </div>
          </details>
        ) : (
          <div className="flex flex-wrap items-center gap-3">
            <Button type="button" size="sm" disabled={busy || batchBusy} onClick={() => void execute(true)}>Stage individual draft</Button>
            <span>Rechecks the whole file, including hidden rows. No records will be published.</span>
          </div>
        ))}
        {staged && drafts !== newRows.length && <p role="alert">Some new rows have no confirmed draft. Check the row results.</p>}
        {results.length > 0 && <div role="group" aria-label="Show import rows" className="flex flex-wrap gap-2">
          {(["all", "new", "review"] as const).map(mode => <Button key={mode} size="sm" variant={filter === mode ? "default" : "outline"} type="button"
            aria-pressed={filter === mode} onClick={() => { setPage(0); setFilter(mode); }}>
            {{ all: "All rows", new: "New securities", review: "Needs review" }[mode]}</Button>)}
        </div>}
        {!visible.length ? <p>No rows in this view.</p> :
          <div className="security-master-review-rows">
            <DenseDataTable
              ariaLabel="Import results"
              caption={`Review results for ${file?.name}`}
              rows={visible.slice(page * pageSize, (page + 1) * pageSize)}
              emptyText="No rows in this view."
              getRowId={row => String(row.number)}
              columns={[
                { id: "line", label: plan.sourceRowKind === "csvLine" ? "CSV line" : "JSON item",
                  rowHeader: true, className: "font-mono", render: row => row.number },
                { id: "identifier", label: "Identifier", className: "break-all font-mono", render: row => row.identifier || VALUE_STATE_LABELS.unavailable },
                { id: "outcome", label: "Outcome", render: row => row.outcome },
                { id: "details", label: "Details", className: "break-words", render: row => row.details || VALUE_STATE_LABELS.notApplicable },
                { id: "draft", label: "Draft revision", className: "break-all font-mono", render: row => row.draft || VALUE_STATE_LABELS.notApplicable }
              ]}
            />
          </div>}
        {pageCount > 1 && <div className="flex items-center gap-3">
          <Button type="button" variant="outline" size="sm" disabled={page === 0} onClick={() => setPage(page - 1)}>Previous rows</Button>
          <span aria-live="polite">Page {page + 1} of {pageCount}</span>
          <Button type="button" variant="outline" size="sm" disabled={page + 1 === pageCount} onClick={() => setPage(page + 1)}>Next rows</Button>
        </div>}
      </>}
    </div>
  </details>;
}
