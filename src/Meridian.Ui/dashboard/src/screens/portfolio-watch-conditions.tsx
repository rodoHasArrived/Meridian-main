import { useCallback, useEffect, useMemo, useState, type FormEvent } from "react";
import { BellRing } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import {
  archivePortfolioWatchCondition,
  createPortfolioWatchCondition,
  evaluatePortfolioWatchConditions,
  getPortfolioWatchConditions,
  portfolioWatchRefusal,
  previewPortfolioWatchCondition,
  restorePortfolioWatchCondition,
  revisePortfolioWatchCondition
} from "@/lib/api/portfolio-watch-conditions.api";
import { formatNumber } from "@/lib/format";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import {
  EMPTY_WATCH_CONDITION_FORM,
  formFromRevision,
  parseWatchConditionForm,
  unitLabel,
  type WatchConditionForm
} from "@/screens/portfolio-watch-conditions.form";
import type {
  PortfolioWatchCondition,
  PortfolioWatchConditionCatalog,
  PortfolioWatchConditionPreview,
  PortfolioWatchEvaluation,
  PortfolioWatchEvaluationRun,
  PortfolioWatchMetricDescriptor
} from "@/types/portfolio-watch-conditions";

export const PORTFOLIO_WATCH_CONDITIONS_SECTION_ID = "portfolio-watch-conditions";

type EditorMode = { kind: "create" } | { kind: "revise"; condition: PortfolioWatchCondition } | null;

type Load<T> = { status: "loading" } | { status: "ready"; value: T } | { status: "error"; message: string };

function describeFailure(error: unknown, fallback: string): string {
  const refusal = portfolioWatchRefusal(error);
  if (refusal.code === "stale_revision")
    return "Someone saved a newer revision first. The panel now shows it; review it and apply your change again.";
  if (refusal.code === "not_permitted")
    return "Shared watch conditions need config authority. Save it as a personal condition instead.";
  if (refusal.code === "action_not_permitted")
    return "A watch condition can only flag the portfolio for investigation. Orders and risk limits stay with the governed risk controls.";
  if (refusal.code === "unsupported_schema")
    return "Watch conditions on this host were saved by a newer Meridian version and are left untouched.";
  return error instanceof Error && error.message ? error.message : fallback;
}

function changedAt(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : date.toISOString().slice(0, 16).replace("T", " ") + " UTC";
}

function formatValue(value: number | null, unit: string): string {
  if (value === null) return "Not measured";
  if (unit === "percent") return `${formatNumber(value, { maximumFractionDigits: 2 })}%`;
  if (unit === "count") return formatNumber(value, { maximumFractionDigits: 0 });
  return formatNumber(value, { maximumFractionDigits: 2 });
}

function describeDefinition(condition: PortfolioWatchCondition, metrics: PortfolioWatchMetricDescriptor[]): string {
  const definition = condition.current.definition;
  const metric = metrics.find(candidate => candidate.metric === definition.metric);
  const label = metric?.label ?? definition.metric;
  const subject = definition.symbol ? `${label} of ${definition.symbol}` : label;
  return `${subject} ${definition.comparator} ${formatValue(definition.threshold, metric?.unit ?? "money")}`;
}

function StateBadge({ evaluation }: { evaluation: PortfolioWatchEvaluation | null }) {
  if (!evaluation) return <Badge variant="outline">Not checked</Badge>;
  if (evaluation.state === "flagged") return <Badge variant="danger">Flagged</Badge>;
  if (evaluation.state === "clear") return <Badge variant="success">Clear</Badge>;
  return <Badge variant="warning">Not measurable</Badge>;
}

/**
 * Lets an operator save their own checks over the exposure they can read (gross or net exposure,
 * a holding's share of gross, unrealised loss, open positions), check them on demand, and see which
 * are flagged and which changed since their last check. A condition only flags for investigation.
 */
