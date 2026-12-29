/** Import journals from a file, the saved profile: describe a ledger's file once, then reuse it every period. */
import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { FileUpload } from "@/components/ui/file-upload";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { describeApiError } from "@/lib/api-errors";
import { saveJournalImportProfile, type JournalFileImportProfileRecord, type LedgerFileLayout } from "@/lib/journal-file-import-api";
import {
  AMOUNT_CONVENTION_LABELS, DELIMITER_LABELS, formToProfile, journalProfileFields, parseProfileText, profileToForm,
  type AmountConvention, type JournalProfileField, type JournalProfileForm
} from "@/screens/accounting-journal-file-import.view-model";
import { ColumnSuggestion } from "@/screens/ledger-column-suggestion";

export interface AccountOption { value: string; label: string }

interface AccountRow { external: string; path: string }

export function JournalImportProfileEditor({ fundProfileId, actor, initial, revises, layout, accountOptions, onDelimiterChange, onSaved, onCancel }: {
  fundProfileId: string;
  actor: string;
  initial: JournalProfileForm;
  /** The saved revision being changed; null for a new profile. */
  revises: JournalFileImportProfileRecord | null;
  /** Columns of the chosen file, when there is one. */
  layout: LedgerFileLayout | null;
  accountOptions: AccountOption[];
  onDelimiterChange: (delimiter: string) => void;
  onSaved: (record: JournalFileImportProfileRecord) => void;
  onCancel: () => void;
}) {
  const [form, setForm] = useState(initial);
  const [newAccount, setNewAccount] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const update = (patch: Partial<JournalProfileForm>) => { setError(null); setForm((current) => ({ ...current, ...patch })); };
  const columns = layout?.columns.filter(Boolean) ?? [];
  const workbook = layout?.format === "Workbook";
  const isNew = revises === null;
  const detected = layout?.delimiter;
  useEffect(() => {
    if (isNew && detected) setForm((current) => ({ ...current, delimiter: detected }));
  }, [isNew, detected]);

  const save = async () => {
    // A workbook has no separator, but the profile must not pair comma decimals with a comma separator.
    const separator = workbook && form.decimalStyle === "CommaDecimal" && form.delimiter === "," ? ";" : form.delimiter;
    const result = formToProfile({ ...form, delimiter: separator }, revises?.profile.revision ?? 1);
    if ("error" in result) {
      setError(result.error);
      return;
    }
    setBusy(true);
    setError(null);
    try {
      onSaved(await saveJournalImportProfile(fundProfileId, result.profile, revises?.profile.revision ?? 0, actor));
    } catch (cause) {
      const failure = describeApiError(cause, "The profile could not be saved.");
      setError([failure.summary, ...failure.details].join(" "));
    } finally {
      setBusy(false);
    }
  };

  const loadFile = async (file: File | undefined) => {
    if (!file) return;
    const profile = parseProfileText(await file.text().catch(() => ""));
    if (!profile) {
      setError("That file is not a journal import profile.");
      return;
    }
    update({ ...profileToForm(profile), ...(revises ? { profileId: form.profileId, sourceNamespace: form.sourceNamespace } : {}) });
    onDelimiterChange(profile.delimiter ?? ",");
  };

  const columnSelect = ({ field, label, required }: JournalProfileField) => {
    const value = form.columns[field] ?? "";
    // A remembered column this file does not have stays visible, so a changed layout is noticed.
    const absent = value !== "" && layout !== null && !columns.includes(value);
    return (
      <div key={field} className="flex flex-col gap-1.5">
        <Label htmlFor={`journal-column-${field}`}>{label}{required ? "" : " (optional)"}</Label>
        {layout ? (
          <Select id={`journal-column-${field}`} error={absent} value={value} onChange={(event) => update({ columns: { ...form.columns, [field]: event.target.value } })}>
            <option value="">{required ? "Choose a column" : "Not in the file"}</option>
            {absent ? <option value={value}>{value} (not in this file)</option> : null}
            {columns.map((column) => <option key={column} value={column}>{column}</option>)}
          </Select>
        ) : (
          <Input id={`journal-column-${field}`} value={value} placeholder="Column name" onChange={(event) => update({ columns: { ...form.columns, [field]: event.target.value } })} />
        )}
        {field === "currencyColumn" && form.fixedCurrency.trim() ? null : (
          <ColumnSuggestion field={field} label={label} suggestions={layout?.suggestions} headers={columns} value={value}
            onUse={(column) => update({ columns: { ...form.columns, [field]: column } })} />
        )}
      </div>
    );
  };

  const setAccount = (external: string, path: string) => update({ accounts: { ...form.accounts, [external]: path } });
  const accountColumns: DenseDataTableColumn<AccountRow>[] = [
    { id: "external", label: "Account in the file", rowHeader: true, className: "font-mono", render: (row) => row.external },
    { id: "meridian", label: "Meridian account", render: (row) => (
      <Select aria-label={`Meridian account for ${row.external}`} value={row.path} error={!row.path} onChange={(event) => setAccount(row.external, event.target.value)}>
        <option value="">Choose an account</option>
        {row.path && !accountOptions.some((option) => option.value === row.path) ? <option value={row.path}>{row.path} (not in this chart)</option> : null}
        {accountOptions.map((option) => <option key={option.value} value={option.value}>{option.label}</option>)}
      </Select>
    ) },
    { id: "remove", label: "Action", render: (row) => (
      <Button type="button" size="sm" variant="ghost" aria-label={`Remove ${row.external}`}
        onClick={() => update({ accounts: Object.fromEntries(Object.entries(form.accounts).filter(([external]) => external !== row.external)) })}>Remove</Button>
    ) }
  ];
  const accountRows = Object.entries(form.accounts).map(([external, path]) => ({ external, path })).sort((left, right) => left.external.localeCompare(right.external));
  const addAccount = () => {
    const external = newAccount.trim();
    if (!external) return;
    if (!(external in form.accounts)) setAccount(external, "");
    setNewAccount("");
  };

  return (
    <form aria-label={revises ? `Change ${revises.profile.profileId}` : "New import profile"} className="flex flex-col gap-4 rounded-md border border-border p-3"
      onSubmit={(event) => { event.preventDefault(); void save(); }}>
      <fieldset disabled={busy} className="flex min-w-0 flex-col gap-4">
        <legend className="sr-only">How to read this ledger&apos;s files</legend>
        <div className="grid gap-3 sm:grid-cols-3">
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="journal-profile-id">Profile id</Label>
            <Input id="journal-profile-id" value={form.profileId} disabled={revises !== null} placeholder="acme-monthly" onChange={(event) => update({ profileId: event.target.value })} />
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="journal-profile-namespace">Ledger name</Label>
            <Input id="journal-profile-namespace" value={form.sourceNamespace} disabled={revises !== null} placeholder="acme-gl" aria-describedby="journal-profile-namespace-help"
              onChange={(event) => update({ sourceNamespace: event.target.value })} />
            <p id="journal-profile-namespace-help" className="text-xs text-muted-foreground">Journal numbers are recognised per ledger name, so it cannot change later. Use the same name for every profile of one ledger.</p>
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="journal-profile-convention">Debits and credits</Label>
            <Select id="journal-profile-convention" value={form.amountConvention} placeholder="State it; it is not guessed" onChange={(event) => update({ amountConvention: event.target.value as AmountConvention })}>
              {Object.entries(AMOUNT_CONVENTION_LABELS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
            </Select>
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="journal-profile-dates">Date format</Label>
            <Input id="journal-profile-dates" className="font-mono" value={form.dateFormats} aria-describedby="journal-profile-dates-help" onChange={(event) => update({ dateFormats: event.target.value })} />
            <p id="journal-profile-dates-help" className="text-xs text-muted-foreground">Separate several formats with a semicolon.</p>
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="journal-profile-decimal">Decimal separator</Label>
            <Select id="journal-profile-decimal" value={form.decimalStyle} onChange={(event) => update({ decimalStyle: event.target.value === "CommaDecimal" ? "CommaDecimal" : "PointDecimal" })}>
              <option value="PointDecimal">Point (1000.50)</option>
              <option value="CommaDecimal">Comma (1000,50)</option>
            </Select>
          </div>
          {workbook ? null : (
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="journal-profile-delimiter">Column separator</Label>
              <Select id="journal-profile-delimiter" value={form.delimiter} onChange={(event) => { update({ delimiter: event.target.value }); onDelimiterChange(event.target.value); }}>
                {Object.entries(DELIMITER_LABELS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
              </Select>
            </div>
          )}
        </div>

        <fieldset className="flex min-w-0 flex-col gap-2">
          <legend className="mb-1 text-sm font-semibold text-foreground">Columns</legend>
          <p className="text-xs text-muted-foreground">
            {layout ? "Match each field to a column of the chosen file. Suggestions come from the column names only, so check them against the first rows below." : "Choose a journal file above to pick its columns from a list."}
          </p>
          <div className="grid gap-3 sm:grid-cols-3">
            {journalProfileFields(form.amountConvention).map(columnSelect)}
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="journal-profile-currency">Or one currency for the whole file</Label>
              <Input id="journal-profile-currency" value={form.fixedCurrency} maxLength={3} placeholder="USD" onChange={(event) => update({ fixedCurrency: event.target.value })} />
            </div>
            {form.columns.schemaVersionColumn ? (
              <div className="flex flex-col gap-1.5">
                <Label htmlFor="journal-profile-version">Version the file must state</Label>
                <Input id="journal-profile-version" value={form.requiredSchemaVersion} onChange={(event) => update({ requiredSchemaVersion: event.target.value })} />
              </div>
            ) : null}
          </div>
          {layout && layout.sampleRows.length > 0 ? (
            <DenseDataTable ariaLabel="First rows of the file" caption="First rows of the file" rows={layout.sampleRows.map((cells, index) => ({ id: String(index), cells }))}
              getRowId={(row) => row.id} emptyText="The file has no data rows."
              columns={layout.columns.map((column, index) => ({ id: String(index), label: column || `Column ${index + 1}`, render: (row: { id: string; cells: string[] }) => row.cells[index] ?? "" }))} />
          ) : null}
        </fieldset>

        <fieldset className="flex min-w-0 flex-col gap-2">
          <legend className="mb-1 text-sm font-semibold text-foreground">Accounts</legend>
          <p className="text-xs text-muted-foreground">Match each account in the file to a Meridian account. You can save without them: the preview lists every account that is still missing.</p>
          <DenseDataTable ariaLabel="Account matches" rows={accountRows} getRowId={(row) => row.external} emptyText="No accounts yet. Save, preview the file, then return here to match its accounts." columns={accountColumns} />
          <div className="flex max-w-md items-end gap-2">
            <div className="flex flex-1 flex-col gap-1.5">
              <Label htmlFor="journal-profile-add-account">Add an account</Label>
              <Input id="journal-profile-add-account" value={newAccount} placeholder="As written in the file" onChange={(event) => setNewAccount(event.target.value)} />
            </div>
            <Button type="button" size="sm" variant="outline" onClick={addAccount}>Add</Button>
          </div>
        </fieldset>

        <TechnicalDetails label="Load a profile file" description="Fills this form from a profile downloaded here or from another Meridian installation. Check the accounts: the two charts can differ.">
          <FileUpload label="Profile file (JSON)" multiple={false} accept=".json,application/json" disabled={busy} onFilesSelected={(files) => void loadFile(files[0])} />
        </TechnicalDetails>
      </fieldset>
      {error ? <p role="alert" className="text-sm text-danger">{error}</p> : null}
      <div className="flex flex-wrap gap-2">
        <Button type="submit" size="sm" busy={busy} busyLabel="Saving…">{revises ? "Save new revision" : "Save profile"}</Button>
        <Button type="button" size="sm" variant="ghost" disabled={busy} disabledReason="The profile is being saved." onClick={onCancel}>Cancel</Button>
      </div>
    </form>
  );
}
