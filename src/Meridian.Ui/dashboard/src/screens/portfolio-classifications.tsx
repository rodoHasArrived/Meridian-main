import { useCallback, useEffect, useMemo, useState, type FormEvent } from "react";
import { Tags } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import {
  analyticalClassificationRefusal,
  archiveAnalyticalClassification,
  createAnalyticalClassification,
  getAnalyticalClassificationCatalog,
  getClassifiedExposure,
  previewAnalyticalClassificationChange,
  restoreAnalyticalClassification,
  updateAnalyticalClassification
} from "@/lib/api/analytical-classifications.api";
import { formatNumber, formatRatioAsPercent } from "@/lib/format";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import {
  EMPTY_CLASSIFICATION_FORM,
  formFromRevision,
  parseClassificationForm,
  type ClassificationForm
} from "@/screens/portfolio-classifications.form";
import type {
  AnalyticalClassificationCatalog,
  AnalyticalClassificationScheme,
  ClassificationChangePreview,
  ClassifiedExposureBucket,
  ClassifiedExposureReport
} from "@/types/analytical-classifications";

export const PORTFOLIO_CLASSIFICATIONS_SECTION_ID = "portfolio-classifications";

type EditorMode = { kind: "create" } | { kind: "revise"; scheme: AnalyticalClassificationScheme } | null;

type Load<T> = { status: "idle" } | { status: "loading" } | { status: "ready"; value: T } | { status: "error"; message: string };

function describeFailure(error: unknown, fallback: string): string {
  const refusal = analyticalClassificationRefusal(error);
  if (refusal.code === "stale_revision")
    return "Someone saved a newer revision first. The panel now shows it; review it and apply your change again.";
  if (refusal.code === "not_permitted")
    return "Shared classifications need config authority. Save it as a personal classification instead.";
  if (refusal.code === "unsupported_schema")
    return "Classifications on this host were saved by a newer Meridian version and are left untouched.";
  return error instanceof Error && error.message ? error.message : fallback;
}

function changedAt(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : date.toISOString().slice(0, 16).replace("T", " ") + " UTC";
}

const amount = (value: number) => formatNumber(value, { maximumFractionDigits: 0 });

const exposureColumns: DenseDataTableColumn<ClassifiedExposureBucket>[] = [
  {
    id: "bucket",
    label: "Bucket",
    rowHeader: true,
    render: bucket => bucket.isUnclassified
      ? <span className="italic text-muted-foreground">{bucket.bucket}</span>
      : <span className="font-medium">{bucket.bucket}</span>
  },
  { id: "symbols", label: "Symbols", render: bucket => bucket.symbols.length > 0 ? bucket.symbols.join(", ") : "None held" },
  { id: "long", label: "Long", numeric: true, sortValue: bucket => bucket.longExposure, render: bucket => amount(bucket.longExposure) },
  { id: "short", label: "Short", numeric: true, sortValue: bucket => bucket.shortExposure, render: bucket => amount(bucket.shortExposure) },
  { id: "gross", label: "Gross", numeric: true, sortValue: bucket => bucket.grossExposure, render: bucket => amount(bucket.grossExposure) },
  { id: "net", label: "Net", numeric: true, sortValue: bucket => bucket.netExposure, render: bucket => amount(bucket.netExposure) },
  {
    id: "share",
    label: "Share of gross",
    numeric: true,
    sortValue: bucket => bucket.shareOfGross,
    render: bucket => formatRatioAsPercent(bucket.shareOfGross, { maximumFractionDigits: 1 })
  }
];

/**
 * Lets an operator group the cross-strategy exposure they can read into their own sleeves, themes or
 * issuer groups, save and revise that grouping, preview a change against current positions, and
 * restore an earlier revision. Values and account scope stay server-owned; a grouping only partitions.
 */
