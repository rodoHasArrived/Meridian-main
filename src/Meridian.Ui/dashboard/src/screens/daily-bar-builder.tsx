import { useEffect, useRef, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { HISTORICAL_PRICE_BASES, previewDailyBars, type DailyBarPreview } from "@/lib/api/declarative-connectors.api";
import { isApiError } from "@/lib/api-errors";
import { PRICE_BASIS_LABELS, priceBasisLabel } from "./data-screen.declarative-resolution.view-model";
import { barFields, buildDailyBarDraft, maxPages } from "./daily-bar-definition";

const grid = "grid gap-3 sm:grid-cols-2 xl:grid-cols-4";
const example = '{"data":[{"date":"2026-01-05","symbol":"AAPL","currency":"USD","open":100,"high":103,"low":99,"close":102,"volume":1250}]}';
type Preview = Awaited<ReturnType<typeof previewDailyBars>> & Omit<ReturnType<typeof buildDailyBarDraft>, "request">;
type Bar = NonNullable<DailyBarPreview["bars"]>[number];
const columns: DenseDataTableColumn<Bar>[] = [
  { id: "date", label: "Session", rowHeader: true, render: row => row.sessionDate },
  { id: "symbol", label: "Symbol", render: row => row.symbol },
  ...(["open", "high", "low", "close", "volume"] as const).map(key => ({
    id: key, label: key[0].toUpperCase() + key.slice(1), numeric: true, render: (row: Bar) => row[key]
  }))
];

function PreviewResult({ preview }: { preview: Preview }) {
  const { result, canonical, connectorId, connectorVersion } = preview;
  const bars = result.bars ?? [];
  const refusals = Object.entries(result.rejectionsByCode ?? {});
  const filename = `${connectorId}-${connectorVersion.replace(/[^a-zA-Z0-9.-]/g, "-")}.json`;
  return (
    <section aria-label="Offline preview results" className="space-y-3 border-t border-border pt-3">
      <h4 role="status" className="font-semibold">Outcome {result.outcome} · {result.rowsReceived} received · {bars.length + result.barsOmitted} admitted</h4>
      <p>Mapped symbol <strong>{preview.mappedSymbol}</strong> · {preview.session} · {result.currency} · {priceBasisLabel(result.priceBasis)} prices</p>
      {result.error && <p role="alert" className="text-danger">{result.error}</p>}
      {refusals.length > 0 && <div>
        <h5 className="font-semibold">Rejections by reason</h5>
        <p>{refusals.map(([code, count]) => `${code} × ${count}`).join(" · ")}</p>
        <ul className="list-disc pl-5">{result.rejections?.map((row, i) =>
          <li key={i}>{row.rowIndex >= 0 ? `Row index ${row.rowIndex} · ` : ""}{row.sessionDate} {row.code} — {row.detail}</li>)}</ul>
      </div>}
      <DenseDataTable columns={columns} rows={bars} getRowId={row => row.sessionDate}
        ariaLabel="Admitted daily bars" emptyText="No bars admitted. Check the mapping and samples." />
      {result.barsOmitted > 0 && <p>{result.barsOmitted} additional admitted bars omitted.</p>}
      {result.duplicateRowsCollapsed > 0 && <p>Duplicates collapsed · {result.duplicateRowsCollapsed}</p>}
      {result.unusedSamplePages > 0 && <p>Unused sample pages · {result.unusedSamplePages}</p>}
      {bars.length > 0 && <>
        <a className="font-semibold underline" download={filename} href={"data:application/json;charset=utf-8," + encodeURIComponent(canonical)}>
          Export definition v{connectorVersion} (JSON)
        </a>
        <p className="break-all text-xs text-muted-foreground">Schema v1 · {result.definitionRevision} · No samples or credential values</p>
        <h5 className="font-semibold">Manual installation required</h5>
        <ol className="list-decimal space-y-1 pl-5">
          <li>Confirm vendor entitlement and place {filename} in the host’s config/connectors directory.</li>
          {preview.bearer && <li>Set <code>MERIDIAN_CONNECTOR_SECRET__{connectorId.toUpperCase().replace(/[.-]/g, "_")}</code> to the bearer token in the Meridian host process environment before restarting.</li>}
          <li>
            In the host’s backfill configuration, append a disabled instance to the declarative connectors list.
            Choose a unique instance ID and verify the file path. Enable the instance only when authorized.
            <pre className="mt-2 overflow-x-auto border border-border p-2 text-xs"><code>{JSON.stringify({
              Backfill: { DeclarativeConnectors: [{
                InstanceId: `${connectorId.slice(0, 42)}-daily`,
                DefinitionPath: `config/connectors/${filename}`,
                Enabled: false
              }] }
            }, null, 2)}</code></pre>
          </li>
          <li>Restart Meridian, then reload this catalog and check the instance and revision.</li>
        </ol>
      </>}
    </section>
  );
}

export function DailyBarBuilder() {
  const [open, setOpen] = useState(false);
  return open ? <Editor cancel={() => setOpen(false)} /> :
    <Button type="button" size="sm" onClick={() => setOpen(true)}>Build daily-bar connector</Button>;
}

function Editor({ cancel }: { cancel: () => void }) {
  const [pages, setPages] = useState(1);
  const [unix, setUnix] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [preview, setPreview] = useState<Preview>();
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);

  function invalidate() {
    active.current?.abort();
    setPreview(undefined);
    setError("");
    setBusy(false);
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    invalidate();
    const controller = new AbortController();
    active.current = controller;
    try {
      const { request, ...summary } = buildDailyBarDraft(new FormData(event.currentTarget));
      setBusy(true);
      const response = await previewDailyBars(request, controller.signal);
      if (!controller.signal.aborted) setPreview({ ...summary, ...response });
    } catch (cause) {
      if (!controller.signal.aborted) {
        setError(isApiError(cause) && (cause.status === 401 || cause.status === 403)
          ? "Sign in with ManageProviders permission to preview connectors." :
          cause instanceof Error ? cause.message : "Offline preview failed.");
      }
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  return (
    <form aria-label="Daily-bar definition" autoComplete="off" onChange={invalidate} onSubmit={submit}
      className="space-y-4 border border-border bg-card p-4 text-sm">
      <div className="flex items-center justify-between gap-2">
        <h4 className="font-semibold">Daily bars · REST / JSON · Schema v1</h4>
        <Button type="button" variant="outline" size="sm" onClick={cancel}>Cancel</Button>
      </div>
      <p>Provider managers can test a definition with sample responses. Offline preview does not contact the vendor, prove entitlement, save a connector or enable it. Use sanitized samples only. Never paste credentials.</p>
      <fieldset className={grid}>
        <legend className="mb-2 font-semibold">Definition</legend>
        <label>Connector ID<Input name="connectorId" defaultValue="example-daily" required /></label>
        <label>Display name<Input name="displayName" defaultValue="Example daily" required maxLength={100} /></label>
        <label>Connector version<Input name="version" defaultValue="1.0.0" maxLength={32} required /></label>
        <label>Authentication<Select name="auth"><option value="none">None</option><option value="bearer">Bearer · use connector ID as secret reference</option></Select></label>
        <label>HTTPS host<Input name="host" defaultValue="api.example.com" pattern="[a-zA-Z0-9.\-]+" required /></label>
        <label>GET path<Input name="path" defaultValue="/v1/prices/{{symbol}}" required /></label>
        <label>Symbol case<Select name="case"><option value="upper">Uppercase</option><option value="lower">Lowercase</option><option value="preserve">Preserve</option></Select></label>
        <label>Next cursor path (optional)<Input name="cursor" placeholder="$.next" /></label>
      </fieldset>
      <p className="text-muted-foreground">Requests use start and end dates (yyyy-MM-dd) and an optional cursor query parameter.</p>
      <fieldset className={grid}>
        <legend className="mb-2 font-semibold">Daily price and session meaning</legend>
        <label>Price basis<Select name="priceBasis" defaultValue="" required>
          <option value="">Choose documented basis</option>
          {HISTORICAL_PRICE_BASES.map(basis => <option key={basis} value={basis}>{PRICE_BASIS_LABELS[basis]}</option>)}
        </Select></label>
        <label>Currency<Input name="currency" defaultValue="USD" required maxLength={3} /></label>
        <label>Timestamp meaning<Select name="meaning" onChange={event => setUnix(event.target.value === "unixSeconds")}>
          <option value="sessionDate">Session date (yyyy-MM-dd)</option><option value="unixSeconds">Unix seconds</option>
        </Select></label>
        {unix && <label>Exchange time zone<Input name="zone" placeholder="America/New_York" required /></label>}
      </fieldset>
      <fieldset className={grid}>
        <legend className="mb-2 font-semibold">JSON mapping · field paths start at each row</legend>
        <label>Rows path<Input name="rowsPath" defaultValue="$.data" required /></label>
        {barFields.map(field => {
          const optional = field === "currency" || field === "symbol";
          return <label key={field}>{field[0].toUpperCase() + field.slice(1)} path{optional && " (optional)"}
            <Input name={"field-" + field} defaultValue={"$." + field} required={!optional} />
          </label>;
        })}
      </fieldset>
      <fieldset className={grid}>
        <legend className="mb-2 font-semibold">Offline sample · up to 10 pages, 2 MiB total request</legend>
        <label>Preview symbol<Input name="symbol" defaultValue="AAPL" maxLength={64} required /></label>
        <label>First session<Input name="from" type="date" defaultValue="2026-01-05" required /></label>
        <label>Last session<Input name="to" type="date" defaultValue="2026-01-09" required /></label>
      </fieldset>
      {Array.from({ length: pages }, (_, i) => <label className="block" key={i}>Sample response {i + 1}
        <TextArea required name="page" spellCheck={false} className="font-mono" defaultValue={i === 0 ? example : ""} />
      </label>)}
      <div className="flex flex-wrap gap-2">
        <Button size="sm" type="submit" disabled={busy}>{busy ? "Checking…" : "Validate and preview offline"}</Button>
        <Button type="button" size="sm" variant="outline" disabled={pages >= maxPages}
          onClick={() => { invalidate(); setPages(pages + 1); }}>Add sample page</Button>
        {pages > 1 && <Button type="button" size="sm" variant="outline"
          onClick={() => { invalidate(); setPages(pages - 1); }}>Remove last page</Button>}
      </div>
      {error && <p role="alert" className="whitespace-pre-wrap text-danger">{error}</p>}
      {preview && <PreviewResult preview={preview} />}
    </form>
  );
}
