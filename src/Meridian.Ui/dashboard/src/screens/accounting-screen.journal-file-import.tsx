import { useState, type ChangeEvent } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Select } from "@/components/ui/select";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { describeApiError, type ApiErrorDisplay } from "@/lib/api-errors";
import { pluralizeCount } from "@/lib/format";
import { accountingBasisDisplayName } from "@/screens/accounting-screen.basis-bridge.view-model";
import {
  acceptJournalFileImport, getGeneralLedgerImportProfile, previewJournalFileImport,
  type JournalFileImportCurrencyTotal, type JournalFileImportJournal, type JournalFileImportPreview, type JournalFileImportPreviewRequest,
  type JournalFileImportProfile, type JournalFileImportReceipt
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

const totalColumns: DenseDataTableColumn<JournalFileImportCurrencyTotal>[] = [
  { id: "currency", label: "Currency", rowHeader: true, render: (total) => total.currency },
  { id: "journals", label: "Journals", numeric: true, render: (total) => total.journalCount },
  { id: "source", label: "Debits in file", numeric: true, render: (total) => total.sourceDebits },
  { id: "new", label: "New", numeric: true, render: (total) => total.newDebits },
  { id: "duplicate", label: "Already imported", numeric: true, render: (total) => total.duplicateDebits },
  { id: "correction", label: "Revised", numeric: true, render: (total) => total.correctionDebits },
  { id: "invalid", label: "Rejected", numeric: true, render: (total) => total.invalidDebits }
];

const journalColumns: DenseDataTableColumn<JournalFileImportJournal>[] = [
  { id: "journal", label: "Journal", rowHeader: true, className: "font-mono", render: (journal) => journal.externalJournalId },
  { id: "date", label: "Date", render: (journal) => journal.accountingDate ?? "-" },
  { id: "currency", label: "Currency", render: (journal) => journal.currency ?? "-" },
  { id: "debits", label: "Debits", numeric: true, render: (journal) => journal.totalDebits ?? "-" },
  {
    id: "result", label: "Result", render: (journal) => <>
      {dispositionLabel[journal.disposition] ?? journal.disposition}
      {journal.issues.length > 0 ? <ul className="list-disc pl-5 text-xs text-muted-foreground">{journal.issues.map((issue, index) => <li key={`${issue.code}-${index}`}>{issue.message}</li>)}</ul> : null}
    </>
  }
];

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
  const previewDisabledReason = !ledgerBookId ? "Select a ledger book first."
    : !entityId.trim() ? "Enter the legal entity." : !file ? "Choose a journal file."
      : !profileText.trim() ? "Paste or load an import profile." : null;
  const acceptDisabledReason = !preview ? "Preview the file first."
    : receipt !== null ? "These drafts were already created. Preview again to import more."
      : newCount === 0 ? "No journal in this preview is new." : null;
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
          <Select id="journal-file-import-basis" value={basis}
            onChange={(event) => { setBasis(event.currentTarget.value as typeof basis); reset(); }}>
            {(["Primary", "Gaap", "Cash", "Tax", "Statutory"] as const).map((value) => <option key={value} value={value}>{accountingBasisDisplayName(value)}</option>)}
          </Select>
          <div className="flex flex-wrap gap-2">
            <Button type="button" variant="outline" onClick={loadTemplate}>Use the Meridian general-ledger.v1 profile</Button>
            <Button type="button" variant="outline" disabled={previewDisabledReason !== null} disabledReason={previewDisabledReason} onClick={runPreview}>
              {busy === "preview" ? "Previewing…" : "Preview import"}
            </Button>
            <Button type="button" disabled={acceptDisabledReason !== null} disabledReason={acceptDisabledReason} onClick={accept}>
              {busy === "accept" ? "Creating drafts…" : newCount > 0 ? `Create ${pluralizeCount(newCount, "draft")}` : "Create drafts"}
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
            <DenseDataTable columns={totalColumns} rows={preview.currencyTotals} ariaLabel="Totals by currency"
              getRowId={(total) => total.currency} emptyText="No journal has a single resolved currency." />
            <DenseDataTable columns={journalColumns} rows={preview.journals} ariaLabel="Journals in the file"
              getRowId={(journal) => journal.externalJournalId} emptyText="No journals were staged from this file." />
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
