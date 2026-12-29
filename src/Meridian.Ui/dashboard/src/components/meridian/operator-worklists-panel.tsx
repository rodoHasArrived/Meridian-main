import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { actionLabelForOperatorWorkItem, routeForOperatorWorkItem } from "@/app-shell.workflow-routing";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import {
  createOperatorWorklist,
  deleteOperatorWorklist,
  getOperatorWorklistItems,
  getOperatorWorklists,
  operatorWorklistProblem,
  previewOperatorWorklist,
  updateOperatorWorklist
} from "@/lib/api/operator-worklists.api";
import type { OperatorWorklist, OperatorWorklistCatalog, OperatorWorklistResult } from "@/types/operator-worklists";
import {
  DEFAULT_WORKLIST_ID,
  criteriaFromDraft,
  describeCriteria,
  draftFromWorklist,
  emptyDraft,
  formatKind,
  readSelectedWorklistId,
  rememberSelectedWorklistId,
  saveRequestFromDraft,
  validateDraft,
  type OperatorWorklistDraft
} from "./operator-worklists-panel.form";

interface OperatorWorklistsPanelProps {
  fundAccountId?: string | null;
  /** Changes whenever the host console refreshes its inbox; the worklist reloads with it. */
  refreshKey?: string | null;
}

type EditorMode = { kind: "create" } | { kind: "edit"; worklist: OperatorWorklist };

function formatRaisedAt(value: string): string | null {
  const parsed = new Date(value);
  return Number.isNaN(parsed.getTime()) ? null : `${parsed.toISOString().slice(0, 16).replace("T", " ")} UTC`;
}

function errorMessage(error: unknown, fallback: string): string {
  const problem = operatorWorklistProblem(error);
  if (problem) return problem.message;
  return error instanceof Error && error.message ? error.message : fallback;
}

/**
 * Saved worklists over the operator inbox. The host applies every worklist to the inbox the
 * operator's permissions already admit, so a worklist only narrows what is shown; it never changes,
 * assigns or resolves a work item.
 */