export function PortfolioWatchConditionsPanel() {
  const [catalog, setCatalog] = useState<Load<PortfolioWatchConditionCatalog>>({ status: "loading" });
  const [lastRun, setLastRun] = useState<PortfolioWatchEvaluationRun | null>(null);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [mode, setMode] = useState<EditorMode>(null);
  const [form, setForm] = useState<WatchConditionForm>(EMPTY_WATCH_CONDITION_FORM);
  const [preview, setPreview] = useState<PortfolioWatchConditionPreview | null>(null);
  const [actionReason, setActionReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState("");
  const [error, setError] = useState("");
  const [problems, setProblems] = useState<string[]>([]);

  const loadCatalog = useCallback((signal?: AbortSignal) => getPortfolioWatchConditions({ signal })
    .then(value => {
      if (signal?.aborted) return;
      setCatalog({ status: "ready", value });
      setSelectedId(current => current && value.conditions.some(condition => condition.conditionId === current) ? current : null);
    })
    .catch(cause => {
      if (!signal?.aborted) setCatalog({ status: "error", message: describeFailure(cause, "Watch conditions could not be loaded.") });
    }), []);

  useEffect(() => {
    const controller = new AbortController();
    void loadCatalog(controller.signal);
    return () => controller.abort();
  }, [loadCatalog]);

  useOnGlobalRefresh(() => { void loadCatalog(); });

  const metrics = useMemo(() => (catalog.status === "ready" ? catalog.value.metrics : []), [catalog]);
  const conditions = useMemo(() => (catalog.status === "ready" ? catalog.value.conditions : []), [catalog]);
  const selected = conditions.find(condition => condition.conditionId === selectedId) ?? null;
  const flaggedCount = conditions.filter(condition => condition.lastEvaluation?.state === "flagged").length;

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

  async function run(task: () => Promise<string>, keepEditorOnFailure = true) {
    setBusy(true);
    setError("");
    setMessage("");
    try {
      setMessage(await task());
      closeEditor();
      setActionReason("");
    } catch (cause) {
      const refusal = portfolioWatchRefusal(cause);
      setProblems(refusal.problems);
      setError(describeFailure(cause, "The watch condition change was not saved."));
      if (refusal.code === "stale_revision" || !keepEditorOnFailure) closeEditor();
    } finally {
      setBusy(false);
      await loadCatalog();
    }
  }

  function checkNow() {
    resetFeedback();
    setBusy(true);
    evaluatePortfolioWatchConditions()
      .then(result => {
        setLastRun(result);
        const flagged = result.results.filter(item => item.state === "flagged").length;
        const changed = result.results.filter(item => item.changed).length;
        setMessage(`Checked ${result.results.length} condition${result.results.length === 1 ? "" : "s"}: `
          + `${flagged} flagged, ${changed} changed since your last check.`);
      })
      .catch(cause => setError(describeFailure(cause, "The watch conditions could not be checked.")))
      .finally(() => {
        setBusy(false);
        void loadCatalog();
      });
  }

  function parsed(requireReason: boolean) {
    const result = parseWatchConditionForm(form, metrics, { requireReason });
    if (result.ok === false) {
      setProblems(result.problems);
      return null;
    }
    setProblems([]);
    return result;
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const value = parsed(true);
    if (!value || !mode) return;
    if (mode.kind === "create") {
      void run(async () => {
        const created = await createPortfolioWatchCondition({ visibility: form.visibility, definition: value.definition, reason: value.reason });
        setSelectedId(created.conditionId);
        return `Saved ${created.current.definition.name}. Use Check now to measure it.`;
      });
    } else {
      void run(async () => {
        const revised = await revisePortfolioWatchCondition(mode.condition.conditionId,
          { expectedRevision: mode.condition.current.revision, definition: value.definition, reason: value.reason });
        return `Saved ${revised.current.definition.name} revision ${revised.current.revision}. Earlier revisions and checks are kept.`;
      });
    }
  }

  function requestPreview() {
    const value = parsed(false);
    if (!value) return;
    setBusy(true);
    setError("");
    previewPortfolioWatchCondition({ definition: value.definition })
      .then(setPreview)
      .catch(cause => {
        setProblems(portfolioWatchRefusal(cause).problems);
        setError(describeFailure(cause, "The preview could not be prepared."));
      })
      .finally(() => setBusy(false));
  }

  function requireActionReason(): string | null {
    const reason = actionReason.trim();
    if (!reason) {
      setProblems(["Say why before restoring or archiving."]);
      return null;
    }
    return reason;
  }

  function restore(condition: PortfolioWatchCondition, revision: number) {
    resetFeedback();
    const reason = requireActionReason();
    if (!reason) return;
    void run(async () => {
      const restored = await restorePortfolioWatchCondition(condition.conditionId,
        { expectedRevision: condition.current.revision, revision, reason });
      return `Restored revision ${revision} as revision ${restored.current.revision}. Nothing was checked; use Check now.`;
    }, false);
  }

  function archive(condition: PortfolioWatchCondition) {
    resetFeedback();
    const reason = requireActionReason();
    if (!reason) return;
    void run(async () => {
      await archivePortfolioWatchCondition(condition.conditionId, { expectedRevision: condition.current.revision, reason });
      setSelectedId(null);
      return `Archived ${condition.current.definition.name}. Its revisions and checks are kept.`;
    }, false);
  }

  return (
    <Card id={PORTFOLIO_WATCH_CONDITIONS_SECTION_ID} className="panel-surface scroll-mt-6">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle className="flex items-center gap-2 text-base">
              <BellRing className="h-4 w-4 text-primary" aria-hidden="true" />
              Your watch conditions
              {flaggedCount > 0 ? <Badge variant="danger">{flaggedCount} flagged</Badge> : null}
            </CardTitle>
            <CardDescription>
              Save checks on the exposure you can read and flag the portfolio for investigation when one is breached.
              Conditions never block or size orders and never change risk limits.
            </CardDescription>
          </div>
          <div className="flex flex-wrap gap-2">
            <Button type="button" size="sm" disabled={busy || conditions.length === 0}
              disabledReason={conditions.length === 0 ? "Save a watch condition before checking." : busy ? "Wait for the current change to finish." : null}
              onClick={checkNow}>Check now</Button>
            <Button type="button" variant="outline" size="sm" disabled={busy || mode !== null || catalog.status !== "ready"}
              onClick={() => { resetFeedback(); setForm({ ...EMPTY_WATCH_CONDITION_FORM, metric: metrics[0]?.metric ?? "" }); setMode({ kind: "create" }); }}>
              New condition
            </Button>
          </div>
        </div>
      </CardHeader>
      <CardContent className="space-y-4">
        {catalog.status === "loading" ? <p role="status" className="text-sm text-muted-foreground">Loading watch conditions…</p> : null}
        {catalog.status === "error" ? <p role="alert" className="text-sm text-destructive">{catalog.message}</p> : null}
        {catalog.status === "ready" && conditions.length === 0 && mode === null ? (
          <p className="text-sm text-muted-foreground">
            No watch conditions yet. Create one to be flagged when, for example, a single holding passes 25% of gross exposure.
          </p>
        ) : null}
        {catalog.status === "ready" && catalog.value.compatibilityNotes.length > 0 ? (
          <ul aria-label="Store compatibility notes" className="list-disc space-y-1 pl-5 text-xs text-warning">
            {catalog.value.compatibilityNotes.map(note => <li key={note}>{note}</li>)}
          </ul>
        ) : null}

        {message ? <p role="status" className="text-sm">{message}</p> : null}
        {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before saving" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}

        {conditions.length > 0 ? (
          <ul aria-label="Watch conditions" className="divide-y rounded-md border text-sm">
            {conditions.map(condition => {
              const evaluation = condition.lastEvaluation;
              return (
                <li key={condition.conditionId} className="flex flex-wrap items-center justify-between gap-2 p-2">
                  <div className="min-w-0 space-y-0.5">
                    <div className="flex flex-wrap items-center gap-1.5">
                      <span className="font-medium">{condition.current.definition.name}</span>
                      <StateBadge evaluation={evaluation} />
                      {evaluation?.changed ? <Badge variant="warning">Changed</Badge> : null}
                      <Badge variant="outline">{condition.visibility === "shared" ? "Shared" : "Personal"}</Badge>
                    </div>
                    <p className="text-xs text-muted-foreground">
                      {describeDefinition(condition, metrics)}
                      {evaluation ? `. Last checked ${changedAt(evaluation.evaluatedAtUtc)}: ${evaluation.explanation}` : ""}
                    </p>
                  </div>
                  <Button type="button" size="sm" variant="ghost" disabled={busy}
                    aria-pressed={selectedId === condition.conditionId}
                    onClick={() => { resetFeedback(); setSelectedId(current => current === condition.conditionId ? null : condition.conditionId); }}>
                    {selectedId === condition.conditionId ? "Hide details" : "Details"}
                  </Button>
                </li>
              );
            })}
          </ul>
        ) : null}

        {lastRun ? (
          <p className="text-xs text-muted-foreground">
            Checked as of {changedAt(lastRun.asOf)}. {lastRun.limitations.join(" ")}
          </p>
        ) : null}

        {mode ? (
          <WatchConditionEditor
            mode={mode}
            form={form}
            metrics={metrics}
            onFormChange={next => { setForm(next); setPreview(null); }}
            busy={busy}
            onSubmit={submit}
            onPreview={requestPreview}
            onCancel={closeEditor}
            preview={preview}
          />
        ) : selected ? (
          <SelectedCondition
            condition={selected}
            metrics={metrics}
            busy={busy}
            reason={actionReason}
            onReasonChange={setActionReason}
            onEdit={() => { resetFeedback(); setForm(formFromRevision(selected.current, selected.visibility)); setMode({ kind: "revise", condition: selected }); }}
            onRestore={revision => restore(selected, revision)}
            onArchive={() => archive(selected)}
          />
        ) : null}
      </CardContent>
    </Card>
  );
}

function SelectedCondition({ condition, metrics, busy, reason, onReasonChange, onEdit, onRestore, onArchive }: {
  condition: PortfolioWatchCondition;
  metrics: PortfolioWatchMetricDescriptor[];
  busy: boolean;
  reason: string;
  onReasonChange: (value: string) => void;
  onEdit: () => void;
  onRestore: (revision: number) => void;
  onArchive: () => void;
}) {
  const name = condition.current.definition.name;
  return (
    <section aria-label={`${name} details`} className="space-y-3 rounded-md border p-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span className="text-sm font-semibold">{name}, revision {condition.current.revision}</span>
        <Button type="button" size="sm" variant="secondary" disabled={busy} onClick={onEdit}>Edit condition</Button>
      </div>
      <p className="text-xs text-muted-foreground">
        {describeDefinition(condition, metrics)}. Owner {condition.owner}.
        {condition.current.definition.note ? ` ${condition.current.definition.note}` : ""}
        {condition.visibility === "shared" ? " Shared conditions change only with config authority." : ""}
      </p>
      {condition.compatibilityNotes.length > 0 ? (
        <ul aria-label="Compatibility notes" className="list-disc space-y-1 pl-5 text-xs text-warning">
          {condition.compatibilityNotes.map(note => <li key={note}>{note}</li>)}
        </ul>
      ) : null}

      <div>
        <h4 className="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Revision history</h4>
        <ol aria-label={`${name} revision history`} className="mt-1 space-y-1 text-xs">
          {condition.history.map(revision => (
            <li key={revision.revision} className="flex flex-wrap items-center gap-2">
              <span>
                Revision {revision.revision}
                {revision.restoredFromRevision ? ` (restored from revision ${revision.restoredFromRevision})` : ""}:{" "}
                {revision.definition.comparator} {revision.definition.threshold}, {changedAt(revision.changedAtUtc)} by {revision.changedBy}.{" "}
                {revision.reason}
              </span>
              {revision.revision !== condition.current.revision ? (
                <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={() => onRestore(revision.revision)}>
                  Restore revision {revision.revision}
                </Button>
              ) : null}
            </li>
          ))}
        </ol>
      </div>

      <div className="flex flex-wrap items-end gap-2">
        <label className="grid min-w-[16rem] flex-1 gap-1 text-xs">
          Reason for restoring or archiving
          <Input value={reason} disabled={busy} onChange={event => onReasonChange(event.target.value)} />
        </label>
        <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={onArchive}>Archive</Button>
      </div>
    </section>
  );
}

function WatchConditionEditor({ mode, form, metrics, onFormChange, busy, onSubmit, onPreview, onCancel, preview }: {
  mode: NonNullable<EditorMode>;
  form: WatchConditionForm;
  metrics: PortfolioWatchMetricDescriptor[];
  onFormChange: (form: WatchConditionForm) => void;
  busy: boolean;
  onSubmit: (event: FormEvent<HTMLFormElement>) => void;
  onPreview: () => void;
  onCancel: () => void;
  preview: PortfolioWatchConditionPreview | null;
}) {
  const title = mode.kind === "create" ? "New watch condition" : `Edit ${mode.condition.current.definition.name}`;
  const descriptor = metrics.find(metric => metric.metric === form.metric);
  const set = (key: keyof WatchConditionForm) => (event: { target: { value: string } }) =>
    onFormChange({ ...form, [key]: event.target.value });

  return (
    <form aria-label={title} onSubmit={onSubmit} className="space-y-3 rounded-md border p-3">
      <h4 className="text-sm font-semibold">{title}</h4>
      <div className="grid gap-3 md:grid-cols-2">
        <label className="grid gap-1 text-sm">
          Name
          <Input value={form.name} onChange={set("name")} disabled={busy} maxLength={80} />
        </label>
        {mode.kind === "create" ? (
          <label className="grid gap-1 text-sm">
            Who can see it
            <Select value={form.visibility} onChange={set("visibility")} disabled={busy}>
              <option value="personal">Only me</option>
              <option value="shared">Everyone who can read trades (needs config authority)</option>
            </Select>
          </label>
        ) : null}
        <label className="grid gap-1 text-sm">
          Watch
          <Select value={form.metric} onChange={set("metric")} disabled={busy}>
            {metrics.map(metric => <option key={metric.metric} value={metric.metric}>{metric.label}</option>)}
          </Select>
        </label>
        <label className="grid gap-1 text-sm">
          Flag when the value is
          <Select value={form.comparator} onChange={set("comparator")} disabled={busy}>
            <option value="above">Above the threshold</option>
            <option value="below">Below the threshold</option>
          </Select>
        </label>
        <label className="grid gap-1 text-sm">
          Threshold{descriptor ? ` (${unitLabel(descriptor.unit)})` : ""}
          <Input value={form.threshold} onChange={set("threshold")} disabled={busy} inputMode="decimal" />
        </label>
        {descriptor?.allowsSymbol ? (
          <label className="grid gap-1 text-sm">
            Symbol (leave empty to watch the largest holding)
            <Input value={form.symbol} onChange={set("symbol")} disabled={busy} maxLength={32} />
          </label>
        ) : null}
      </div>
      {descriptor ? <p className="text-xs text-muted-foreground">{descriptor.description}</p> : null}
      <label className="grid gap-1 text-sm">
        Note (optional)
        <TextArea value={form.note} onChange={set("note")} disabled={busy} rows={2} maxLength={500} />
      </label>
      <label className="grid gap-1 text-sm">
        Reason for this change
        <Input value={form.reason} onChange={set("reason")} disabled={busy} maxLength={500} />
      </label>

      {preview ? (
        <div role="status" aria-label="Preview against current exposure" className="space-y-1 rounded-md border p-2 text-sm">
          <p>
            <span className="font-medium">
              {preview.state === "flagged" ? "Would be flagged now." : preview.state === "clear" ? "Would be clear now." : "Cannot be measured now."}
            </span>{" "}
            {preview.explanation}
          </p>
          <p className="text-xs text-muted-foreground">Nothing was saved. {preview.limitations.join(" ")}</p>
        </div>
      ) : null}

      <div className="flex flex-wrap gap-2">
        <Button type="submit" size="sm" disabled={busy}>Save condition</Button>
        <Button type="button" size="sm" variant="outline" disabled={busy} onClick={onPreview}>Preview against current exposure</Button>
        <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={onCancel}>Cancel</Button>
      </div>
    </form>
  );
}
