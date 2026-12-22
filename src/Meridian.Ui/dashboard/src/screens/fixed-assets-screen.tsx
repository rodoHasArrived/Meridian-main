/**
 * Accounting → Fixed assets: register what a ledger book depreciates, schedule the month-end runs
 * and follow each one to its journal.
 *
 * The register holds terms, not postings. Buying or selling an asset is recorded by its own journal,
 * and depreciation reaches the ledger only when a person approves and posts the drafted run.
 */
import { useCallback, useEffect, useRef, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PageHeading } from "@/components/ui/page-heading";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { StatusBadge } from "@/design-system/status";
import { getFixedAssets, saveFixedAsset, type FixedAssetPosition, type FixedAssetWorkbench } from "@/lib/api/fixed-assets.api";
import { formatCurrencyAmount, formatTimestamp } from "@/lib/format";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { DepreciationScheduleSection } from "@/screens/fixed-assets-schedule";
import {
  EMPTY_ASSET_FORM, METHOD_LABELS, assetFormProblem, assetStatus, buildRegistration, canStateEarlier, depreciatedThroughFor, describeFixedAssetError,
  earlierProblem, needsEarlierAnswer, reviseAsset, type AssetForm, type FixedAssetError
} from "@/screens/fixed-assets.view-model";
import { Field } from "@/screens/portfolio-exchange-shared";
import type { LedgerBook } from "@/types";

type Load<T> = { state: "loading" } | { state: "ready"; data: T } | { state: "error"; error: FixedAssetError };
const utcToday = () => new Date().toISOString().slice(0, 10);

export function FixedAssetsScreen() {
  const [search, setSearch] = useSearchParams();
  const bookId = search.get("ledgerBookId")?.trim() ?? "";
  const [books, setBooks] = useState<Load<LedgerBook[]>>({ state: "loading" });

  const readBooks = useCallback(async (signal?: AbortSignal) => {
    setBooks({ state: "loading" });
    try {
      const data = await getLedgerBooks({ signal, allowDevelopmentFallback: false });
      if (!signal?.aborted) setBooks({ state: "ready", data });
    } catch (error) {
      if (!signal?.aborted) setBooks({ state: "error", error: describeFixedAssetError(error, "Could not load the ledger books") });
    }
  }, []);
  useEffect(() => {
    const controller = new AbortController();
    void readBooks(controller.signal);
    return () => controller.abort();
  }, [readBooks]);
  const book = books.state === "ready" ? books.data.find((candidate) => candidate.ledgerBookId === bookId) ?? null : null;

  return (
    <section className="flex flex-col gap-4" aria-labelledby="fixed-assets-heading">
      <PageHeading id="fixed-assets-heading" title="Fixed assets"
        purpose="Register the assets a ledger book depreciates, schedule month-end depreciation and follow each run to its journal." />
      {books.state === "loading" ? <StatusBanner role="status" tone="info" title="Loading ledger books" /> : null}
      {books.state === "error" ? <Failure error={books.error} onRetry={() => void readBooks()} /> : null}
      {books.state === "ready" && books.data.length === 0 ? (
        <StatusBanner tone="info" title="There are no ledger books in this company" detail={<>Create one in <Link className="underline" to={WORKSTATION_ROUTE_CATALOG.accountingConfigure}>Configure</Link>, then return here.</>} />
      ) : null}
      {books.state === "ready" && books.data.length > 0 ? (
        <div className="flex max-w-md flex-col gap-1.5">
          <Label htmlFor="fa-book">Ledger book</Label>
          <Select id="fa-book" value={book?.ledgerBookId ?? ""} placeholder="Choose a book" onChange={(event) => {
            const next = event.target.value;
            setSearch((current) => { const params = new URLSearchParams(current); params.set("ledgerBookId", next); return params; }, { replace: true });
          }}>
            {books.data.map((candidate) => <option key={candidate.ledgerBookId} value={candidate.ledgerBookId}>{`${candidate.displayName} (${candidate.baseCurrency}, ${candidate.fundProfileId})`}</option>)}
          </Select>
        </div>
      ) : null}
      {bookId && books.state === "ready" && books.data.length > 0 && !book ? (
        <StatusBanner tone="warning" title="The linked ledger book is not available" detail="It does not exist in this company, or you cannot read it. Choose another book." />
      ) : null}
      {book ? <FixedAssetBook key={book.ledgerBookId} fundProfileId={book.fundProfileId} ledgerBookId={book.ledgerBookId} /> : null}
    </section>
  );
}

