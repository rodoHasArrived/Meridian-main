import { useCallback, useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { isApiError } from "@/lib/api-errors";
import { addPrivateAsset, loadPrivateAssetDocument, loadPrivateAssets, recordPrivateAssetValuation } from "@/lib/api/private-assets.api";
import { readFileBase64 } from "@/lib/file-base64";
import { formatUtcTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { formatTaxAmount as exactAmount, isTaxDecimalText } from "@/lib/ledger-tax-results-format";
import type { PrivateAsset, PrivateAssetRegister, PrivateAssetValuation } from "@/types/private-assets.types";

const DOCUMENT_TYPES = ".pdf,.png,.jpg,.jpeg,.docx,.xlsx,.txt,.csv";
const METHODS = ["Independent appraisal", "Fund or manager statement", "Recent transaction", "Comparable sales", "Discounted cash flow", "Cost"];

function stateLabel(asset: PrivateAsset): string {
  switch (asset.state) {
    case "Current": return asset.isInTotal ? "Included" : "Other currency, not counted";
    case "Stale": return asset.isInTotal ? "Included, out of date" : "Out of date, not counted";
    case "NoValuation": return "No valuation";
    case "DocumentUnavailable": return "Document unavailable, not counted";
    // An unknown state keeps the server's own word instead of a reassuring label.
    default: return asset.state;
  }
}

const ageLabel = (days: number | null | undefined) => days == null ? "age unknown" : days === 0 ? "today" : days === 1 ? "1 day ago" : `${days} days ago`;
const money = (row: PrivateAssetValuation) => exactAmount(row.value, row.currency);

function explain(error: unknown, unconfirmed: string): string {
  if (!isApiError(error)) return error instanceof Error && error.message ? error.message : unconfirmed;
  if ([401, 403, 404].includes(error.status)) return "You do not have access to this private asset, or it is no longer listed.";
  return [400, 409].includes(error.status) ? error.message : unconfirmed;
}

function saveFile(blob: Blob, name: string) {
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = name;
  document.body.appendChild(anchor);
  anchor.click();
  anchor.remove();
  setTimeout(() => URL.revokeObjectURL(url), 0);
}

/** Lists assets no institution reports on, and records each one's dated value with the document behind it. */
export function FamilyOfficePrivateAssets({ familyOfficeId, onRecorded }: { familyOfficeId: string; onRecorded: () => void }) {
  const [register, setRegister] = useState<PrivateAssetRegister | null>(null);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [failure, setFailure] = useState("");
  const [loading, setLoading] = useState(true);
  const active = useRef<AbortController | null>(null);

  const reload = useCallback(async () => {
    const controller = new AbortController();
    active.current?.abort();
    active.current = controller;
    setLoading(true);
    setFailure("");
    try {
      const next = await loadPrivateAssets(familyOfficeId, controller.signal);
      if (!controller.signal.aborted) setRegister(next);
    } catch (error) {
      if (controller.signal.aborted) return;
      setRegister(null);
      setFailure(isApiError(error) && [401, 403, 404].includes(error.status)
        ? "You do not have access to this household's private asset records."
        : "Private assets could not be loaded. Try again.");
    } finally {
      if (!controller.signal.aborted) setLoading(false);
    }
  }, [familyOfficeId]);
  useEffect(() => { void reload(); return () => active.current?.abort(); }, [reload]);

  const changed = async () => { onRecorded(); await reload(); };
  const selected = register?.assets.find(asset => asset.privateAssetId === selectedId) ?? null;
  const columns: DenseDataTableColumn<PrivateAsset>[] = [
    { id: "asset", label: "Asset", render: row => row.displayName },
    { id: "owner", label: "Owner", render: row => row.ownerName },
    { id: "value", label: "Value", numeric: true, render: row => row.current ? money(row.current) : VALUE_STATE_LABELS.unavailable },
    { id: "date", label: "Valued on", render: row => row.current ? `${row.current.valuationDate} (${ageLabel(row.ageDays)})` : "Never" },
    { id: "method", label: "Method", render: row => row.current?.method ?? "None" },
    { id: "state", label: "In total", render: row =>
      <Badge variant={row.state === "Current" ? row.isInTotal ? "success" : "outline" : "warning"}>{stateLabel(row)}</Badge> },
    { id: "open", label: "Valuations", render: row =>
      <Button size="sm" variant="outline" aria-label={`Valuations of ${row.displayName}`} aria-pressed={row.privateAssetId === selectedId}
        onClick={() => setSelectedId(row.privateAssetId === selectedId ? null : row.privateAssetId)}>
        {row.privateAssetId === selectedId ? "Close" : row.history.length > 0 ? `${row.history.length} on file` : "None yet"}
      </Button> }
  ];

  return <section className="flex flex-col gap-3 text-sm" aria-labelledby="family-office-private-assets-heading" aria-busy={loading}>
    <h2 id="family-office-private-assets-heading" className="text-base font-semibold text-foreground">Private assets</h2>
    <p className="text-muted-foreground">
      Assets no institution reports on, such as property or a private company. Each value needs its date, method and document.
      {register ? ` A value more than ${register.staleAfterDays} days old stays in the total, flagged.` : ""}
    </p>
    <div role="status" className="text-xs">{loading ? "Loading private assets…" : ""}</div>
    {failure && <StatusBanner tone="warning" title="Private assets not shown" detail={failure} />}
    {failure && <div><Button size="sm" variant="outline" onClick={() => void reload()}>Load private assets again</Button></div>}
    {register && <>
      <DenseDataTable columns={columns} rows={register.assets} getRowId={row => row.privateAssetId} ariaLabel="Private assets"
        caption={`Values are as entered. Only ${register.baseCurrency} values are added to the household total.`}
        emptyText="No private assets are listed yet." />
      {register.withheldCount > 0 && <p className="text-xs text-muted-foreground">{register.withheldCount} more not shown: you do not have access to their owner.</p>}
      {selected && <Valuations key={selected.privateAssetId} asset={selected} register={register} onChanged={changed} />}
      {register.canAddAsset && <AddAsset register={register} onAdded={async id => { setSelectedId(id); await changed(); }} />}
      <p className="text-xs text-muted-foreground">{register.attestation}</p>
    </>}
  </section>;
}

/** Runs one request at a time and drops its result when the part of the screen it belongs to is gone. */
function useRequest() {
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState("");
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  const run = async (work: (signal: AbortSignal) => Promise<void>, unconfirmed: string) => {
    const controller = new AbortController();
    active.current?.abort();
    active.current = controller;
    setBusy(true);
    setFailure("");
    try {
      await work(controller.signal);
    } catch (error) {
      if (!controller.signal.aborted) setFailure(explain(error, unconfirmed));
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  };
  return { busy, failure, run };
}

function Valuations({ asset, register, onChanged }: { asset: PrivateAsset; register: PrivateAssetRegister; onChanged: () => Promise<void> }) {
  const [correcting, setCorrecting] = useState<PrivateAssetValuation | null>(null);
  const [saved, setSaved] = useState(0);
  const download = useRequest();
  const columns: DenseDataTableColumn<PrivateAssetValuation>[] = [
    { id: "date", label: "Valued on", render: row => row.valuationDate },
    { id: "value", label: "Value", numeric: true, render: money },
    { id: "method", label: "Method", render: row => row.method },
    { id: "status", label: "Status", render: row => row.supersededByValuationId ? "Corrected later"
      : row.valuationId === asset.current?.valuationId ? "Latest" : "Earlier" },
    { id: "recorded", label: "Recorded", render: row => `${row.recordedBy}, ${formatUtcTimestamp(new Date(row.recordedAtUtc))}` },
    { id: "note", label: "Note", render: row => row.note ?? "None" },
    { id: "document", label: "Document", render: row =>
      <Button size="sm" variant="outline" disabled={download.busy} disabledReason="A download is in progress."
        aria-label={`Download ${row.documentName} for ${row.valuationDate}`}
        onClick={() => void download.run(async signal => saveFile(await loadPrivateAssetDocument(register.familyOfficeId, asset.privateAssetId, row.valuationId, signal), row.documentName),
          "The document could not be downloaded. Try again.")}>{row.documentName}</Button> },
    ...(register.canRecord ? [{ id: "correct", label: "Correct", render: (row: PrivateAssetValuation) => row.supersededByValuationId ? null
      : <Button size="sm" variant="outline" aria-label={`Correct the ${row.valuationDate} valuation`} onClick={() => setCorrecting(row)}>Correct</Button> }] : [])
  ];
  return <div className="flex flex-col gap-3 rounded-sm border border-border p-3">
    <h3 className="font-semibold text-foreground">{asset.displayName}</h3>
    {asset.state === "DocumentUnavailable" && (
      <StatusBanner tone="danger" title="The latest value is not counted"
        detail="Its document is missing or has changed since it was recorded. Restore the document from a backup, or correct the valuation and attach the document again." />
    )}
    <DenseDataTable columns={columns} rows={asset.history} getRowId={row => row.valuationId} ariaLabel={`Valuations of ${asset.displayName}`}
      caption="Newest first. Corrected values stay listed." emptyText="No valuation has been recorded, so the value is unknown." />
    {download.failure && <StatusBanner role="alert" tone="danger" title="Document not downloaded" detail={download.failure} />}
    {register.canRecord && <ValuationForm key={`${correcting?.valuationId ?? "new"}:${saved}`} asset={asset} register={register} correcting={correcting}
      onCancel={() => setCorrecting(null)}
      onSaved={async () => { setCorrecting(null); setSaved(count => count + 1); await onChanged(); }} />}
  </div>;
}

function ValuationForm({ asset, register, correcting, onCancel, onSaved }: {
  asset: PrivateAsset; register: PrivateAssetRegister; correcting: PrivateAssetValuation | null; onCancel: () => void; onSaved: () => Promise<void>;
}) {
  const [date, setDate] = useState(correcting?.valuationDate ?? "");
  const [value, setValue] = useState(correcting?.value ?? "");
  const [currency, setCurrency] = useState(correcting?.currency ?? asset.current?.currency ?? register.baseCurrency);
  const [method, setMethod] = useState(correcting?.method ?? asset.current?.method ?? "");
  const [note, setNote] = useState("");
  const [file, setFile] = useState<File | null>(null);
  const save = useRequest();
  // One identity per set of answers: a retry after a lost reply cannot record the value twice.
  const identity = useRef<string | null>(null);
  const edit = (set: (next: string) => void) => (event: { target: { value: string } }) => { identity.current = null; set(event.target.value); };

  const amount = value.replace(/[,\s]/g, "");
  const missing = !date ? "Enter the valuation date."
    : !isTaxDecimalText(amount) || amount.startsWith("-") ? "Enter the value as a number, such as 250000 or 250000.50."
      : currency.trim().length !== 3 ? "Enter a three-letter currency."
        : !method.trim() ? "Say how the value was reached."
          : !file ? "Attach the document behind the value."
            : file.size > register.maxDocumentBytes ? `The document is larger than ${Math.floor(register.maxDocumentBytes / 1048576)} MB.`
              : correcting && !note.trim() ? "Say what was wrong." : null;

  const submit = () => save.run(async signal => {
    identity.current ??= crypto.randomUUID();
    await recordPrivateAssetValuation(register.familyOfficeId, asset.privateAssetId, {
      valuationId: identity.current, valuationDate: date, currency: currency.trim().toUpperCase(), value: amount, method: method.trim(),
      documentName: file!.name, documentBase64: await readFileBase64(file!), note: note.trim() || null,
      supersedesValuationId: correcting?.valuationId ?? null
    }, signal);
    await onSaved();
  }, "The service did not confirm this. Trying again is safe; the same valuation is never recorded twice.");

  const methodsId = `private-asset-methods-${asset.privateAssetId}`;
  return <form className="flex flex-col gap-3" aria-label={correcting ? "Correct a valuation" : "Add a valuation"}
    onSubmit={event => { event.preventDefault(); if (!missing && !save.busy) void submit(); }}>
    <h4 className="font-medium text-foreground">{correcting ? `Correct the ${correcting.valuationDate} valuation` : "Add a valuation"}</h4>
    <p className="text-xs text-muted-foreground">Enter the value of {asset.ownerName}'s own share, not the whole asset. Meridian adds it to the total as entered.</p>
    <div className="flex flex-wrap items-end gap-3">
      <label>Valuation date<Input type="date" className="mt-1" max={register.asOfDate} value={date} onChange={edit(setDate)} /></label>
      <label>Value<Input inputMode="decimal" className="mt-1" value={value} onChange={edit(setValue)} /></label>
      <label>Currency<Input className="mt-1 w-20" maxLength={3} value={currency} onChange={edit(setCurrency)} /></label>
      <label>Method<Input className="mt-1" maxLength={200} list={methodsId} value={method} onChange={edit(setMethod)} /></label>
      <datalist id={methodsId}>{METHODS.map(option => <option key={option} value={option} />)}</datalist>
      <label>Document<Input type="file" accept={DOCUMENT_TYPES} className="mt-1"
        onChange={event => { identity.current = null; setFile(event.target.files?.[0] ?? null); }} /></label>
      <label>{correcting ? "What was wrong" : "Note (optional)"}<Input className="mt-1" maxLength={1000} value={note} onChange={edit(setNote)} /></label>
    </div>
    <div className="flex flex-wrap items-center gap-2">
      <Button type="submit" size="sm" disabled={!!missing || save.busy} disabledReason={save.busy ? "The valuation is being recorded." : missing}>
        {correcting ? "Record correction" : "Record valuation"}
      </Button>
      {correcting && <Button type="button" size="sm" variant="outline" onClick={onCancel}>Cancel correction</Button>}
      <span role="status" className="text-xs text-muted-foreground">{save.busy ? "Recording the valuation…" : missing ?? ""}</span>
    </div>
    {save.failure && <StatusBanner role="alert" tone="danger" title="Valuation not recorded" detail={save.failure} />}
  </form>;
}

function AddAsset({ register, onAdded }: { register: PrivateAssetRegister; onAdded: (assetId: string) => Promise<void> }) {
  const [name, setName] = useState("");
  const [ownerId, setOwnerId] = useState(register.owners[0]?.ownerId ?? "");
  const save = useRequest();
  const identity = useRef<string | null>(null);
  const missing = name.trim() ? null : "Name the asset first.";
  const submit = () => save.run(async signal => {
    const privateAssetId = identity.current ??= crypto.randomUUID();
    await addPrivateAsset(register.familyOfficeId, { privateAssetId, ownerId, displayName: name.trim() }, signal);
    identity.current = null;
    setName("");
    await onAdded(privateAssetId);
  }, "The service did not confirm this. Trying again is safe.");
  return <form className="flex flex-col gap-2" aria-label="Add a private asset"
    onSubmit={event => { event.preventDefault(); if (!missing && !save.busy) void submit(); }}>
    <div className="flex flex-wrap items-end gap-3">
      <label>New private asset<Input className="mt-1" maxLength={200} value={name} onChange={event => { identity.current = null; setName(event.target.value); }} /></label>
      <label>Owner<Select className="mt-1" value={ownerId} onChange={event => { identity.current = null; setOwnerId(event.target.value); }}>
        {register.owners.map(owner => <option key={owner.ownerId} value={owner.ownerId}>{owner.displayName}</option>)}
      </Select></label>
      <Button type="submit" size="sm" variant="outline" disabled={!!missing || save.busy} disabledReason={missing ?? "The asset is being added."}>Add asset</Button>
    </div>
    {save.failure && <StatusBanner role="alert" tone="danger" title="Asset not added" detail={save.failure} />}
  </form>;
}
