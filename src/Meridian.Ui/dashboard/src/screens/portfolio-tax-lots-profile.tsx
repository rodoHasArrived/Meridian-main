/** Step 1 of Tax lots: choose a saved mapping profile, or describe a new source file. */
import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { CANONICAL_LOT_PROFILE_ID, saveLotProfile, type LotExchangeProfile, type LotExchangeProfileRecord, type LotProfileList } from "@/lib/api/lot-exchange.api";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import { ErrorState, Field } from "@/screens/portfolio-exchange-shared";
import type { HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";
import { cleanLotProfile, describeLotError, EMPTY_LOT_PROFILE, LOT_FIELDS, type LotFieldDefinition } from "@/screens/portfolio-tax-lots.view-model";

export function LotProfileSection({ profiles, selected, onSelect, onSaved }: {
  profiles: LotProfileList;
  selected: LotExchangeProfileRecord | null;
  onSelect: (profileId: string) => void;
  onSaved: (record: LotExchangeProfileRecord) => void;
}) {
  const [editing, setEditing] = useState<{ initial: LotExchangeProfile; revises: boolean } | null>(null);
  const canonical = selected?.profile.profileId === CANONICAL_LOT_PROFILE_ID;
  return (
    <Card>
      <CardHeader>
        <CardTitle>1. Mapping profile</CardTitle>
        <CardDescription>
          A profile says which source column holds each field and how the file writes dates and decimals. The built-in profile reads files
          already in Meridian&apos;s lot format.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <div className="flex flex-wrap items-end gap-2">
          <div className="flex min-w-[18rem] flex-col gap-1.5">
            <Label htmlFor="lot-profile">Profile</Label>
            <Select id="lot-profile" value={selected?.profile.profileId ?? ""} placeholder="Choose a profile"
              onChange={(event) => { setEditing(null); onSelect(event.target.value); }}>
              {profiles.profiles.map(({ profile, revision }) => (
                <option key={profile.profileId} value={profile.profileId}>
                  {profile.profileId === CANONICAL_LOT_PROFILE_ID ? "Meridian lot format (built in)" : `${profile.profileId} (revision ${revision})`}
                </option>
              ))}
            </Select>
          </div>
          <Button size="sm" variant="outline" onClick={() => setEditing({ initial: EMPTY_LOT_PROFILE, revises: false })}>New profile</Button>
          {selected && !canonical ? (
            <Button size="sm" variant="outline" onClick={() => setEditing({ initial: selected.profile, revises: true })}>Revise this profile</Button>
          ) : null}
        </div>
        {profiles.unreadable > 0 ? (
          <StatusBanner tone="warning" title={`${pluralizeCount(profiles.unreadable, "saved profile")} could not be read`}
            detail="The retained history failed its check, so the profile is not offered." />
        ) : null}
        {selected && !editing ? (
          <dl className="grid gap-3 sm:grid-cols-3" aria-label="Selected profile">
            <Field label="Source system">{selected.profile.sourceSystem}</Field>
            <Field label="Dates">{selected.profile.dateFormat}</Field>
            <Field label="Saved">{canonical ? "Built in" : `Revision ${selected.revision}, ${formatTimestamp(selected.savedAtUtc)} by ${selected.savedBy}`}</Field>
          </dl>
        ) : null}
        {editing ? (
          <ProfileEditor key={editing.revises ? editing.initial.profileId : "new"} initial={editing.initial} revises={editing.revises}
            onCancel={() => setEditing(null)} onSaved={(record) => { setEditing(null); onSaved(record); }} />
        ) : null}
      </CardContent>
    </Card>
  );
}

function ProfileEditor({ initial, revises, onCancel, onSaved }: {
  initial: LotExchangeProfile;
  revises: boolean;
  onCancel: () => void;
  onSaved: (record: LotExchangeProfileRecord) => void;
}) {
  const [form, setForm] = useState(initial);
  const [busy, setBusy] = useState(false);
  const [formError, setFormError] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<HoldingsMigrationErrorView | null>(null);
  const update = (patch: Partial<LotExchangeProfile>) => setForm((current) => ({ ...current, ...patch }));

  const save = async () => {
    const profile = cleanLotProfile(form);
    setSaveError(null);
    setFormError(profile.profileId ? null : "Enter a profile id.");
    if (!profile.profileId) return;
    setBusy(true);
    try {
      onSaved(await saveLotProfile(profile));
    } catch (error) {
      setSaveError(describeLotError(error, "save the mapping profile"));
    } finally {
      setBusy(false);
    }
  };

  const text = (id: string, label: string, value: string, change: (value: string) => void, disabled = false) => (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={id}>{label}</Label>
      <Input id={id} value={value} disabled={busy || disabled} onChange={(event) => change(event.target.value)} />
    </div>
  );
  const mapping = ({ field, label, required, constant }: LotFieldDefinition) => (
    <div key={field} className="flex flex-col gap-1.5">
      <Label htmlFor={`lot-map-${field}`}>{label}{required ? " (required)" : ""}</Label>
      <Input id={`lot-map-${field}`} placeholder="Source column" value={form.columns[field] ?? ""} disabled={busy}
        onChange={(event) => update({ columns: { ...form.columns, [field]: event.target.value } })} />
      {constant ? (
        <Input aria-label={`${label}: same value for the whole file`} placeholder="Or one value for the whole file" value={form.constants?.[field] ?? ""} disabled={busy}
          onChange={(event) => update({ constants: { ...form.constants, [field]: event.target.value } })} />
      ) : null}
    </div>
  );

  return (
    <form aria-label={revises ? `Revise ${initial.profileId}` : "New mapping profile"} className="flex flex-col gap-4 rounded-md border border-border p-3"
      onSubmit={(event) => { event.preventDefault(); void save(); }}>
      <div className="grid gap-3 sm:grid-cols-3">
        {text("lot-profile-id", "Profile id", form.profileId, (profileId) => update({ profileId }), revises)}
        {text("lot-source-system", "Source system", form.sourceSystem, (sourceSystem) => update({ sourceSystem }))}
        {text("lot-date-format", "Date format", form.dateFormat, (dateFormat) => update({ dateFormat }))}
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="lot-decimal">Decimal separator</Label>
          <Select id="lot-decimal" value={form.decimalConvention} disabled={busy} onChange={(event) => update({ decimalConvention: event.target.value === "Comma" ? "Comma" : "Point" })}>
            <option value="Point">Point (1,000.50)</option>
            <option value="Comma">Comma (1.000,50)</option>
          </Select>
        </div>
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="lot-delimiter">Column separator</Label>
          <Select id="lot-delimiter" value={form.delimiter} disabled={busy} onChange={(event) => update({ delimiter: event.target.value })}>
            <option value=",">Comma</option>
            <option value=";">Semicolon</option>
            <option value={"\t"}>Tab</option>
            <option value="|">Pipe</option>
          </Select>
        </div>
      </div>
      <fieldset className="flex flex-col gap-3">
        <legend className="mb-2 text-sm font-semibold text-foreground">Source columns</legend>
        <p className="text-xs text-muted-foreground">Map the cost per unit, the cost of the whole lot, or both. A negative quantity is a short lot.</p>
        <div className="grid gap-3 sm:grid-cols-3">{LOT_FIELDS.map(mapping)}</div>
      </fieldset>
      {formError ? <p role="alert" className="text-sm text-danger">{formError}</p> : null}
      {saveError ? <ErrorState error={saveError} /> : null}
      <div className="flex flex-wrap gap-2">
        <Button size="sm" type="submit" busy={busy} busyLabel="Saving profile…">{revises ? "Save new revision" : "Save profile"}</Button>
        <Button size="sm" type="button" variant="ghost" onClick={onCancel} disabled={busy} disabledReason="The profile is being saved.">Cancel</Button>
      </div>
    </form>
  );
}
