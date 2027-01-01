import { triggerBackfill } from "@/lib/api/provider-management.api";
import { ProviderProvenancePanel } from "@/components/meridian/provider-provenance-panel";
import { DailyBarBuilder } from "./daily-bar-builder";
import { useCallback, useEffect, useRef, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { DesignSystemStatus } from "@/design-system/status";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import {
  declarativeConnectorsApi,
  HISTORICAL_DATA_USES,
  HISTORICAL_PRICE_BASES,
  type DeclarativeConnectorsApi,
  type DeclarativeSourceResolveQuery,
  type HistoricalDataUseName,
  type HistoricalPriceBasisName
} from "@/lib/api/declarative-connectors.api";
import {
  buildDeclarativeCatalogModel,
  buildSourceResolutionQuery,
  buildSourceResolutionModel,
  DATA_USE_LABELS,
  DEFAULT_SOURCE_RESOLUTION_FORM,
  PRICE_BASIS_LABELS,
  type DeclarativeCatalogDiagnosticRow,
  type DeclarativeCatalogModel,
  type DeclarativeCatalogRow,
  type SourceEvaluationModel,
  type SourceResolutionFormState,
  type SourceResolutionModel
} from "@/screens/data-screen.declarative-resolution.view-model";

const CATALOG_COLUMNS: DenseDataTableColumn<DeclarativeCatalogRow>[] = [
  { id: "instance", label: "Instance", rowHeader: true, render: (row) => <span><span className="font-medium">{row.displayName}</span><span className="block text-xs text-muted-foreground">{row.instanceId} · {row.connectorText}</span></span> },
  { id: "state", label: "State", render: (row) => <DesignSystemStatus status={row.severity}>{row.stateLabel}</DesignSystemStatus> },
  { id: "priority", label: "Priority", numeric: true, sortValue: (row) => row.priority, render: (row) => row.priority },
  { id: "basis", label: "Price basis", render: (row) => row.priceBasisText },
  { id: "currency", label: "Currency", render: (row) => row.currency },
  { id: "markets", label: "Markets", render: (row) => row.marketsText },
  { id: "host", label: "Host", hideable: true, render: (row) => <span>{row.baseHost}<span className="block text-xs text-muted-foreground">{row.environment}</span></span> },
  { id: "credential", label: "Credential", render: (row) => row.credentialText },
  { id: "revision", label: "Revision", hideable: true, defaultHidden: true, render: (row) => row.revisionText }
];

const DIAGNOSTIC_COLUMNS: DenseDataTableColumn<DeclarativeCatalogDiagnosticRow>[] = [
  { id: "instance", label: "Instance", rowHeader: true, render: (row) => <span>{row.instanceId}<span className="block text-xs text-muted-foreground">{row.definitionPath}</span></span> },
  { id: "path", label: "Path", render: (row) => <code className="text-xs">{row.path}</code> },
  { id: "code", label: "Code", render: (row) => <code className="text-xs">{row.code}</code> },
  { id: "message", label: "Message", render: (row) => row.message }
];

function IdList({ label, ids }: { label: string; ids: string[] }) {
  if (ids.length === 0) return null;
  return (
    <section aria-label={label} className="space-y-1">
      <h4 className="text-sm font-semibold">{label}</h4>
      <ul className="flex flex-wrap gap-2 text-sm">
        {ids.map((id) => <li key={id}><code className="rounded border border-border px-1.5 py-0.5 text-xs">{id}</code></li>)}
      </ul>
    </section>
  );
}

function CatalogSection({ model }: { model: DeclarativeCatalogModel }) {
  if (model.isEmpty) {
    return <p role="status" className="text-sm text-muted-foreground">No declarative connector instances are configured. Add one under the backfill configuration to make it available for resolution.</p>;
  }
  return (
    <div className="space-y-4">
      <p role="status" className="text-sm">{model.summaryText}</p>
      <p className="text-xs text-muted-foreground">{model.evidenceText} Only secret names and where to supply them are shown; secret values are never returned.</p>
      <DenseDataTable
        columns={CATALOG_COLUMNS}
        rows={model.rows}
        getRowId={(row) => row.rowId}
        ariaLabel="Declarative connector instances"
        emptyText="No declarative connector instance registered."
      />
      <IdList label="Disabled instances without a loaded definition" ids={model.disabledOnlyIds} />
      {model.diagnostics.length > 0 ? (
        <section aria-label="Rejected definitions" className="space-y-2">
          <h4 className="text-sm font-semibold">Rejected definitions</h4>
          <p className="text-xs text-muted-foreground">These instances are not registered and cannot serve data until their definitions validate.</p>
          <DenseDataTable
            columns={DIAGNOSTIC_COLUMNS}
            rows={model.diagnostics}
            getRowId={(row) => row.rowId}
            ariaLabel="Rejected definition diagnostics"
            emptyText="No rejected definitions."
          />
        </section>
      ) : null}
      <IdList label="Retained-only instances (evidence kept, no longer configured)" ids={model.retainedOnlyIds} />
    </div>
  );
}

function SourceEvaluationCard({ evaluation }: { evaluation: SourceEvaluationModel }) {
  return (
    <li>
      <article aria-label={`Source ${evaluation.sourceId}`} className="space-y-2 border border-border bg-card p-3">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h5 className="text-sm font-semibold">
            {evaluation.eligible ? <span className="mr-2 tabular-nums">{evaluation.rankText}</span> : null}
            {evaluation.sourceId}
            <span className="ml-2 text-xs font-normal text-muted-foreground">{evaluation.kindLabel}</span>
          </h5>
          <DesignSystemStatus status={evaluation.severity}>{evaluation.eligible ? "Eligible" : "Excluded"}</DesignSystemStatus>
        </div>
        {evaluation.blocking.length > 0 ? (
          <ul aria-label={`Why ${evaluation.sourceId} is excluded`} className="space-y-1 text-sm">
            {evaluation.blocking.map((finding) => (
              <li key={finding.key}>
                <span className="font-medium text-danger">{finding.label}</span> <code className="text-xs text-muted-foreground">{finding.code}</code>
                <span className="block text-muted-foreground">{finding.detail}</span>
              </li>
            ))}
          </ul>
        ) : null}
        {evaluation.notes.length > 0 ? (
          <ul aria-label={`Notes for ${evaluation.sourceId}`} className="space-y-1 text-sm">
            {evaluation.notes.map((finding) => (
              <li key={finding.key}>
                <span className="font-medium">Note: {finding.label}</span> <code className="text-xs text-muted-foreground">{finding.code}</code>
                <span className="block text-muted-foreground">{finding.detail}</span>
              </li>
            ))}
          </ul>
        ) : null}
        {evaluation.instrument ? (
          <div aria-label={`Instrument resolution for ${evaluation.sourceId}`} role="group" className="space-y-1 text-xs">
            <div className="flex flex-wrap items-center gap-2">
              <span className="text-muted-foreground">Instrument {evaluation.instrument.canonicalSymbol}</span>
              <DesignSystemStatus status={evaluation.instrument.severity}>{evaluation.instrument.statusLabel}</DesignSystemStatus>
            </div>
            {evaluation.instrument.segments.length > 0 ? (
              <ul className="space-y-0.5">
                {evaluation.instrument.segments.map((segment) => (
                  <li key={segment.key}><code>{segment.providerSymbol}</code> · {segment.rangeText}</li>
                ))}
              </ul>
            ) : null}
            {evaluation.instrument.unresolved.length > 0 ? (
              <ul className="space-y-0.5 text-danger">
                {evaluation.instrument.unresolved.map((gap) => <li key={gap.key}>Unresolved: {gap.rangeText}</li>)}
              </ul>
            ) : null}
          </div>
        ) : null}
      </article>
    </li>
  );
}

function ResolutionResult({ model }: { model: SourceResolutionModel }) {
  return (
    <section aria-label="Source resolution decision" className="space-y-3" aria-live="polite">
      <StatusBanner
        role="status"
        tone={model.status === "resolved" ? "success" : "danger"}
        title={model.headline}
        detail={model.detail}
      />
      <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-4 gap-y-1 text-xs">
        {model.requirementFacts.map((fact) => (
          <div key={fact.label} className="contents"><dt className="text-muted-foreground">{fact.label}</dt><dd>{fact.value}</dd></div>
        ))}
      </dl>
      <p className="text-xs text-muted-foreground">{model.scopeText}</p>
      {model.eligible.length > 0 ? (
        <section aria-label="Eligible sources in order" className="space-y-2">
          <h4 className="text-sm font-semibold">Eligible sources, in the order they are tried</h4>
          <ol className="space-y-2">{model.eligible.map((evaluation) => <SourceEvaluationCard key={evaluation.sourceId} evaluation={evaluation} />)}</ol>
        </section>
      ) : null}
      {model.excluded.length > 0 ? (
        <section aria-label="Excluded sources" className="space-y-2">
          <h4 className="text-sm font-semibold">Excluded sources</h4>
          <ul className="space-y-2">{model.excluded.map((evaluation) => <SourceEvaluationCard key={evaluation.sourceId} evaluation={evaluation} />)}</ul>
        </section>
      ) : null}
    </section>
  );
}

function SourceResolutionForm({ api }: { api: DeclarativeConnectorsApi }) {
  const [form, setForm] = useState<SourceResolutionFormState>(DEFAULT_SOURCE_RESOLUTION_FORM);
  const [errors, setErrors] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const [selection, setSelection] = useState<{ query: DeclarativeSourceResolveQuery; sources: Map<string, string> } | null>(null);
  const [receipt, setReceipt] = useState<Awaited<ReturnType<typeof triggerBackfill>> | null>(null);
  const [running, setRunning] = useState(false);
  const [result, setResult] = useState<SourceResolutionModel | null>(null);
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);

  function update<K extends keyof SourceResolutionFormState>(key: K, value: SourceResolutionFormState[K]) {
    // Any change invalidates the shown decision so it can never describe a different request.
    active.current?.abort();
    setBusy(false);
    setResult(null);
    setSelection(null);
    setReceipt(null);
    setFailure(null);
    setForm((current) => ({
      ...current, [key]: value,
      ...(key === "use" && (value === "valuation" || value === "redistribution") && current.completeness === "allowPartial"
        ? { completeness: undefined } : {})
    }));
  }

  async function acquire(source: string) {
    const revision = selection?.sources.get(source);
    if (!selection || !revision || running) return;
    const { symbol, from, to, use, currency, market, priceBasis, completeness } = selection.query;
    if (!/^[A-Za-z0-9.-]{1,20}$/.test(symbol) || symbol === "." || symbol === "..") {
      setFailure("For backfill, use a symbol of up to 20 letters, digits, periods or hyphens. Resolve the corrected symbol again.");
      return;
    }
    if ((from && from < "1970-01-01") || (to && to > new Date(Date.now() + 86400000).toISOString().slice(0, 10))) {
      setFailure("Choose a start date in 1970 or later and an end date no later than tomorrow, then resolve again.");
      return;
    }
    setRunning(true);
    setFailure(null);
    setReceipt(null);
    try {
      const response = await triggerBackfill({
        provider: source, symbols: [symbol], from: from ?? null, to: to ?? null,
        sourcePolicy: { use, currency, market, priceBasis, completeness, pinnedSources: [`${source}@${revision}`] }
      });
      setReceipt(response);
    } catch {
      setFailure("Backfill unavailable. Check provider access and backfill permission, then resolve sources again.");
    } finally {
      setRunning(false);
    }
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    const built = buildSourceResolutionQuery(form);
    if (built.kind === "invalid") {
      setErrors(built.errors);
      return;
    }
    setErrors([]);
    active.current?.abort();
    const controller = new AbortController();
    active.current = controller;
    setBusy(true);
    setResult(null);
    setSelection(null);
    setReceipt(null);
    setFailure(null);
    const query: DeclarativeSourceResolveQuery = built.query;
    try {
      const response = await api.resolve(query, { signal: controller.signal });
      if (!controller.signal.aborted) {
        setResult(buildSourceResolutionModel(response, query));
        if (response.decision.status === "resolved" && response.decision.eligibleInOrder.length) {
          const revisions = new Map(response.decision.evaluations
            .filter(row => row.eligible && row.kind === "declarative")
            .map(row => [row.sourceId, row.instanceRevision]));
          const sources = new Map<string, string>();
          for (const id of response.decision.eligibleInOrder) {
            const revision = revisions.get(id);
            if (revision && /^sha256:[a-f0-9]{64}$/i.test(revision)) sources.set(id, revision);
          }
          if (sources.size) setSelection({ query, sources });
          if (sources.size !== response.decision.eligibleInOrder.length) {
            setFailure("A source has no verifiable configuration revision. Resolve again before using it for backfill.");
          }
        }
      }
    } catch (cause) {
      if (!controller.signal.aborted) setFailure(cause instanceof Error ? cause.message : "Source resolution is unavailable.");
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  return (
    <section aria-labelledby="declarative-resolve-title" className="space-y-3">
      <h3 id="declarative-resolve-title" className="text-sm font-semibold">Explain source resolution</h3>
      <p className="text-xs text-muted-foreground">Mandatory constraints (state, entitlement for the use, price basis, currency, market, instrument identity, pinning) are checked before priority. Resolving sources does not contact a provider.</p>
      <form onSubmit={(event) => void submit(event)} noValidate>
        <fieldset className="space-y-3" disabled={running}>
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
            <label className="grid gap-1 text-sm">Symbol<Input aria-label="Resolution symbol" value={form.symbol} maxLength={64} required placeholder="e.g. AAPL" onChange={(event) => update("symbol", event.target.value)} /></label>
            <label className="grid gap-1 text-sm">From<Input aria-label="Resolution from date" type="date" value={form.from} onChange={(event) => update("from", event.target.value)} /></label>
            <label className="grid gap-1 text-sm">To<Input aria-label="Resolution to date" type="date" value={form.to} min={form.from || undefined} onChange={(event) => update("to", event.target.value)} /></label>
            <label className="grid gap-1 text-sm">Use<Select aria-label="Resolution use" value={form.use} onChange={(event) => update("use", event.target.value as HistoricalDataUseName)}>
              {HISTORICAL_DATA_USES.map((use) => <option key={use} value={use}>{DATA_USE_LABELS[use]}</option>)}
            </Select></label>
            <label className="grid gap-1 text-sm">Price basis<Select aria-label="Resolution price basis" value={form.priceBasis} onChange={(event) => update("priceBasis", event.target.value as HistoricalPriceBasisName | "")}>
              <option value="">Any declared basis</option>
              {HISTORICAL_PRICE_BASES.map((basis) => <option key={basis} value={basis}>{PRICE_BASIS_LABELS[basis]}</option>)}
            </Select></label>
            <label className="grid gap-1 text-sm">Acquisition evidence
              <Select aria-label="Acquisition evidence" value={form.completeness ?? ""}
                onChange={event => update("completeness", (event.target.value || undefined) as SourceResolutionFormState["completeness"])}>
                <option value="">Default · {form.use === "research" || form.use === "display" ? "partial allowed" : "complete required"}</option>
                <option value="allowPartial" disabled={form.use === "valuation" || form.use === "redistribution"}>Allow partial where permitted</option>
                <option value="complete">Require complete · unattested sources allowed</option>
                <option value="attested">Require complete and retained</option>
              </Select>
            </label>
            <label className="grid gap-1 text-sm">Currency<Input aria-label="Resolution currency" value={form.currency} maxLength={3} placeholder="Any, e.g. USD" onChange={(event) => update("currency", event.target.value)} /></label>
            <label className="grid gap-1 text-sm">Market<Input aria-label="Resolution market" value={form.market} placeholder="Any, e.g. US" onChange={(event) => update("market", event.target.value)} /></label>
            <label className="grid gap-1 text-sm">Pinned sources<Input aria-label="Resolution pinned sources" value={form.pinned} placeholder="Comma separated, in order" onChange={(event) => update("pinned", event.target.value)} /></label>
          </div>
          {errors.length > 0 ? (
            <div role="alert" className="text-sm text-danger">
              <ul className="list-disc pl-5">{errors.map((message) => <li key={message}>{message}</li>)}</ul>
            </div>
          ) : null}
          <Button type="submit" size="sm" disabled={busy}>{busy ? "Resolving…" : "Resolve sources"}</Button>
        </fieldset>
      </form>
      {failure ? <StatusBanner tone="danger" role="alert" title="Source resolution unavailable" detail={failure} /> : null}
      {busy ? <p role="status" className="text-sm text-muted-foreground">Evaluating declarative sources…</p> : null}
      {result ? <ResolutionResult model={result} /> : null}
      {selection ? (
        <section className="space-y-2" aria-label="Select historical data">
          <p className="text-sm">Run a daily backfill from one eligible source. This saves admitted bars only if the selected configuration still matches. No other source will be tried.</p>
          <div className="flex flex-wrap gap-2">
            {Array.from(selection.sources, ([source, revision]) => (
              <div key={source}>
                <Button type="button" size="sm" disabled={running} onClick={() => void acquire(source)}>
                  Backfill from {source}
                </Button>
                <details className="text-xs">
                  <summary>Configuration pin for {source}</summary>
                  <code className="break-all">{source}@{revision}</code>
                </details>
              </div>
            ))}
          </div>
          {running ? <p role="status">Acquiring daily bars…</p> : null}
          {receipt ? <>
            <p role="status">{receipt.success ? `${receipt.barsWritten} bars written` : "Request refused or failed. Review the evidence. If the source configuration changed, run “Resolve sources” again and review the new revision before retrying."}</p>
            {receipt.providerProvenance?.acquisitions?.length
              ? <ProviderProvenancePanel receipt={receipt.providerProvenance} />
              : <p>Acquisition evidence unavailable. Completeness cannot be verified.</p>}
          </> : null}
        </section>
      ) : null}
    </section>
  );
}

function DeclarativeResolutionBody({ api, canManageProviders }: { api: DeclarativeConnectorsApi; canManageProviders: boolean }) {
  const [catalog, setCatalog] = useState<DeclarativeCatalogModel | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const active = useRef<AbortController | null>(null);

  const load = useCallback(() => {
    active.current?.abort();
    const controller = new AbortController();
    active.current = controller;
    setLoading(true);
    setError(null);
    api.catalog({ signal: controller.signal })
      .then((response) => { if (!controller.signal.aborted) setCatalog(buildDeclarativeCatalogModel(response)); })
      .catch((cause: unknown) => {
        if (!controller.signal.aborted) setError(cause instanceof Error ? cause.message : "The declarative connector catalog could not be loaded.");
      })
      .finally(() => { if (!controller.signal.aborted) setLoading(false); });
  }, [api]);

  useEffect(() => {
    load();
    return () => active.current?.abort();
  }, [load]);
  useOnGlobalRefresh(() => { if (!loading) load(); });

  return (
    <div className="space-y-6">
      <section aria-labelledby="declarative-catalog-title" className="space-y-3">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h3 id="declarative-catalog-title" className="text-sm font-semibold">Connector catalog</h3>
          <Button type="button" size="sm" variant="outline" disabled={loading} onClick={load} aria-label="Reload declarative connector catalog">Reload</Button>
        </div>
        {error ? <StatusBanner tone="danger" role="alert" title="Declarative connector catalog unavailable" detail={error} /> : null}
        {loading && !catalog ? <p role="status" className="text-sm text-muted-foreground">Loading declarative connector catalog…</p> : null}
        {catalog ? <CatalogSection model={catalog} /> : null}
        {catalog && canManageProviders ? <DailyBarBuilder /> : null}
      </section>
      <SourceResolutionForm api={api} />
    </div>
  );
}

/**
 * Read-only explanation of which declarative provider instances may serve a historical daily-bar
 * request and why the others are excluded. Lazy: nothing is requested until the operator opens it.
 */
export function DeclarativeSourceResolutionRegion({ api = declarativeConnectorsApi, canManageProviders = false }: { api?: DeclarativeConnectorsApi; canManageProviders?: boolean }) {
  const [open, setOpen] = useState(false);
  return (
    <section className="workspace-region" aria-labelledby="declarative-resolution-title">
      <Card>
        <CardHeader>
          <CardTitle id="declarative-resolution-title">Declarative source resolution</CardTitle>
          <CardDescription>See which declarative provider instances may serve a historical daily-bar request, in order, and why the others are excluded. Read only.</CardDescription>
        </CardHeader>
        <CardContent>
          <details open={open} onToggle={(event) => setOpen(event.currentTarget.open)}>
            <summary className="cursor-pointer text-sm font-semibold focus-visible:outline focus-visible:outline-2">Review declarative connectors and source resolution</summary>
            {open ? <div className="mt-4"><DeclarativeResolutionBody api={api} canManageProviders={canManageProviders} /></div> : null}
          </details>
        </CardContent>
      </Card>
    </section>
  );
}