export function OperatorWorklistsPanel({ fundAccountId, refreshKey }: OperatorWorklistsPanelProps) {
  const [catalog, setCatalog] = useState<OperatorWorklistCatalog | null>(null);
  const [catalogError, setCatalogError] = useState<string | null>(null);
  const [selectedId, setSelectedId] = useState<string>(() => readSelectedWorklistId());
  const [result, setResult] = useState<OperatorWorklistResult | null>(null);
  const [resultError, setResultError] = useState<string | null>(null);
  const [mode, setMode] = useState<EditorMode | null>(null);
  const [draft, setDraft] = useState<OperatorWorklistDraft>(emptyDraft);
  const [preview, setPreview] = useState<OperatorWorklistResult | null>(null);
  const [editorError, setEditorError] = useState<string | null>(null);
  const [staleRevision, setStaleRevision] = useState(false);
  const [status, setStatus] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [reloadToken, setReloadToken] = useState(0);

  const loadCatalog = useCallback(async () => {
    try {
      const next = await getOperatorWorklists();
      setCatalog(next);
      setCatalogError(null);
      return next;
    } catch (error) {
      setCatalogError(errorMessage(error, "Worklists could not be loaded."));
      return null;
    }
  }, []);

  // Definitions reload with the console's inbox refresh, so an edit or delete made in another tab
  // or session shows its current revision (or falls back) instead of a stale copy.
  useEffect(() => {
    void loadCatalog();
  }, [loadCatalog, refreshKey]);

  // Results and previews belong to one account scope. Drop them as soon as the scope changes, and
  // ignore a preview that answers for the previous scope.
  // A preview answers for one version of the draft; any edit clears it and outdates a pending one.
  const draftVersionRef = useRef(0);
  useEffect(() => {
    draftVersionRef.current += 1;
    setPreview(null);
  }, [draft]);

  const scopeRef = useRef(fundAccountId ?? null);
  useEffect(() => {
    if (scopeRef.current === (fundAccountId ?? null)) return;
    scopeRef.current = fundAccountId ?? null;
    setResult(null);
    setResultError(null);
    setPreview(null);
  }, [fundAccountId]);

  const worklists = useMemo(() => catalog?.worklists ?? [], [catalog]);
  const selected = useMemo(
    () => worklists.find((item) => item.worklistId === selectedId) ?? null,
    [worklists, selectedId]
  );

  // A remembered worklist that was deleted elsewhere falls back to the default, explicitly.
  useEffect(() => {
    if (catalog && !selected && selectedId !== DEFAULT_WORKLIST_ID) {
      setStatus("Your last worklist no longer exists. Showing Needs attention.");
      setSelectedId(DEFAULT_WORKLIST_ID);
    }
  }, [catalog, selected, selectedId]);

  const selectedWorklistId = selected?.worklistId ?? null;
  const selectedRevision = selected?.revision ?? null;
  useEffect(() => {
    if (!selectedWorklistId) return;
    const controller = new AbortController();
    getOperatorWorklistItems(selectedWorklistId, fundAccountId, { signal: controller.signal })
      .then((next) => {
        setResult(next);
        setResultError(null);
      })
      .catch((error: unknown) => {
        if (controller.signal.aborted) return;
        setResult(null);
        if (operatorWorklistProblem(error)?.code === "not_found") {
          // Deleted elsewhere: reload definitions so the panel falls back explicitly.
          void loadCatalog();
          return;
        }
        setResultError(errorMessage(error, "Worklist items could not be loaded."));
      });
    return () => controller.abort();
  }, [selectedWorklistId, selectedRevision, fundAccountId, reloadToken, refreshKey, loadCatalog]);

  const selectWorklist = (worklistId: string) => {
    setSelectedId(worklistId);
    rememberSelectedWorklistId(worklistId);
    setStatus(null);
  };

  const openEditor = (next: EditorMode, nextDraft: OperatorWorklistDraft) => {
    setMode(next);
    setDraft(nextDraft);
    setPreview(null);
    setEditorError(null);
    setStaleRevision(false);
    setStatus(null);
  };

  const closeEditor = () => {
    setMode(null);
    setPreview(null);
    setEditorError(null);
    setStaleRevision(false);
  };

  const runPreview = async () => {
    const problem = validateDraft(draft, catalog?.options ?? null, false);
    if (problem) {
      setEditorError(problem);
      return;
    }
    setBusy(true);
    const scope = fundAccountId ?? null;
    const draftVersion = draftVersionRef.current;
    const isCurrent = () => scopeRef.current === scope && draftVersionRef.current === draftVersion;
    try {
      const next = await previewOperatorWorklist(criteriaFromDraft(draft), fundAccountId);
      if (!isCurrent()) return;
      setPreview(next);
      setEditorError(null);
    } catch (error) {
      if (!isCurrent()) return;
      setPreview(null);
      setEditorError(errorMessage(error, "The preview could not be run."));
    } finally {
      setBusy(false);
    }
  };

  const save = async () => {
    if (!mode) return;
    const problem = validateDraft(draft, catalog?.options ?? null, true);
    if (problem) {
      setEditorError(problem);
      return;
    }
    setBusy(true);
    try {
      const saved = mode.kind === "create"
        ? await createOperatorWorklist(saveRequestFromDraft(draft, null))
        : await updateOperatorWorklist(mode.worklist.worklistId, saveRequestFromDraft(draft, mode.worklist.revision));
      await loadCatalog();
      selectWorklist(saved.worklistId);
      setReloadToken((value) => value + 1);
      closeEditor();
      setStatus(`Saved ${saved.name} (revision ${saved.revision}).`);
    } catch (error) {
      const refusal = operatorWorklistProblem(error);
      setStaleRevision(refusal?.code === "stale_revision");
      setEditorError(errorMessage(error, "The worklist could not be saved."));
    } finally {
      setBusy(false);
    }
  };

  const reloadAfterConflict = async () => {
    const next = await loadCatalog();
    if (!next) {
      // A failed reload says nothing about deletion; keep the draft and the conflict recovery.
      setEditorError("The latest revision could not be loaded. Your draft is kept; try Reload latest again.");
      return;
    }
    const current = next.worklists.find((item) => mode?.kind === "edit" && item.worklistId === mode.worklist.worklistId);
    if (current) {
      openEditor({ kind: "edit", worklist: current }, draftFromWorklist(current, false));
      setStatus(`Reloaded revision ${current.revision}. Reapply your change and save.`);
    } else {
      closeEditor();
      setStatus("This worklist was deleted elsewhere.");
    }
  };

  const remove = async (worklist: OperatorWorklist) => {
    setBusy(true);
    try {
      await deleteOperatorWorklist(worklist.worklistId, worklist.revision);
      await loadCatalog();
      selectWorklist(DEFAULT_WORKLIST_ID);
      setStatus(`Deleted ${worklist.name}. Showing Needs attention.`);
    } catch (error) {
      setStatus(errorMessage(error, "The worklist could not be deleted."));
      await loadCatalog();
    } finally {
      setBusy(false);
    }
  };

  // Kinds a retained definition names that this host no longer offers. They stay visible so the
  // operator can clear them deliberately; the host refuses to save them.
  const retiredDraftKinds = draft.kinds.filter((kind) => !(catalog?.options.kinds ?? []).includes(kind));

  const toggleKind = (kind: string, checked: boolean) =>
    setDraft((current) => ({
      ...current,
      kinds: checked ? [...current.kinds, kind] : current.kinds.filter((value) => value !== kind)
    }));

  // A result is shown only for the worklist it answers, so switching worklists never leaves another
  // worklist's items on screen while the new request is in flight.
  const shownResult = result && result.worklistId === selectedWorklistId ? result : null;

  return (
    <Card role="region" aria-label="Saved worklists" className="panel-surface">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <div className="eyebrow-label">Operator Inbox</div>
            <CardTitle>Saved worklists</CardTitle>
            <CardDescription>
              {catalog?.options.authority ?? "A worklist narrows the inbox your permissions admit. It never changes a work item."}
            </CardDescription>
          </div>
          <div className="flex flex-wrap items-end gap-2">
            <label className="grid gap-1 text-xs text-muted-foreground">
              Worklist
              <Select
                aria-label="Worklist"
                value={selected ? selected.worklistId : ""}
                disabled={!catalog || busy}
                onChange={(event) => selectWorklist(event.target.value)}
              >
                {worklists.map((item) => (
                  <option key={item.worklistId} value={item.worklistId}>
                    {item.isBuiltIn ? `${item.name} (built in)` : item.name}
                  </option>
                ))}
              </Select>
            </label>
            <Button type="button" size="sm" variant="outline" disabled={!catalog || busy || mode !== null}
              onClick={() => openEditor({ kind: "create" }, emptyDraft())}>
              New worklist
            </Button>
            {selected ? (
              <Button type="button" size="sm" variant="outline" disabled={busy || mode !== null}
                onClick={() => openEditor({ kind: "create" }, draftFromWorklist(selected, true))}>
                Save a copy
              </Button>
            ) : null}
            {selected && !selected.isBuiltIn ? (
              <>
                <Button type="button" size="sm" variant="outline" disabled={busy || mode !== null}
                  onClick={() => openEditor({ kind: "edit", worklist: selected }, draftFromWorklist(selected, false))}>
                  Edit
                </Button>
                <Button type="button" size="sm" variant="outline" disabled={busy || mode !== null}
                  onClick={() => void remove(selected)}>
                  Delete
                </Button>
              </>
            ) : null}
          </div>
        </div>
      </CardHeader>
      <CardContent className="grid gap-3">
        {catalogError ? <p role="alert" className="text-sm text-danger">{catalogError}</p> : null}
        {status ? <p role="status" className="text-sm text-muted-foreground">{status}</p> : null}

        {mode ? (
          <form
            aria-label={mode.kind === "create" ? "New worklist" : `Edit ${mode.worklist.name}`}
            className="grid gap-3 rounded-lg border border-border/70 p-3"
            onSubmit={(event) => {
              event.preventDefault();
              void save();
            }}
          >
            {/* A save captures the draft when it starts; edits during it would be lost, so the fields wait. */}
            <fieldset disabled={busy} aria-busy={busy} className="grid gap-3">
            <div className="grid gap-3 md:grid-cols-2">
              <label className="grid gap-1 text-sm">
                Name
                <Input value={draft.name} maxLength={80} onChange={(event) => setDraft({ ...draft, name: event.target.value })} />
              </label>
              <label className="grid gap-1 text-sm">
                Description
                <Input value={draft.description} maxLength={280} onChange={(event) => setDraft({ ...draft, description: event.target.value })} />
              </label>
              <label className="grid gap-1 text-sm">
                Minimum tone
                <Select value={draft.minimumTone} onChange={(event) => setDraft({ ...draft, minimumTone: event.target.value as OperatorWorklistDraft["minimumTone"] })}>
                  <option value="">Any tone</option>
                  {(catalog?.options.tones ?? []).map((tone) => <option key={tone} value={tone}>{tone}</option>)}
                </Select>
              </label>
              <label className="grid gap-1 text-sm">
                Sort
                <Select value={draft.sort} onChange={(event) => setDraft({ ...draft, sort: event.target.value })}>
                  {(catalog?.options.sorts ?? ["Priority"]).map((sort) => <option key={sort} value={sort}>{sort}</option>)}
                </Select>
              </label>
              <label className="grid gap-1 text-sm">
                Workspaces (comma separated)
                <Input value={draft.workspaces} placeholder="Any workspace" onChange={(event) => setDraft({ ...draft, workspaces: event.target.value })} />
              </label>
              <label className="grid gap-1 text-sm">
                Raised within (hours)
                <Input value={draft.maxAgeHours} inputMode="numeric" placeholder="Any age"
                  aria-describedby="worklist-max-age-hint"
                  onChange={(event) => setDraft({ ...draft, maxAgeHours: event.target.value })} />
                <span id="worklist-max-age-hint" className="text-xs text-muted-foreground">
                  Whole hours, 1 to {catalog?.options.maxAgeHoursLimit ?? 2160}.
                </span>
              </label>
              <label className="grid gap-1 text-sm md:col-span-2">
                Mentions
                <Input value={draft.textContains} maxLength={catalog?.options.maxTextLength ?? 100} placeholder="Label, detail, run or item id"
                  onChange={(event) => setDraft({ ...draft, textContains: event.target.value })} />
              </label>
            </div>
            <fieldset className="grid gap-2">
              <legend className="text-sm">Kinds (none selected means every kind)</legend>
              <div className="grid gap-1 sm:grid-cols-2 lg:grid-cols-3">
                {(catalog?.options.kinds ?? []).map((kind) => (
                  <Checkbox key={kind} label={formatKind(kind)} checked={draft.kinds.includes(kind)}
                    onCheckedChange={(checked) => toggleKind(kind, checked)} />
                ))}
                {retiredDraftKinds.map((kind) => (
                  <Checkbox key={kind} label={`${formatKind(kind)} (retired; clear to save)`} checked
                    onCheckedChange={(checked) => toggleKind(kind, checked)} />
                ))}
              </div>
            </fieldset>
            </fieldset>
            {editorError ? (
              <div role="alert" className="flex flex-wrap items-center gap-2 text-sm text-danger">
                {editorError}
                {staleRevision ? (
                  <Button type="button" size="sm" variant="outline" onClick={() => void reloadAfterConflict()}>Reload latest</Button>
                ) : null}
              </div>
            ) : null}
            {preview ? (
              <p role="status" className="text-sm text-muted-foreground">
                Preview: {preview.matchedCount} of {preview.visibleInboxCount} visible items match. Nothing was saved.
              </p>
            ) : null}
            <div className="flex flex-wrap gap-2">
              <Button type="submit" size="sm" disabled={busy}>{mode.kind === "create" ? "Save worklist" : `Save revision ${mode.worklist.revision + 1}`}</Button>
              <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => void runPreview()}>Preview</Button>
              <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={closeEditor}>Cancel</Button>
            </div>
          </form>
        ) : null}

        {selected ? (
          <p className="text-sm text-muted-foreground">
            {selected.description ? `${selected.description} ` : ""}{describeCriteria(selected.criteria)}
            {selected.isBuiltIn ? " · Built in, read-only" : ` · Revision ${selected.revision}`}
          </p>
        ) : null}

        {shownResult && shownResult.compatibility.length > 0 ? (
          <div role="note" aria-label="Compatibility notices" className="rounded-lg border border-warning/50 bg-warning/10 px-3 py-2 text-sm">
            <p className="font-semibold">Parts of this worklist are not applied on this host</p>
            <ul className="mt-1 list-disc pl-5">
              {shownResult.compatibility.map((notice) => <li key={`${notice.field}:${notice.value}`}>{notice.detail}</li>)}
            </ul>
          </div>
        ) : null}

        {resultError ? <p role="alert" className="text-sm text-danger">{resultError}</p> : null}

        {shownResult ? (
          <>
            <p role="status" className="text-sm">
              Showing {shownResult.matchedCount} of {shownResult.visibleInboxCount} visible inbox items.
            </p>
            <ul aria-label="Worklist criteria" className="flex flex-wrap gap-2 text-xs text-muted-foreground">
              {shownResult.criteria.map((effect) => (
                <li key={effect.criterion} className="rounded-full border border-border/70 px-2 py-0.5">
                  {effect.description}{effect.excludedCount > 0 ? ` (−${effect.excludedCount})` : ""}
                </li>
              ))}
            </ul>
            {shownResult.items.length > 0 ? (
              <ul aria-label="Worklist items" className="grid gap-2">
                {shownResult.items.map((item) => (
                  <li key={item.workItemId} className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-border/60 px-3 py-2">
                    <span className="min-w-0">
                      <span className="block font-semibold text-foreground">{item.label}</span>
                      <span className="block text-xs text-muted-foreground">
                        {[formatKind(item.kind), item.workspace, formatRaisedAt(item.createdAt)].filter(Boolean).join(" · ")}
                      </span>
                    </span>
                    <span className="flex items-center gap-2">
                      <Badge variant="outline">{item.tone}</Badge>
                      <Link className="text-sm underline" to={routeForOperatorWorkItem(item)}>{actionLabelForOperatorWorkItem(item)}</Link>
                    </span>
                  </li>
                ))}
              </ul>
            ) : (
              <p className="text-sm text-muted-foreground">No visible inbox items match this worklist.</p>
            )}
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}
