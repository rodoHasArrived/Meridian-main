import { useCallback, useEffect, useRef, useState, type ChangeEvent } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { StatusBadge } from "@/design-system/status";
import { describeApiError, type ApiErrorDisplay } from "@/lib/api-errors";
import { readFileBase64 } from "@/lib/file-base64";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import { accountingBasisDisplayName } from "@/screens/accounting-screen.basis-bridge.view-model";
import {
  acceptJournalFileImport, getGeneralLedgerImportProfile, inspectJournalFile, listJournalImportProfiles, listJournalImportReceipts, previewJournalFileImport,
  type JournalFileImportCurrencyTotal, type JournalFileImportJournal, type JournalFileImportPreview, type JournalFileImportPreviewRequest,
  type JournalFileImportProfile, type JournalFileImportProfileList, type JournalFileImportProfileRecord, type JournalFileImportReceipt,
  type JournalFileImportReceiptList, type JournalFileImportReceiptRecord, type LedgerFileLayout
} from "@/lib/journal-file-import-api";
import {
  EMPTY_JOURNAL_PROFILE_FORM, describePossibleDuplicates, describeProfileRecord, describeReceipt, parseProfileText, profileLabel, profileToForm, withUnmappedAccounts,
  type JournalProfileForm
} from "@/screens/accounting-journal-file-import.view-model";
import { JournalImportProfileEditor, type AccountOption } from "@/screens/accounting-screen.journal-file-import-profile";
import { saveBlob } from "@/screens/portfolio-exchange-shared";

interface JournalFileImportPanelProps {
  fundProfileId: string;
  ledgerBookId: string | null;
  entityId?: string | null;
  actor?: string;
  /** Accounts of the fund's chart that a file's accounts can be matched to. */
  accountOptions?: AccountOption[];
}

// Earlier versions kept the only copy of a profile here. It is offered for saving, then removed.
const storageKey = (fundProfileId: string) => `meridian.journal-file-import.profile.${fundProfileId}`;

function readBrowserProfile(fundProfileId: string): JournalFileImportProfile | null {
  try {
    return parseProfileText(window.localStorage.getItem(storageKey(fundProfileId)) ?? "");
  } catch {
    return null;
  }
}