export function PortfolioClassificationsPanel() {
  const [catalog, setCatalog] = useState<Load<AnalyticalClassificationCatalog>>({ status: "loading" });
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [exposure, setExposure] = useState<Load<ClassifiedExposureReport>>({ status: "idle" });
  const [mode, setMode] = useState<EditorMode>(null);
  const [form, setForm] = useState<ClassificationForm>(EMPTY_CLASSIFICATION_FORM);
  const [preview, setPreview] = useState<ClassificationChangePreview | null>(null);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState("");
  const [error, setError] = useState("");
  const [problems, setProblems] = useState<string[]>([]);

  const loadCatalog = useCallback((signal?: AbortSignal) => getAnalyticalClassificationCatalog({ signal })
    .then(value => {
      if (signal?.aborted) return;
      setCatalog({ status: "ready", value });
      setSelectedId(current => current && value.schemes.some(scheme => scheme.schemeId === current)
        ? current
        : value.schemes[0]?.schemeId ?? null);
    })
    .catch(cause => {
      if (!signal?.aborted) setCatalog({ status: "error", message: describeFailure(cause, "Classifications could not be loaded.") });
    }), []);

  const loadExposure = useCallback((schemeId: string, signal?: AbortSignal) => {
    setExposure({ status: "loading" });
    return getClassifiedExposure(schemeId, { signal })
      .then(value => { if (!signal?.aborted) setExposure({ status: "ready", value }); })
      .catch(cause => {
        if (!signal?.aborted) setExposure({ status: "error", message: describeFailure(cause, "Grouped exposure could not be loaded.") });
      });
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    void loadCatalog(controller.signal);
    return () => controller.abort();
  }, [loadCatalog]);

  const schemes = useMemo(() => (catalog.status === "ready" ? catalog.value.schemes : []), [catalog]);
  const selected = useMemo(() => schemes.find(scheme => scheme.schemeId === selectedId) ?? null, [schemes, selectedId]);
  const selectedRevision = selected?.current.revision;

  useEffect(() => {
    if (!selectedId) {
      setExposure({ status: "idle" });
      return;
    }
    const controller = new AbortController();
    void loadExposure(selectedId, controller.signal);
    return () => controller.abort();
  }, [selectedId, selectedRevision, loadExposure]);

  useOnGlobalRefresh(() => { void loadCatalog(); });

  function resetFeedback() {
    setMessage("");
    setError("");
    setProblems([]);
    setPreview(null);
  }

  function closeEditor() {
    setMode(null);
    setPreview(null);
    setProblems([]);
  }

  async function run(task: () => Promise<string>) {
    setBusy(true);
    setError("");
    setMessage("");
    try {
      setMessage(await task());
      closeEditor();
    } catch (cause) {
      const refusal = analyticalClassificationRefusal(cause);
      setProblems(refusal.problems);
      setError(describeFailure(cause, "The classification change was not saved."));
      if (refusal.code === "stale_revision") closeEditor();
    } finally {
      setBusy(false);
      await loadCatalog();
    }
  }

  function parsed() {
    const unclassified = catalog.status === "ready" ? catalog.value.unclassifiedBucket : undefined;
    const result = parseClassificationForm(form, unclassified);
    if (result.ok === false) {
      setProblems(result.problems);
      return null;
    }
    setProblems([]);
    return result.value;
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const value = parsed();
    if (!value || !mode) return;
    if (mode.kind === "create") {
      void run(async () => {
        const created = await createAnalyticalClassification({ ...value, scope: form.scope });
        setSelectedId(created.schemeId);
        return `Saved ${created.current.name}. Exposure below is grouped by it.`;
      });
    } else {
      void run(async () => {
        const updated = await updateAnalyticalClassification(mode.scheme.schemeId,
          { ...value, expectedRevision: mode.scheme.current.revision });
        return `Saved ${updated.current.name} revision ${updated.current.revision}. Earlier revisions are kept.`;
      });
    }
  }

  function requestPreview() {
    if (mode?.kind !== "revise") return;
    const value = parsed();
    if (!value) return;
    setBusy(true);
    setError("");
    previewAnalyticalClassificationChange(mode.scheme.schemeId, { ...value, expectedRevision: mode.scheme.current.revision })
      .then(setPreview)
      .catch(cause => {
        setProblems(analyticalClassificationRefusal(cause).problems);
        setError(describeFailure(cause, "The preview could not be prepared."));
      })
      .finally(() => setBusy(false));
  }

  function restore(scheme: AnalyticalClassificationScheme, fromRevision: number) {
    resetFeedback();
    void run(async () => {
      const restored = await restoreAnalyticalClassification(scheme.schemeId,
        { expectedRevision: scheme.current.revision, fromRevision });
      return `Restored revision ${fromRevision} as revision ${restored.current.revision}.`;
    });
  }

  function archive(scheme: AnalyticalClassificationScheme) {
    resetFeedback();
    void run(async () => {
      await archiveAnalyticalClassification(scheme.schemeId, { expectedRevision: scheme.current.revision });
      setSelectedId(null);
      return `Archived ${scheme.current.name}. Its revisions are kept.`;
    });
  }

  return (
    <Card id={PORTFOLIO_CLASSIFICATIONS_SECTION_ID} className="panel-surface scroll-mt-6">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle className="flex items-center gap-2 text-base">
              <Tags className="h-4 w-4 text-primary" aria-hidden="true" />
              Exposure by your classifications
            </CardTitle>
            <CardDescription>
              Group the exposure you can read into your own sleeves, themes or issuer groups. Groupings never change
              accounting, valuation, risk limits or restrictions.
            </CardDescription>
          </div>
          <Button type="button" variant="outline" size="sm" disabled={busy || mode !== null || catalog.status !== "ready"}
            onClick={() => { resetFeedback(); setForm(EMPTY_CLASSIFICATION_FORM); setMode({ kind: "create" }); }}>
            New classification
          </Button>
        </div>
      </CardHeader>
      <CardContent className="space-y-4">
        {catalog.status === "loading" ? <p role="status" className="text-sm text-muted-foreground">Loading classifications…</p> : null}
        {catalog.status === "error" ? <p role="alert" className="text-sm text-destructive">{catalog.message}</p> : null}
        {catalog.status === "ready" && schemes.length === 0 && mode === null ? (
          <p className="text-sm text-muted-foreground">
            No classifications yet. Create one to see exposure by sleeve, theme or any grouping you choose.
          </p>
        ) : null}

        {schemes.length > 0 ? (
          <label className="grid max-w-md gap-1 text-sm">
            Classification
            <Select value={selectedId ?? ""} disabled={busy} onChange={event => { resetFeedback(); setSelectedId(event.target.value || null); }}>
              {schemes.map(scheme => (
                <option key={scheme.schemeId} value={scheme.schemeId}>
                  {scheme.current.name} ({scheme.scope === "shared" ? "shared" : "personal"})
                </option>
              ))}
            </Select>
          </label>
        ) : null}

        {message ? <p role="status" className="text-sm">{message}</p> : null}
        {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before saving" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}

        {mode ? (
          <ClassificationEditor
            mode={mode}
            form={form}
            onFormChange={next => { setForm(next); setPreview(null); }}
            busy={busy}
            onSubmit={submit}
            onPreview={requestPreview}
            onCancel={closeEditor}
            preview={preview}
          />
        ) : selected ? (
          <SelectedClassification
            scheme={selected}
            exposure={exposure}
            busy={busy}
            onEdit={() => { resetFeedback(); setForm(formFromRevision(selected.current, selected.scope === "shared" ? "shared" : "personal")); setMode({ kind: "revise", scheme: selected }); }}
            onRestore={revision => restore(selected, revision)}
            onArchive={() => archive(selected)}
          />
        ) : null}
      </CardContent>
    </Card>
  );
}

function SelectedClassification({ scheme, exposure, busy, onEdit, onRestore, onArchive }: {
  scheme: AnalyticalClassificationScheme;
  exposure: Load<ClassifiedExposureReport>;
  busy: boolean;
  onEdit: () => void;
  onRestore: (revision: number) => void;
  onArchive: () => void;
}) {
  const name = scheme.current.name;
  return (
    <section aria-label={`${name} exposure`} className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-1.5 text-sm">
          <span className="font-semibold">{name}, revision {scheme.current.revision}</span>
          <Badge variant="outline">{scheme.scope === "shared" ? "Shared" : "Personal"}</Badge>
          {scheme.current.description ? <span className="text-muted-foreground">{scheme.current.description}</span> : null}
        </div>
        {scheme.canEdit ? (
          <div className="flex flex-wrap gap-2">
            <Button type="button" size="sm" variant="secondary" disabled={busy} onClick={onEdit}>Edit classification</Button>
            <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={onArchive}>Archive</Button>
          </div>
        ) : (
          <p className="text-xs text-muted-foreground">Read only: shared classifications change with config authority.</p>
        )}
      </div>

      {scheme.compatibilityNotes.length > 0 ? (
        <ul aria-label="Compatibility notes" className="list-disc space-y-1 pl-5 text-xs text-warning">
          {scheme.compatibilityNotes.map(note => <li key={note}>{note}</li>)}
        </ul>
      ) : null}

      {exposure.status === "loading" ? <p role="status" className="text-sm text-muted-foreground">Grouping exposure…</p> : null}
      {exposure.status === "error" ? <p role="alert" className="text-sm text-destructive">{exposure.message}</p> : null}
      {exposure.status === "ready" ? <ExposureTable report={exposure.value} label={`Exposure grouped by ${name}`} /> : null}

      <div>
        <h4 className="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Revision history</h4>
        <ol aria-label={`${name} revision history`} className="mt-1 space-y-1 text-xs">
          {scheme.history.map(revision => (
            <li key={revision.revision} className="flex flex-wrap items-center gap-2">
              <span>
                Revision {revision.revision} ({revision.change.toLowerCase()}
                {revision.restoredFromRevision ? ` from revision ${revision.restoredFromRevision}` : ""}):{" "}
                {changedAt(revision.changedAtUtc)} by {revision.changedBy}. {revision.buckets.length} buckets,{" "}
                {revision.assignments.length} symbols.
              </span>
              {scheme.canEdit && revision.revision !== scheme.current.revision ? (
                <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={() => onRestore(revision.revision)}>
                  Restore revision {revision.revision}
                </Button>
              ) : null}
            </li>
          ))}
        </ol>
      </div>
    </section>
  );
}

function ExposureTable({ report, label }: { report: ClassifiedExposureReport; label: string }) {
  return (
    <div className="space-y-2">
      <DenseDataTable
        ariaLabel={label}
        caption={null}
        columns={exposureColumns}
        rows={report.buckets}
        getRowId={bucket => bucket.bucket}
        getRowAriaLabel={bucket => bucket.bucket}
        emptyText="No exposure."
        footerLabel="Total exposure"
        footerCells={{
          bucket: "Total",
          long: amount(report.buckets.reduce((sum, bucket) => sum + bucket.longExposure, 0)),
          short: amount(report.buckets.reduce((sum, bucket) => sum + bucket.shortExposure, 0)),
          gross: amount(report.grossExposure),
          net: amount(report.netExposure)
        }}
        maxVisibleRows={null}
        tableClassName="min-w-[44rem]"
      />
      <p className="text-xs text-muted-foreground">
        Gross {amount(report.grossExposure)}, net {amount(report.netExposure)} at cost basis, grouped by revision{" "}
        {report.schemeRevision}. {report.basis}
      </p>
      {report.assignedSymbolsNotHeld.length > 0 ? (
        <p className="text-xs text-muted-foreground">
          Assigned but with no exposure you can read: {report.assignedSymbolsNotHeld.join(", ")}.
        </p>
      ) : null}
    </div>
  );
}

function ClassificationEditor({ mode, form, onFormChange, busy, onSubmit, onPreview, onCancel, preview }: {
  mode: NonNullable<EditorMode>;
  form: ClassificationForm;
  onFormChange: (form: ClassificationForm) => void;
  busy: boolean;
  onSubmit: (event: FormEvent<HTMLFormElement>) => void;
  onPreview: () => void;
  onCancel: () => void;
  preview: ClassificationChangePreview | null;
}) {
  const title = mode.kind === "create" ? "New classification" : `Edit ${mode.scheme.current.name}`;
  const set = (key: keyof ClassificationForm) => (event: { target: { value: string } }) =>
    onFormChange({ ...form, [key]: event.target.value });
  return (
    <form aria-label={title} onSubmit={onSubmit} className="space-y-3 rounded-md border border-border/70 p-3">
      <h3 className="text-sm font-semibold">{title}</h3>
      <div className="grid gap-3 sm:grid-cols-2">
        <label className="grid gap-1 text-sm">Name<Input value={form.name} onChange={set("name")} disabled={busy} /></label>
        {mode.kind === "create" ? (
          <label className="grid gap-1 text-sm">
            Who can see it
            <Select value={form.scope} onChange={set("scope")} disabled={busy}>
              <option value="personal">Only me</option>
              <option value="shared">Everyone who reads trades (needs config authority)</option>
            </Select>
          </label>
        ) : null}
        <label className="grid gap-1 text-sm sm:col-span-2">
          Description (optional)<Input value={form.description} onChange={set("description")} disabled={busy} />
        </label>
        <label className="grid gap-1 text-sm">
          Buckets, one per line
          <TextArea rows={6} value={form.bucketsText} onChange={set("bucketsText")} disabled={busy} placeholder={"Core\nSatellite\nHedge"} />
        </label>
        <label className="grid gap-1 text-sm">
          Symbols, one SYMBOL = Bucket per line
          <TextArea rows={6} value={form.assignmentsText} onChange={set("assignmentsText")} disabled={busy} placeholder={"AAPL = Core\nSPY = Hedge"} />
        </label>
      </div>
      <p className="text-xs text-muted-foreground">Held symbols you do not assign are shown as Unclassified.</p>
      <div className="flex flex-wrap gap-2">
        <Button type="submit" disabled={busy}>{mode.kind === "create" ? "Create classification" : "Save new revision"}</Button>
        {mode.kind === "revise" ? (
          <Button type="button" variant="outline" disabled={busy} onClick={onPreview}>Preview change</Button>
        ) : null}
        <Button type="button" variant="ghost" disabled={busy} onClick={onCancel}>Cancel</Button>
      </div>
      {preview ? <ChangePreview preview={preview} /> : null}
    </form>
  );
}

function ChangePreview({ preview }: { preview: ClassificationChangePreview }) {
  return (
    <section aria-label="Change preview" className="space-y-2 rounded-md border border-border/70 p-3 text-sm">
      <h4 className="font-semibold">Preview against current positions (not saved)</h4>
      {preview.revisionConflict ? (
        <p role="alert" className="text-destructive">
          This classification is now at revision {preview.currentRevision}; saving this edit will be refused. Cancel and reload.
        </p>
      ) : null}
      {preview.heldSymbolMoves.length === 0 ? (
        <p>No held symbol changes bucket.</p>
      ) : (
        <ul aria-label="Held symbols that change bucket" className="list-disc space-y-1 pl-5">
          {preview.heldSymbolMoves.map(move => (
            <li key={move.symbol}>{move.symbol}: {move.fromBucket} to {move.toBucket} ({amount(move.grossExposure)} gross)</li>
          ))}
        </ul>
      )}
      <ExposureTable report={preview.after} label="Exposure after this change" />
      <ul aria-label="What this preview cannot show" className="list-disc space-y-1 pl-5 text-xs text-muted-foreground">
        {preview.unresolved.map(note => <li key={note}>{note}</li>)}
      </ul>
    </section>
  );
}