function Failure({ error, onRetry }: { error: FixedAssetError; onRetry?: () => void }) {
  return (
    <>
      <StatusBanner role="alert" tone="danger" title={error.title} detail={error.detail} />
      {error.retryable && onRetry ? <div><Button size="sm" variant="outline" onClick={onRetry}>Try again</Button></div> : null}
    </>
  );
}

/** Everything for one book; the parent remounts it when the book changes. */
function FixedAssetBook({ fundProfileId, ledgerBookId }: { fundProfileId: string; ledgerBookId: string }) {
  const [load, setLoad] = useState<Load<FixedAssetWorkbench>>({ state: "loading" });
  const [today] = useState(utcToday);
  const request = useRef<AbortController | null>(null);

  const read = useCallback(async () => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    try {
      const data = await getFixedAssets({ fundProfileId, ledgerBookId }, { signal: controller.signal });
      if (!controller.signal.aborted) setLoad({ state: "ready", data });
    } catch (error) {
      if (!controller.signal.aborted) setLoad({ state: "error", error: describeFixedAssetError(error, "Could not load the fixed assets") });
    }
  }, [fundProfileId, ledgerBookId]);
  useEffect(() => {
    void read();
    return () => request.current?.abort();
  }, [read]);

  if (load.state === "loading") return <StatusBanner role="status" tone="info" title="Loading fixed assets" />;
  if (load.state === "error") return <Failure error={load.error} onRetry={() => { setLoad({ state: "loading" }); void read(); }} />;
  return (
    <>
      <RegisterSection book={load.data} today={today} onChanged={read} />
      <DepreciationScheduleSection book={load.data} today={today} onChanged={read} />
    </>
  );
}

function RegisterSection({ book, today, onChanged }: { book: FixedAssetWorkbench; today: string; onChanged: () => Promise<void> }) {
  const [openId, setOpenId] = useState<string | null>(null);
  const [adding, setAdding] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const open = book.assets.find((asset) => asset.assetId === openId) ?? null;
  const money = (value: number) => formatCurrencyAmount(value, book.currency);
  const columns: DenseDataTableColumn<FixedAssetPosition>[] = [
    { id: "asset", label: "Asset", rowHeader: true, render: (asset) => asset.displayName },
    { id: "status", label: "Status", render: (asset) => { const status = assetStatus(asset, today); return <StatusBadge status={status.severity} label={status.label} />; } },
    { id: "service", label: "In service", render: (asset) => asset.inServiceDate },
    { id: "cost", label: "Cost", numeric: true, render: (asset) => money(asset.cost) },
    { id: "recorded", label: "Recorded before", numeric: true, render: (asset) => money(asset.recordedBefore) },
    { id: "posted", label: "Posted here", numeric: true, render: (asset) => money(asset.posted) },
    { id: "awaiting", label: "Awaiting posting", numeric: true, render: (asset) => money(asset.awaitingPosting) },
    { id: "net", label: "Net book value", numeric: true, render: (asset) => money(asset.netBookValue) },
    { id: "open", label: "Details", render: (asset) => (
      <Button size="sm" variant="ghost" aria-expanded={openId === asset.assetId} aria-label={`${openId === asset.assetId ? "Hide" : "Show"} ${asset.displayName}`}
        onClick={() => { setMessage(null); setOpenId(openId === asset.assetId ? null : asset.assetId); }}>{openId === asset.assetId ? "Hide" : "Show"}</Button>
    ) }
  ];
  const changed = async (text: string) => { await onChanged(); setMessage(text); };

  return (
    <Card>
      <CardHeader>
        <CardTitle>Asset register</CardTitle>
        <CardDescription>Net book value is cost less depreciation recorded before and posted here. The register does not post the purchase or sale of an asset.</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <DenseDataTable ariaLabel="Fixed assets" rows={book.assets} getRowId={(asset) => asset.assetId} emptyText="No fixed asset is registered to this book." columns={columns} />
        {message ? <StatusBanner role="status" tone="success" title={message} /> : null}
        {open ? <AssetDetail key={`${open.assetId}:${open.revisions.length}`} asset={open} book={book} today={today} onChanged={changed} /> : null}
        {!book.canManage ? <p className="text-xs text-muted-foreground">Registering or retiring assets needs the Manage ledger reports permission.</p>
          : adding ? <AssetEntry book={book} today={today} onCancel={() => setAdding(false)} onSaved={async (name) => { setAdding(false); await changed(`${name} is registered.`); }} />
            : <div><Button size="sm" onClick={() => { setMessage(null); setAdding(true); }}>Register an asset</Button></div>}
      </CardContent>
    </Card>
  );
}