function forgetBrowserProfile(fundProfileId: string) {
  try {
    window.localStorage.removeItem(storageKey(fundProfileId));
  } catch {
    // It is only offered again.
  }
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

const receiptColumns: DenseDataTableColumn<JournalFileImportReceiptRecord>[] = [
  { id: "file", label: "File", rowHeader: true, render: (receipt) => receipt.fileName || "Unnamed file" },
  { id: "when", label: "Accepted", render: (receipt) => formatTimestamp(receipt.startedAtUtc) },
  { id: "actor", label: "By", render: (receipt) => receipt.actor },
  { id: "profile", label: "Profile", render: (receipt) => `${receipt.profile.profileId}, revision ${receipt.profile.revision}` },
  { id: "result", label: "Result", render: (receipt) => <StatusBadge status={describeReceipt(receipt).severity} label={describeReceipt(receipt).label} /> },
  { id: "drafts", label: "Drafts", render: (receipt) => describeReceipt(receipt).detail },
  { id: "left", label: "Not imported", render: (receipt) => [
    [receipt.rejectedJournals.length, "rejected"], [receipt.unappliedCorrections.length, "revised"], [receipt.skippedDuplicates.length, "already imported"]
  ].filter(([count]) => count).map(([count, label]) => `${count} ${label}`).join(", ") || "None" }
];

type Editing = { form: JournalProfileForm; revises: JournalFileImportProfileRecord | null; fromBrowser?: boolean };

/**
 * Journal file import for the manual journal workbench. A saved profile says how to read a ledger's
 * files. Preview is read-only; acceptance is bound to the reviewed preview and creates drafts that
 * still go through approval before posting.
 */
export function JournalFileImportPanel({
  fundProfileId, ledgerBookId, entityId: initialEntityId, actor = "workstation-operator", accountOptions = []
}: JournalFileImportPanelProps) {
  const [entityId, setEntityId] = useState(initialEntityId ?? "");
  const [profiles, setProfiles] = useState<JournalFileImportProfileList | null>(null);
  const [profilesError, setProfilesError] = useState<string | null>(null);
  const [profileId, setProfileId] = useState("");
  const [browserProfile, setBrowserProfile] = useState(() => readBrowserProfile(fundProfileId));
  const [editing, setEditing] = useState<Editing | null>(null);
  const [basis, setBasis] = useState<JournalFileImportPreviewRequest["accountingBasis"]>("Primary");
  const [file, setFile] = useState<{ name: string; contentBase64: string } | null>(null);
  const [layout, setLayout] = useState<LedgerFileLayout | null>(null);
  const [request, setRequest] = useState<JournalFileImportPreviewRequest | null>(null);
  const [preview, setPreview] = useState<JournalFileImportPreview | null>(null);
  const [receipt, setReceipt] = useState<JournalFileImportReceipt | null>(null);
  const [receipts, setReceipts] = useState<JournalFileImportReceiptList | null>(null);
  const [receiptsError, setReceiptsError] = useState(false);
  const [busy, setBusy] = useState<"template" | "preview" | "accept" | null>(null);
  const [error, setError] = useState<ApiErrorDisplay | null>(null);
  const reading = useRef(0);
  const inspecting = useRef(0);

  const readProfiles = useCallback(async (signal?: AbortSignal) => {
    setProfilesError(null);
    try {
      const list = await listJournalImportProfiles(fundProfileId, { signal });
      if (signal?.aborted) return;
      setProfiles(list);
      setProfileId((current) => current || (list.profiles.length === 1 ? list.profiles[0]!.profile.profileId : ""));
    } catch (cause) {
      if (!signal?.aborted) setProfilesError(describeApiError(cause, "The saved import profiles could not be loaded.").summary);
    }
  }, [fundProfileId]);
  const readReceipts = useCallback(async (signal?: AbortSignal) => {
    if (!ledgerBookId) return;
    try {
      const list = await listJournalImportReceipts(fundProfileId, ledgerBookId, { signal });
      if (signal?.aborted) return;
      setReceipts(list);
      setReceiptsError(false);
    } catch {
      if (!signal?.aborted) setReceiptsError(true);
    }
  }, [fundProfileId, ledgerBookId]);
  useEffect(() => {
    if (!fundProfileId) return;
    const controller = new AbortController();
    void readProfiles(controller.signal);
    void readReceipts(controller.signal);
    return () => controller.abort();
  }, [fundProfileId, readProfiles, readReceipts]);

  const selected = profiles?.profiles.find((record) => record.profile.profileId === profileId) ?? null;
  const reset = () => {
    setPreview(null);
    setRequest(null);
    setReceipt(null);
    setError(null);
  };
  const edit = (next: Editing) => {
    setEditing(next);
    // The separator decides the columns: a saved profile keeps its own, a new one takes the file's.
    if (file) void readLayout(file.contentBase64, next.revises ? next.form.delimiter : null, reading.current);
  };

  const readLayout = async (contentBase64: string, delimiter: string | null, attempt: number) => {
    // Only the newest inspection of the newest file may set the columns.
    const inspection = ++inspecting.current;
    const superseded = () => reading.current !== attempt || inspecting.current !== inspection;
    try {
      const next = await inspectJournalFile(contentBase64, delimiter);
      if (superseded()) return;
      setLayout(next.problem ? null : next);
      if (next.problem) setError({ summary: next.problem, details: [] });
    } catch (cause) {
      if (!superseded()) setError(describeApiError(cause, "The file's columns could not be read."));
    }
  };

  const chooseFile = async (event: ChangeEvent<HTMLInputElement>) => {
    const next = event.target.files?.[0];
    const attempt = ++reading.current;
    reset();
    setFile(null);
    setLayout(null);
    if (!next) return;
    try {
      const contentBase64 = await readFileBase64(next);
      if (reading.current !== attempt) return;
      setFile({ name: next.name, contentBase64 });
      await readLayout(contentBase64, editing && !editing.revises ? null : selected?.profile.delimiter ?? null, attempt);
    } catch (cause) {
      if (reading.current === attempt) setError(describeApiError(cause, "The selected file could not be read."));
    }
  };

  const startFromMeridian = async () => {
    setBusy("template");
    setError(null);
    try {
      const template = await getGeneralLedgerImportProfile("meridian-export");
      edit({ form: { ...profileToForm(template), profileId: "", displayName: "" }, revises: null });
    } catch (cause) {
      setError(describeApiError(cause, "The general-ledger.v1 profile could not be loaded."));
    } finally {
      setBusy(null);
    }
  };

  const reviewBrowserProfile = () => {
    if (!browserProfile) return;
    const form = profileToForm(browserProfile);
    edit({ form: { ...form, profileId: form.profileId.startsWith("meridian.") ? "" : form.profileId }, revises: null, fromBrowser: true });
  };

  const saved = (record: JournalFileImportProfileRecord) => {
    reset();
    setEditing(null);
    setProfileId(record.profile.profileId);
    if (editing?.fromBrowser) {
      forgetBrowserProfile(fundProfileId);
      setBrowserProfile(null);
    }
    setProfiles((current) => ({
      unreadable: current?.unreadable ?? 0,
      profiles: [...(current?.profiles ?? []).filter((candidate) => candidate.profile.profileId !== record.profile.profileId), record]
        .sort((left, right) => left.profile.profileId.localeCompare(right.profile.profileId))
    }));
  };

  const runPreview = async () => {
    if (!file || !ledgerBookId || !entityId.trim() || !selected) return;
    setBusy("preview");
    reset();
    try {
      const next: JournalFileImportPreviewRequest = {
        fundProfileId, ledgerBookId, entityId: entityId.trim(), accountingBasis: basis, profile: selected.profile, fileName: file.name,
        contentBase64: file.contentBase64, actor
      };
      const result = await previewJournalFileImport(next);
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
      void readReceipts();
    }
  };

  const newCount = preview?.journals.filter((journal) => journal.disposition === "New").length ?? 0;
  const previewDisabledReason = !ledgerBookId ? "Select a ledger book first."
    : !entityId.trim() ? "Enter the legal entity." : !file ? "Choose a journal file."
      : editing ? "Save or cancel the profile first." : !selected ? "Choose or create an import profile." : null;
  const acceptDisabledReason = !preview ? "Preview the file first."
    : receipt !== null ? "These drafts were already created. Preview again to import more."
      : newCount === 0 ? "No journal in this preview is new." : null;
  const rejectedCount = preview?.journals.filter((journal) => journal.disposition === "Invalid").length ?? 0;
  const rejectedHref = preview && (rejectedCount > 0 || preview.fileIssues.length > 0)
    ? `data:text/csv;charset=utf-8,${encodeURIComponent(preview.rejectedRowsCsv)}` : null;
  const unattributed = preview?.schemaCompatible === true && preview.fileIssues.length > 0;
  const duplicates = describePossibleDuplicates(preview?.possibleDuplicates ?? []);

  return (
    <Card className="panel-surface min-w-0" aria-labelledby="journal-file-import-title">
      <CardHeader>
        <CardTitle id="journal-file-import-title">Import journals from a file</CardTitle>
        <CardDescription>
          Read a general ledger&apos;s journals from CSV or Excel with a saved import profile. The preview changes nothing; accepting creates drafts that still need approval before posting.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        {!ledgerBookId ? <p className="text-sm text-muted-foreground">Select a ledger book to import journals into it.</p> : null}
        <fieldset disabled={busy !== null} className="min-w-0 space-y-3">
          <legend className="sr-only">Import source</legend>
          <label className="block text-sm font-medium" htmlFor="journal-file-import-file">Journal file (CSV or Excel)</label>
          <input id="journal-file-import-file" type="file" accept=".csv,.tsv,.txt,.xlsx,text/csv" onChange={(event) => void chooseFile(event)} />
          {profilesError ? (
            <>
              <StatusBanner role="alert" tone="danger" title="Import profiles are not available" detail={profilesError} />
              <Button type="button" size="sm" variant="outline" onClick={() => void readProfiles()}>Try again</Button>
            </>
          ) : null}
          {browserProfile && profiles && !editing ? (
            <StatusBanner tone="warning" title="A profile is kept only in this browser"
              detail={<>
                <span className="block">Earlier versions did not save profiles on the server. Save this one to use it here and on other computers.</span>
                <Button type="button" size="sm" variant="outline" className="mt-2" onClick={reviewBrowserProfile}>Review and save it</Button>
              </>} />
          ) : null}
          <div className="flex flex-wrap items-end gap-2">
            <div className="flex min-w-[16rem] flex-col gap-1.5">
              <Label htmlFor="journal-file-import-profile">Import profile</Label>
              <Select id="journal-file-import-profile" value={selected ? profileId : ""} disabled={editing !== null} placeholder={profiles && profiles.profiles.length === 0 ? "No saved profile" : "Choose a profile"}
                onChange={(event) => { setProfileId(event.target.value); setEditing(null); reset(); }}>
                {(profiles?.profiles ?? []).map(({ profile }) => <option key={profile.profileId} value={profile.profileId}>{profileLabel(profile)}</option>)}
              </Select>
            </div>
            <Button type="button" size="sm" variant="outline" disabled={editing !== null} disabledReason="Save or cancel the profile first."
              onClick={() => edit({ form: { ...EMPTY_JOURNAL_PROFILE_FORM, delimiter: layout?.delimiter ?? "," }, revises: null })}>New profile</Button>
            <Button type="button" size="sm" variant="outline" disabled={editing !== null} disabledReason="Save or cancel the profile first." onClick={() => void startFromMeridian()}>New from Meridian&apos;s ledger export</Button>
            {selected && !editing ? (
              <>
                <Button type="button" size="sm" variant="outline" onClick={() => edit({ form: profileToForm(selected.profile), revises: selected })}>Change profile</Button>
                <Button type="button" size="sm" variant="ghost"
                  onClick={() => saveBlob(new Blob([JSON.stringify(selected.profile, null, 2)], { type: "application/json" }), `${profileId}.journal-profile.json`)}>Download profile</Button>
              </>
            ) : null}
          </div>
          {selected && !editing ? <p className="text-xs text-muted-foreground">{describeProfileRecord(selected)} on {formatTimestamp(selected.savedAtUtc)}.</p> : null}
          {profiles && profiles.unreadable > 0 ? (
            <StatusBanner tone="warning" title={`${pluralizeCount(profiles.unreadable, "saved profile")} could not be read`} detail="The saved history failed its integrity check, so the profile is not offered." />
          ) : null}
        </fieldset>
        {editing ? (
          <JournalImportProfileEditor key={`${editing.revises?.profileFingerprint ?? "new"}:${editing.form.sourceNamespace}`} fundProfileId={fundProfileId} actor={actor} initial={editing.form} revises={editing.revises}
            layout={layout} accountOptions={accountOptions} onSaved={saved} onCancel={() => setEditing(null)}
            onDelimiterChange={(delimiter) => { if (file) void readLayout(file.contentBase64, delimiter, reading.current); }} />
        ) : null}
        <fieldset disabled={busy !== null} className="min-w-0 space-y-3">
          <legend className="sr-only">Where the journals go</legend>
          <label className="block text-sm font-medium" htmlFor="journal-file-import-entity">Legal entity</label>
          <input id="journal-file-import-entity" className="w-full rounded border border-border bg-background p-1 text-sm" value={entityId}
            onChange={(event) => { setEntityId(event.target.value); reset(); }} />
          <label className="block text-sm font-medium" htmlFor="journal-file-import-basis">Accounting basis</label>
          <Select id="journal-file-import-basis" value={basis}
            onChange={(event) => { setBasis(event.currentTarget.value as typeof basis); reset(); }}>
            {(["Primary", "Gaap", "Cash", "Tax", "Statutory"] as const).map((value) => <option key={value} value={value}>{accountingBasisDisplayName(value)}</option>)}
          </Select>
          <div className="flex flex-wrap gap-2">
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
            {duplicates ? <StatusBanner tone="warning" title="These journals may already be in Meridian" detail={duplicates} /> : null}
            {preview.unmappedAccounts.length > 0 ? (
              <div className="flex flex-wrap items-center gap-2">
                <p className="text-sm">Accounts without a Meridian account: {preview.unmappedAccounts.join(", ")}</p>
                {selected && !editing ? (
                  <Button type="button" size="sm" variant="outline"
                    onClick={() => edit({ form: withUnmappedAccounts(profileToForm(selected.profile), preview.unmappedAccounts), revises: selected })}>
                    Match {pluralizeCount(preview.unmappedAccounts.length, "account")}
                  </Button>
                ) : null}
              </div>
            ) : null}
            {preview.unresolvedCurrencyJournalCount ? <p className="text-sm">{preview.unresolvedCurrencyJournalCount} {preview.unresolvedCurrencyJournalCount === 1 ? "journal has" : "journals have"} no single currency and {preview.unresolvedCurrencyJournalCount === 1 ? "is" : "are"} left out of the currency totals.</p> : null}
            {(preview.sourceNotes ?? []).map((note) => <p key={note} className="text-xs text-muted-foreground">{note}</p>)}
            {preview.notCarriedColumns.length > 0 ? <p className="text-xs text-muted-foreground">Columns not imported: {preview.notCarriedColumns.join(", ")}</p> : null}
            <DenseDataTable columns={totalColumns} rows={preview.currencyTotals} ariaLabel="Totals by currency"
              getRowId={(total) => total.currency} emptyText="No journal has a single resolved currency." />
            <DenseDataTable columns={journalColumns} rows={preview.journals} ariaLabel="Journals in the file"
              getRowId={(journal) => journal.externalJournalId} emptyText="No journals were staged from this file." />
            {unattributed ? <p className="text-sm">Some rows have no readable journal number, so any journal could be missing lines. Correct them and import the whole file again, not only those rows.</p> : null}
            {rejectedHref ? <a className="text-sm underline" href={rejectedHref} download="rejected-journal-rows.csv">{unattributed ? "Download the whole file with its problems marked" : "Download rejected rows to correct and re-import"}</a> : null}
          </section>
        ) : null}

        <p role="status" aria-live="polite" className="text-sm text-muted-foreground">
          {receipt
            ? `Created ${receipt.createdDrafts.length} ${receipt.createdDrafts.length === 1 ? "draft" : "drafts"}; ${receipt.skippedDuplicates.length} already imported; ${receipt.unappliedCorrections.length} revised in the source and not applied; ${receipt.rejectedJournals.length} rejected. Submit the drafts for approval in the journal workbench.`
            : preview ? `${newCount} new, ${rejectedCount} rejected of ${preview.journals.length} journals.` : "Choose a file and a profile, then preview."}
        </p>
        {receipt?.retained === false ? (
          <StatusBanner tone="warning" title="The import finished, but its receipt was not completed" detail="The drafts exist. The list below shows this import without an outcome." />
        ) : null}

        {receiptsError ? <StatusBanner tone="warning" title="Past imports could not be loaded" detail="Importing still works. Reload the page to see them." /> : null}
        {receipts && (receipts.receipts.length > 0 || receipts.unreadable > 0) ? (
          <section aria-labelledby="journal-file-import-receipts" className="space-y-2">
            <h3 id="journal-file-import-receipts" className="text-sm font-semibold">Past imports</h3>
            <DenseDataTable columns={receiptColumns} rows={receipts.receipts} ariaLabel="Past imports" getRowId={(row) => row.receiptId} emptyText="No past import could be read." />
            {receipts.truncated ? <p className="text-xs text-muted-foreground">Only the newest {receipts.receipts.length} are shown.</p> : null}
            {receipts.unreadable > 0 ? <p className="text-sm text-danger">{pluralizeCount(receipts.unreadable, "receipt")} failed the integrity check and {receipts.unreadable === 1 ? "is" : "are"} not shown.</p> : null}
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}
