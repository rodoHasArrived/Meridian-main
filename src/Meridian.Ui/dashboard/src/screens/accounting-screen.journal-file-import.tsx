import { useState, type ChangeEvent } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { describeApiError, type ApiErrorDisplay } from "@/lib/api-errors";
import {
  acceptJournalFileImport, getGeneralLedgerImportProfile, previewJournalFileImport,
  type JournalFileImportPreview, type JournalFileImportPreviewRequest, type JournalFileImportProfile, type JournalFileImportReceipt
} from "@/lib/journal-file-import-api";

interface JournalFileImportPanelProps {
  fundProfileId: string;
  ledgerBookId: string | null;
  entityId?: string | null;
  actor?: string;
}

const storageKey = (fundProfileId: string) => `meridian.journal-file-import.profile.${fundProfileId}`;

function readSavedProfile(fundProfileId: string) {
  try {
    return window.localStorage.getItem(storageKey(fundProfileId)) ?? "";
  } catch {
    return "";
  }
}

function saveProfile(fundProfileId: string, text: string) {
  try {
    window.localStorage.setItem(storageKey(fundProfileId), text);
  } catch {
    // Remembering the profile is a convenience; the import works without it.
  }
}

function readFileBase64(file: File) {
  return new Promise<string>((resolve, reject) => {
    const reader = new FileReader();
    reader.onerror = () => reject(new Error("The selected file could not be read."));
    reader.onload = () => {
      const value = String(reader.result ?? "");
      resolve(value.slice(value.indexOf(",") + 1));
    };
    reader.readAsDataURL(file);
  });
}

const dispositionLabel: Record<string, string> = {
  New: "New - becomes a draft",
  Duplicate: "Already imported",
  Correction: "Source revised - not applied",
  Invalid: "Rejected"
};

/**
 * Journal file import for the manual journal workbench. Preview is read-only; acceptance is bound
 * to the reviewed preview and creates drafts that still go through approval before posting.
 */