function EarlierDepreciationFields({ value, recordedThrough, onChange }: {
  value: AssetForm["earlier"]; recordedThrough: string; onChange: (patch: { earlier?: AssetForm["earlier"]; recordedThrough?: string }) => void;
}) {
  return (
    <>
      <div className="flex flex-col gap-1.5">
        <Label htmlFor="fa-earlier">Depreciation before this month</Label>
        <Select id="fa-earlier" value={value} placeholder="State it; it is not guessed" onChange={(event) => onChange({ earlier: event.target.value as AssetForm["earlier"] })}>
          <option value="recorded">Already in the ledger</option>
          <option value="none">None recorded; charge it in the next run</option>
        </Select>
      </div>
      {value === "recorded" ? (
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="fa-recorded">Recorded through (a month end)</Label>
          <Input id="fa-recorded" type="date" value={recordedThrough} onChange={(event) => onChange({ recordedThrough: event.target.value })} />
        </div>
      ) : null}
    </>
  );
}

function AssetEntry({ book, today, onCancel, onSaved }: { book: FixedAssetWorkbench; today: string; onCancel: () => void; onSaved: (name: string) => Promise<void> }) {
  const [form, setForm] = useState<AssetForm>(EMPTY_ASSET_FORM);
  // One id per form, so sending it again after a lost response registers the asset once.
  const [assetId] = useState(() => crypto.randomUUID());
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<FixedAssetError | null>(null);
  const change = (patch: Partial<AssetForm>) => { setError(null); setForm((current) => ({ ...current, ...patch })); };
  const problem = assetFormProblem(form, today);
  const text = (field: "displayName" | "cost" | "salvageValue" | "inServiceDate" | "usefulLifeMonths" | "factor" | "evidenceUri", label: string, props: { type?: string; placeholder?: string } = {}) => (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={`fa-${field}`}>{label}</Label>
      <Input id={`fa-${field}`} value={form[field]} onChange={(event) => change({ [field]: event.target.value })} {...props} />
    </div>
  );
  const save = async () => {
    setBusy(true);
    setError(null);
    try {
      await saveFixedAsset(buildRegistration(form, { fundProfileId: book.fundProfileId, ledgerBookId: book.ledgerBookId }, book.currency, assetId, today));
      await onSaved(form.displayName.trim());
    } catch (failure) {
      setError(describeFixedAssetError(failure, "Could not register the asset"));
      setBusy(false);
    }
  };
  return (
    <form aria-label="Register an asset" className="flex flex-col gap-3 rounded-md border border-border p-3" onSubmit={(event) => { event.preventDefault(); void save(); }}>
      <p className="text-xs text-muted-foreground">Cost, life, method and dates cannot be changed later, because posted depreciation is not recalculated.</p>
      <fieldset disabled={busy} className="grid min-w-0 gap-3 sm:grid-cols-3">
        <legend className="sr-only">Asset terms</legend>
        {text("displayName", "Asset name")}
        {text("cost", `Cost (${book.currency})`, { placeholder: "36000.00" })}
        {text("salvageValue", `Salvage value (${book.currency})`)}
        {text("inServiceDate", "In service from", { type: "date" })}
        {text("usefulLifeMonths", "Useful life in months", { placeholder: "36" })}
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="fa-method">Method</Label>
          <Select id="fa-method" value={form.method} onChange={(event) => change({ method: event.target.value as AssetForm["method"] })}>
            <option value="StraightLine">{METHOD_LABELS.StraightLine}</option>
            <option value="DecliningBalance">{METHOD_LABELS.DecliningBalance}</option>
          </Select>
        </div>
        {form.method === "DecliningBalance" ? text("factor", "Declining-balance factor") : null}
        {needsEarlierAnswer(form.inServiceDate, today) ? <EarlierDepreciationFields value={form.earlier} recordedThrough={form.recordedThrough} onChange={change} /> : null}
        {text("evidenceUri", "Invoice or source location")}
      </fieldset>
      {error ? <Failure error={error} /> : null}
      <div className="flex flex-wrap items-center gap-2">
        <Button size="sm" type="submit" busy={busy} busyLabel="Registering…" disabled={busy || problem !== null} disabledReason={problem ?? "The asset is being registered."}>Register asset</Button>
        <Button size="sm" type="button" variant="ghost" onClick={onCancel} disabled={busy} disabledReason="The asset is being registered.">Cancel</Button>
        {problem ? <p className="text-xs text-muted-foreground">{problem}</p> : null}
      </div>
    </form>
  );
}

