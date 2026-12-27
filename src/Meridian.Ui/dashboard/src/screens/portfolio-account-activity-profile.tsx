/** Step 1 of Account activity: choose a saved mapping profile, or describe a new source file. */
import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { TextArea } from "@/components/ui/text-area";
import {
  CANONICAL_ACTIVITY_PROFILE_ID,
  OFX_ACTIVITY_PROFILE_ID,
  saveAccountActivityProfile,
  type AccountActivityProfileList,
  type AccountActivityProfileRecord,
  type ActivityCashSign
} from "@/lib/api/account-activity.api";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import { ErrorState, Field } from "@/screens/portfolio-exchange-shared";
import {
  ACTIVITY_FIELDS,
  ACTIVITY_TYPE_CODES,
  CASH_SIGN_LABELS,
  EMPTY_ACTIVITY_PROFILE_FORM,
  describeActivityError,
  describeProfile,
  formToProfile,
  profileToForm,
  suggestHeaders,
  type ActivityFieldDefinition,
  type ActivityProfileForm
} from "@/screens/portfolio-account-activity.view-model";
import type { HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";

const HEADER_SAMPLE_BYTES = 64 * 1024;

export function ActivityProfileSection({ profiles, selected, file, onSelect, onSaved }: {
  profiles: AccountActivityProfileList;
  selected: AccountActivityProfileRecord | null;
  /** The file chosen in step 2, when there is one: its header names are offered while mapping. */
  file: File | null;
  onSelect: (profileId: string) => void;
  onSaved: (record: AccountActivityProfileRecord) => void;
}) {
  const [editing, setEditing] = useState<{ form: ActivityProfileForm; revises: string | null } | null>(null);
  const canonical = selected?.profile.profileId === CANONICAL_ACTIVITY_PROFILE_ID;
  const ofx = selected?.profile.profileId === OFX_ACTIVITY_PROFILE_ID;
  return (
    <Card>
      <CardHeader>
        <CardTitle>1. Mapping profile</CardTitle>
        <CardDescription>
          A profile says which source column holds each field, how the file writes dates, decimals and cash direction, and what its
          activity codes mean. The built-in profiles read files already in Meridian&apos;s activity format, and OFX or QFX statements.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <div className="flex flex-wrap items-end gap-2">
          <div className="flex min-w-[18rem] flex-col gap-1.5">
            <Label htmlFor="activity-profile">Profile</Label>
            <Select id="activity-profile" value={selected?.profile.profileId ?? ""} placeholder="Choose a profile"
              onChange={(event) => { setEditing(null); onSelect(event.target.value); }}>
              {profiles.profiles.map(({ profile, revision }) => (
                <option key={profile.profileId} value={profile.profileId}>
                  {profile.profileId === CANONICAL_ACTIVITY_PROFILE_ID ? "Meridian activity format (built in)"
                    : profile.profileId === OFX_ACTIVITY_PROFILE_ID ? "OFX or QFX statement (built in)" : `${profile.profileId} (revision ${revision})`}
                </option>
              ))}
            </Select>
          </div>
          <Button size="sm" variant="outline" onClick={() => setEditing({ form: EMPTY_ACTIVITY_PROFILE_FORM, revises: null })}>New profile</Button>
          {selected && ofx ? (
            <Button size="sm" variant="outline" onClick={() => setEditing({ form: { ...profileToForm(selected.profile), profileId: "" }, revises: null })}>
              Copy as a new profile
            </Button>
          ) : null}
          {selected && !canonical && !ofx ? (
            <Button size="sm" variant="outline" onClick={() => setEditing({ form: profileToForm(selected.profile), revises: selected.profile.profileId })}>
              Revise this profile
            </Button>
          ) : null}
        </div>
        {profiles.unreadable > 0 ? (
          <StatusBanner tone="warning" title={`${pluralizeCount(profiles.unreadable, "saved profile")} could not be read`}
            detail="The retained history failed its check, so the profile is not offered." />
        ) : null}
        {selected && !editing ? (
          <dl className="grid gap-3 sm:grid-cols-3" aria-label="Selected profile">
            <Field label="Source system">{selected.profile.sourceSystem}</Field>
            <Field label="Conventions">{describeProfile(selected)}</Field>
            <Field label="Saved">{canonical || ofx ? "Built in" : `Revision ${selected.revision}, ${formatTimestamp(selected.savedAtUtc)} by ${selected.savedBy}`}</Field>
          </dl>
        ) : null}
        {editing ? (
          <ProfileEditor
            key={editing.revises ?? "new"}
            initial={editing.form}
            revises={editing.revises}
            file={file}
            onCancel={() => setEditing(null)}
            onSaved={(record) => { setEditing(null); onSaved(record); }}
          />
        ) : null}
      </CardContent>
    </Card>
  );
}

function ProfileEditor({ initial, revises, file, onCancel, onSaved }: {
  initial: ActivityProfileForm;
  revises: string | null;
  file: File | null;
  onCancel: () => void;
  onSaved: (record: AccountActivityProfileRecord) => void;
}) {
  const [form, setForm] = useState(initial);
  const [sample, setSample] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [formError, setFormError] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<HoldingsMigrationErrorView | null>(null);
  const update = (patch: Partial<ActivityProfileForm>) => setForm((current) => ({ ...current, ...patch }));

  // Header suggestions only: a workbook or an unreadable file simply offers none.
  useEffect(() => {
    let active = true;
    if (!file || /\.xlsx$/i.test(file.name)) {
      setSample(null);
      return;
    }
    file.slice(0, HEADER_SAMPLE_BYTES).text().then((text) => { if (active) setSample(text); }, () => { if (active) setSample(null); });
    return () => { active = false; };
  }, [file]);
  const headers = sample === null ? [] : suggestHeaders(sample, form.delimiter);

  const save = async () => {
    const result = formToProfile(form);
    setSaveError(null);
    setFormError("error" in result ? result.error : null);
    if ("error" in result) return;
    setBusy(true);
    try {
      onSaved(await saveAccountActivityProfile(result.profile));
    } catch (error) {
      setSaveError(describeActivityError(error, "saveProfile"));
    } finally {
      setBusy(false);
    }
  };

  const mapping = (definition: ActivityFieldDefinition) => {
    const id = `activity-map-${definition.field}`;
    return (
      <div key={definition.field} className="flex flex-col gap-1.5">
        <Label htmlFor={id}>{definition.label}{definition.required ? " (required)" : ""}</Label>
        <Input id={id} list="activity-source-headers" placeholder="Source column" value={form.columns[definition.field] ?? ""} disabled={busy}
          onChange={(event) => update({ columns: { ...form.columns, [definition.field]: event.target.value } })} />
        {definition.constant ? (
          <Input aria-label={`${definition.label}: same value for the whole file`} placeholder="Or one value for the whole file"
            value={form.constants[definition.field] ?? ""} disabled={busy}
            onChange={(event) => update({ constants: { ...form.constants, [definition.field]: event.target.value } })} />
        ) : null}
      </div>
    );
  };

  return (
    <form aria-label={revises ? `Revise ${revises}` : "New mapping profile"} className="flex flex-col gap-4 rounded-md border border-border p-3"
      onSubmit={(event) => { event.preventDefault(); void save(); }}>
      <datalist id="activity-source-headers">{headers.map((header) => <option key={header} value={header} />)}</datalist>
      <div className="grid gap-3 sm:grid-cols-3">
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="activity-profile-id">Profile id</Label>
          <Input id="activity-profile-id" value={form.profileId} disabled={busy || revises !== null} placeholder="custodian-monthly"
            onChange={(event) => update({ profileId: event.target.value })} />
        </div>
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="activity-source-system">Source system</Label>
          <Input id="activity-source-system" value={form.sourceSystem} disabled={busy} aria-describedby="activity-source-system-help"
            onChange={(event) => update({ sourceSystem: event.target.value })} />
          <p id="activity-source-system-help" className="text-xs text-muted-foreground">Transactions are tracked per source system and account. Changing it starts a separate register.</p>
        </div>
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="activity-cash-sign">Net cash direction</Label>
          <Select id="activity-cash-sign" value={form.cashSign} placeholder="State the file's convention" disabled={busy}
            onChange={(event) => update({ cashSign: event.target.value as ActivityCashSign })}>
            {Object.entries(CASH_SIGN_LABELS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
          </Select>
        </div>
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="activity-date-format">Date format</Label>
          <Input id="activity-date-format" className="font-mono" value={form.dateFormat} disabled={busy} onChange={(event) => update({ dateFormat: event.target.value })} />
        </div>
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="activity-decimal">Decimal separator</Label>
          <Select id="activity-decimal" value={form.decimalConvention} disabled={busy}
            onChange={(event) => update({ decimalConvention: event.target.value === "Comma" ? "Comma" : "Point" })}>
            <option value="Point">Point (1,000.50)</option>
            <option value="Comma">Comma (1.000,50)</option>
          </Select>
        </div>
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="activity-delimiter">Column separator</Label>
          <Select id="activity-delimiter" value={form.delimiter} disabled={busy} onChange={(event) => update({ delimiter: event.target.value })}>
            <option value=",">Comma</option>
            <option value=";">Semicolon</option>
            <option value={"\t"}>Tab</option>
            <option value="|">Pipe</option>
            {[",", ";", "\t", "|"].includes(form.delimiter) ? null : <option value={form.delimiter}>{form.delimiter}</option>}
          </Select>
        </div>
      </div>

      <fieldset className="flex flex-col gap-3">
        <legend className="mb-2 text-sm font-semibold text-foreground">Source columns</legend>
        <p className="text-xs text-muted-foreground">
          {headers.length > 0
            ? `${pluralizeCount(headers.length, "column name")} read from ${file?.name} are offered as you type.`
            : "Choose a CSV or text file in step 2 to have its column names offered as you type."}
        </p>
        <div className="grid gap-3 sm:grid-cols-3">{ACTIVITY_FIELDS.filter((field) => !field.measured).map(mapping)}</div>
        <TechnicalDetails label="Measured components (bond purchases and loan repayments)"
          description="Map these only when the source states each amount separately. A measured row can propose a balanced journal.">
          <div className="grid gap-3 sm:grid-cols-3">{ACTIVITY_FIELDS.filter((field) => field.measured).map(mapping)}</div>
        </TechnicalDetails>
      </fieldset>

      <div>
        <TextArea id="activity-codes" label="Activity codes, one per line: source code = activity type" rows={5} value={form.activityCodes} disabled={busy}
          placeholder={"BOT = buy\nSLD = sell"} aria-describedby="activity-codes-help" onChange={(event) => update({ activityCodes: event.target.value })} />
        <p id="activity-codes-help" className="mt-1.5 text-xs text-muted-foreground">
          Types: {ACTIVITY_TYPE_CODES.join(", ")}. A code that is not listed is rejected, never guessed.
        </p>
      </div>

      {formError ? <p role="alert" className="text-sm text-danger">{formError}</p> : null}
      {saveError ? <ErrorState error={saveError} /> : null}
      <div className="flex flex-wrap gap-2">
        <Button size="sm" type="submit" busy={busy} busyLabel="Saving profile…">{revises ? "Save new revision" : "Save profile"}</Button>
        <Button size="sm" type="button" variant="ghost" onClick={onCancel} disabled={busy} disabledReason="The profile is being saved.">Cancel</Button>
      </div>
    </form>
  );
}