export function JournalFileImportPanel({ fundProfileId, ledgerBookId, entityId: initialEntityId, actor = "workstation-operator" }: JournalFileImportPanelProps) {
  const [entityId, setEntityId] = useState(initialEntityId ?? "");
  const [profileText, setProfileText] = useState(() => readSavedProfile(fundProfileId));
  const [basis, setBasis] = useState<JournalFileImportPreviewRequest["accountingBasis"]>("Primary");
  const [file, setFile] = useState<File | null>(null);
  const [request, setRequest] = useState<JournalFileImportPreviewRequest | null>(null);
  const [preview, setPreview] = useState<JournalFileImportPreview | null>(null);
  const [receipt, setReceipt] = useState<JournalFileImportReceipt | null>(null);
  const [busy, setBusy] = useState<"template" | "preview" | "accept" | null>(null);
  const [error, setError] = useState<ApiErrorDisplay | null>(null);

  const reset = () => {
    setPreview(null);
    setRequest(null);
    setReceipt(null);
    setError(null);
  };

  const loadTemplate = async () => {
    setBusy("template");
    setError(null);
    try {
      const template = await getGeneralLedgerImportProfile("meridian-export");
      setProfileText(JSON.stringify(template, null, 2));
      reset();
    } catch (cause) {
      setError(describeApiError(cause, "The general-ledger.v1 profile could not be loaded."));
    } finally {
      setBusy(null);
    }
  };

  const runPreview = async () => {
    if (!file || !ledgerBookId || !entityId.trim()) return;
    setBusy("preview");
    reset();
    try {
      let profile: JournalFileImportProfile;
      try {
        profile = JSON.parse(profileText) as JournalFileImportProfile;
      } catch {
        throw new Error("The import profile is not valid JSON.");
      }
      const next: JournalFileImportPreviewRequest = {
        fundProfileId, ledgerBookId, entityId: entityId.trim(), accountingBasis: basis, profile, fileName: file.name,
        contentBase64: await readFileBase64(file), actor
      };
      const result = await previewJournalFileImport(next);
      saveProfile(fundProfileId, profileText);
      setRequest(next);
      setPreview(result);
    } catch (cause) {
      setError(describeApiError(cause, "The journal file could not be previewed. Check the profile and file, then preview again."));
    } finally {
      setBusy(null);
    }
  };

  const accept = async () => {
    if (!request || !preview) return;
    setBusy("accept");
    setError(null);
    try {
      setReceipt(await acceptJournalFileImport(request, preview.previewFingerprint));
    } catch (cause) {
      setError(describeApiError(cause, "The drafts could not be created. Preview again before retrying; journals already created will show as already imported."));
    } finally {
      setBusy(null);
    }
  };

  const newCount = preview?.journals.filter((journal) => journal.disposition === "New").length ?? 0;
  const rejectedCount = preview?.journals.filter((journal) => journal.disposition === "Invalid").length ?? 0;
  const rejectedHref = preview && (rejectedCount > 0 || preview.fileIssues.length > 0)
    ? `data:text/csv;charset=utf-8,${encodeURIComponent(preview.rejectedRowsCsv)}` : null;

  return (
    <Card className="panel-surface min-w-0" aria-labelledby="journal-file-import-title">
      <CardHeader>
        <CardTitle id="journal-file-import-title">Import journals from a file</CardTitle>
        <CardDescription>
          Read a general-ledger journal file with a saved import profile. The preview changes nothing; accepting creates drafts that still need approval before posting.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        {!ledgerBookId ? <p className="text-sm text-muted-foreground">Select a ledger book to import journals into it.</p> : null}
        <fieldset disabled={busy !== null} className="min-w-0 space-y-3">
          <legend className="sr-only">Import source</legend>
          <label className="block text-sm font-medium" htmlFor="journal-file-import-file">Journal file (CSV)</label>
          <input id="journal-file-import-file" type="file" accept=".csv,.tsv,.txt,text/csv"
            onChange={(event: ChangeEvent<HTMLInputElement>) => { setFile(event.target.files?.[0] ?? null); reset(); }} />
          <label className="block text-sm font-medium" htmlFor="journal-file-import-profile">Import profile (JSON)</label>
          <textarea id="journal-file-import-profile" className="min-h-40 w-full rounded border border-border bg-background p-2 font-mono text-xs"
            value={profileText} onChange={(event) => { setProfileText(event.target.value); reset(); }} />
          <label className="block text-sm font-medium" htmlFor="journal-file-import-entity">Legal entity</label>
          <input id="journal-file-import-entity" className="w-full rounded border border-border bg-background p-1 text-sm" value={entityId}
            onChange={(event) => { setEntityId(event.target.value); reset(); }} />
          <label className="block text-sm font-medium" htmlFor="journal-file-import-basis">Accounting basis</label>
          <select id="journal-file-import-basis" className="rounded border border-border bg-background p-1 text-sm" value={basis}
            onChange={(event) => { setBasis(event.target.value as typeof basis); reset(); }}>
            {(["Primary", "Gaap", "Cash", "Tax", "Statutory"] as const).map((value) => <option key={value} value={value}>{value}</option>)}
          </select>
          <div className="flex flex-wrap gap-2">
            <Button type="button" variant="outline" onClick={loadTemplate}>Use the Meridian general-ledger.v1 profile</Button>
            <Button type="button" variant="outline" disabled={!file || !ledgerBookId || !entityId.trim() || !profileText.trim()} onClick={runPreview}>
              {busy === "preview" ? "Previewing…" : "Preview import"}
            </Button>
            <Button type="button" disabled={!preview || newCount === 0 || receipt !== null} onClick={accept}>
              {busy === "accept" ? "Creating drafts…" : `Create ${newCount} ${newCount === 1 ? "draft" : "drafts"}`}
            </Button>
          </div>
        </fieldset>

        {error ? <div role="alert" className="rounded border border-danger/35 bg-danger/10 p-3 text-sm text-danger"><p>{error.summary}</p>{error.details.length > 0 ? <ul className="mt-2 list-disc pl-5">{error.details.map((detail) => <li key={detail}>{detail}</li>)}</ul> : null}</div> : null}

        {preview ? (
          <section aria-labelledby="journal-file-import-preview" className="space-y-3">
            <h3 id="journal-file-import-preview" className="text-sm font-semibold">Preview</h3>
            {!preview.schemaCompatible ? <p className="text-sm text-danger">The file does not match this profile revision. Update the profile, then preview again.</p> : null}
            {preview.fileIssues.length > 0 ? <ul className="list-disc pl-5 text-sm">{preview.fileIssues.map((issue, index) => <li key={`${issue.code}-${index}`}>{issue.rowNumber ? `Row ${issue.rowNumber}: ` : ""}{issue.message}</li>)}</ul> : null}
            {preview.unmappedAccounts.length > 0 ? <p className="text-sm">Accounts without a mapping: {preview.unmappedAccounts.join(", ")}</p> : null}
            {preview.unresolvedCurrencyJournalCount ? <p className="text-sm">{preview.unresolvedCurrencyJournalCount} {preview.unresolvedCurrencyJournalCount === 1 ? "journal has" : "journals have"} no single currency and {preview.unresolvedCurrencyJournalCount === 1 ? "is" : "are"} left out of the currency totals.</p> : null}
            {preview.notCarriedColumns.length > 0 ? <p className="text-xs text-muted-foreground">Columns not imported: {preview.notCarriedColumns.join(", ")}</p> : null}
            <table className="w-full text-sm">
              <caption className="sr-only">Totals by currency</caption>
              <thead><tr><th scope="col" className="text-left">Currency</th><th scope="col" className="text-right">Journals</th><th scope="col" className="text-right">Debits in file</th><th scope="col" className="text-right">New</th><th scope="col" className="text-right">Already imported</th><th scope="col" className="text-right">Revised</th><th scope="col" className="text-right">Rejected</th></tr></thead>
              <tbody>{preview.currencyTotals.map((total) => (
                <tr key={total.currency}><th scope="row" className="text-left">{total.currency}</th><td className="text-right">{total.journalCount}</td><td className="text-right">{total.sourceDebits}</td><td className="text-right">{total.newDebits}</td><td className="text-right">{total.duplicateDebits}</td><td className="text-right">{total.correctionDebits}</td><td className="text-right">{total.invalidDebits}</td></tr>
              ))}</tbody>
            </table>
            <table className="w-full text-sm">
              <caption className="sr-only">Journals in the file</caption>
              <thead><tr><th scope="col" className="text-left">Journal</th><th scope="col" className="text-left">Date</th><th scope="col" className="text-left">Currency</th><th scope="col" className="text-right">Debits</th><th scope="col" className="text-left">Result</th></tr></thead>
              <tbody>{preview.journals.map((journal) => (
                <tr key={journal.externalJournalId}>
                  <th scope="row" className="text-left font-mono">{journal.externalJournalId}</th>
                  <td>{journal.accountingDate ?? "-"}</td>
                  <td>{journal.currency ?? "-"}</td>
                  <td className="text-right">{journal.totalDebits ?? "-"}</td>
                  <td>{dispositionLabel[journal.disposition] ?? journal.disposition}{journal.issues.length > 0 ? <ul className="list-disc pl-5 text-xs text-muted-foreground">{journal.issues.map((issue, index) => <li key={`${issue.code}-${index}`}>{issue.message}</li>)}</ul> : null}</td>
                </tr>
              ))}</tbody>
            </table>
            {rejectedHref ? <a className="text-sm underline" href={rejectedHref} download="rejected-journal-rows.csv">Download rejected rows to correct and re-import</a> : null}
          </section>
        ) : null}

        <p role="status" aria-live="polite" className="text-sm text-muted-foreground">
          {receipt
            ? `Created ${receipt.createdDrafts.length} ${receipt.createdDrafts.length === 1 ? "draft" : "drafts"}; ${receipt.skippedDuplicates.length} already imported; ${receipt.unappliedCorrections.length} revised in the source and not applied; ${receipt.rejectedJournals.length} rejected. Submit the drafts for approval in the journal workbench.`
            : preview ? `${newCount} new, ${rejectedCount} rejected of ${preview.journals.length} journals.` : "Choose a file and a profile, then preview."}
        </p>
      </CardContent>
    </Card>
  );
}