function AssetDetail({ asset, book, today, onChanged }: { asset: FixedAssetPosition; book: FixedAssetWorkbench; today: string; onChanged: (message: string) => Promise<void> }) {
  const status = assetStatus(asset, today);
  const undecided = canStateEarlier(asset, today);
  const [action, setAction] = useState<"retire" | "earlier" | null>(null);
  const [retiredOn, setRetiredOn] = useState("");
  const [earlier, setEarlier] = useState<AssetForm["earlier"]>("");
  const [recordedThrough, setRecordedThrough] = useState("");
  const [evidenceUri, setEvidenceUri] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<FixedAssetError | null>(null);
  const problem = (action === "retire"
    ? !retiredOn ? "Enter the retirement date." : retiredOn < asset.inServiceDate ? "The asset cannot retire before it enters service." : null
    : earlierProblem(earlier, recordedThrough, asset.inServiceDate)) ?? (evidenceUri.trim() ? null : "Enter where the supporting source is kept.");
  const save = async () => {
    setBusy(true);
    setError(null);
    try {
      const scope = { fundProfileId: book.fundProfileId, ledgerBookId: book.ledgerBookId };
      await saveFixedAsset(reviseAsset(asset, scope, action === "retire" ? { retiredOn, evidenceUri }
        : { depreciatedThrough: depreciatedThroughFor(earlier, recordedThrough, asset.inServiceDate), evidenceUri }));
      await onChanged(action === "retire" ? `${asset.displayName} is retired from ${retiredOn}.` : `Earlier depreciation of ${asset.displayName} is recorded.`);
      setAction(null);
    } catch (failure) {
      setError(describeFixedAssetError(failure, "Could not save the change"));
    } finally {
      setBusy(false);
    }
  };

  return (
    <section aria-label={asset.displayName} className="flex flex-col gap-3 rounded-md border border-border p-3">
      {status.detail ? <StatusBanner tone={status.severity === "blocked" ? "danger" : status.severity === "action" ? "warning" : "info"} title={status.label} detail={status.detail} /> : null}
      <dl className="grid gap-3 sm:grid-cols-3">
        <Field label="Method">{asset.method === "DecliningBalance" ? `${METHOD_LABELS.DecliningBalance}, factor ${asset.decliningBalanceFactor}` : METHOD_LABELS[asset.method]}</Field>
        <Field label="Useful life">{`${asset.usefulLifeMonths} months`}</Field>
        <Field label="Salvage value">{formatCurrencyAmount(asset.salvageValue, book.currency)}</Field>
        <Field label="Still to charge">{formatCurrencyAmount(asset.remaining, book.currency)}</Field>
        <Field label="Recorded through">{asset.depreciatedThrough === null ? "Not stated" : asset.depreciatedThrough < asset.inServiceDate ? "None recorded before" : asset.depreciatedThrough}</Field>
        <Field label="Source">{asset.evidenceUri}</Field>
      </dl>
      <TechnicalDetails label="Entry history">
        <ul className="list-disc pl-5 text-xs text-muted-foreground">
          <li>{`Current: saved by ${asset.registeredBy} at ${formatTimestamp(asset.registeredAtUtc)}`}</li>
          {[...asset.revisions].reverse().map((revision) => <li key={revision.registeredAtUtc}>{`Earlier: saved by ${revision.registeredBy} at ${formatTimestamp(revision.registeredAtUtc)}, source ${revision.evidenceUri}`}</li>)}
        </ul>
      </TechnicalDetails>
      {book.canManage && action === null ? (
        <div className="flex flex-wrap gap-2">
          {undecided ? <Button size="sm" onClick={() => setAction("earlier")}>State earlier depreciation</Button> : null}
          {asset.retiredOn === null ? <Button size="sm" variant="outline" onClick={() => setAction("retire")}>Retire asset</Button> : null}
        </div>
      ) : null}
      {action ? (
        <form aria-label={action === "retire" ? "Retire asset" : "State earlier depreciation"} className="flex flex-col gap-3" onSubmit={(event) => { event.preventDefault(); void save(); }}>
          {action === "retire" ? <p className="text-xs text-muted-foreground">No depreciation is charged for the month it retires, unless it retires on the last day. Journals already drafted are not changed.</p>
            : <p className="text-xs text-muted-foreground">This cannot be changed afterwards.</p>}
          <fieldset disabled={busy} className="grid min-w-0 gap-3 sm:grid-cols-3">
            <legend className="sr-only">Change</legend>
            {action === "retire" ? (
              <div className="flex flex-col gap-1.5"><Label htmlFor="fa-retired">Retired on</Label><Input id="fa-retired" type="date" value={retiredOn} onChange={(event) => setRetiredOn(event.target.value)} /></div>
            ) : <EarlierDepreciationFields value={earlier} recordedThrough={recordedThrough} onChange={(patch) => { if (patch.earlier !== undefined) setEarlier(patch.earlier); if (patch.recordedThrough !== undefined) setRecordedThrough(patch.recordedThrough); }} />}
            <div className="flex flex-col gap-1.5"><Label htmlFor="fa-change-evidence">Supporting source location</Label><Input id="fa-change-evidence" value={evidenceUri} onChange={(event) => setEvidenceUri(event.target.value)} /></div>
          </fieldset>
          {error ? <Failure error={error} /> : null}
          <div className="flex flex-wrap items-center gap-2">
            <Button size="sm" type="submit" busy={busy} busyLabel="Saving…" disabled={busy || problem !== null} disabledReason={problem ?? "The change is being saved."}>{action === "retire" ? "Confirm retirement" : "Record"}</Button>
            <Button size="sm" type="button" variant="ghost" disabled={busy} disabledReason="The change is being saved." onClick={() => { setAction(null); setError(null); }}>Cancel</Button>
            {problem ? <p className="text-xs text-muted-foreground">{problem}</p> : null}
          </div>
        </form>
      ) : null}
    </section>
  );
}
