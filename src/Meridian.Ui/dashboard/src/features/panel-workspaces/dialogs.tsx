// Dialogs for finding panels, setting context, and naming a copy.
import { useEffect, useId, useMemo, useState, type ReactNode } from "react";
import { Button } from "@/components/ui/button";
import { Dialog, DialogCloseButton, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { describeApiError, isAbortError } from "@/lib/api-errors";
import { CONTEXT_DIMENSIONS, capabilityUses, dimensionLabel, findCapability, searchPanels, type PanelCapability } from "./catalog";
import { formatContextValue } from "./context";
import { loadContextOptions, type ContextOption, type RecordDimension } from "./context-options";
import { MAX_WORKSPACE_NAME_LENGTH } from "./document";
import type { ContextDimension, ContextValues, PanelWorkspaceDocument } from "./model";
import type { ContextTarget } from "./operations";

const INDEPENDENT = "independent";

// --- Add a panel --------------------------------------------------------------------

export function PanelPickerDialog({ open, document, onClose, onAdd }: {
  open: boolean;
  document: PanelWorkspaceDocument;
  onClose(): void;
  onAdd(type: string, groupId: string | null): void;
}) {
  const titleId = useId();
  const [query, setQuery] = useState("");
  const [link, setLink] = useState(document.groups[0]?.id ?? INDEPENDENT);
  const panels = useMemo(() => searchPanels(query), [query]);
  const categories = [...new Set(panels.map((panel) => panel.category))];
  const groupId = document.groups.some((group) => group.id === link) ? link : null;

  return (
    <Dialog open={open} onOpenChange={(next) => { if (!next) onClose(); }}>
      <DialogContent aria-labelledby={titleId} className="flex max-h-[85vh] w-full max-w-2xl flex-col">
        <DialogHeader>
          <div className="flex items-start justify-between gap-2">
            <DialogTitle id={titleId}>Add a panel</DialogTitle>
            <DialogCloseButton onClick={onClose} />
          </div>
          <DialogDescription>Panels only read. To place orders, post or approve, open the screen that owns the action.</DialogDescription>
        </DialogHeader>
        <div className="mb-3 grid gap-2 sm:grid-cols-[1fr_auto]">
          <Input type="search" autoFocus value={query} aria-label="Search panels" placeholder="Search by name or content" onChange={(event) => setQuery(event.target.value)} />
          <Select value={groupId ?? INDEPENDENT} aria-label="Link the new panel to" onChange={(event) => setLink(event.target.value)}>
            {document.groups.map((group) => <option key={group.id} value={group.id}>{group.name}</option>)}
            <option value={INDEPENDENT}>Independent</option>
          </Select>
        </div>
        <p className="sr-only" aria-live="polite">{panels.length === 1 ? "1 panel" : `${panels.length} panels`}</p>
        <div className="min-h-0 flex-1 space-y-4 overflow-auto">
          {categories.map((category) => (
            <section key={category} aria-label={category}>
              <h3 className="mb-1 text-xs font-semibold text-muted-foreground">{category}</h3>
              <ul className="divide-y divide-border border-y border-border">
                {panels.filter((panel) => panel.category === category).map((panel) => (
                  <li key={panel.id} className="flex items-start justify-between gap-3 py-2">
                    <div className="min-w-0 text-sm">
                      <p className="font-semibold text-foreground">{panel.title}</p>
                      <p className="text-muted-foreground">{panel.description}</p>
                      <p className="mt-0.5 text-xs text-muted-foreground">{describeNeeds(panel)}</p>
                    </div>
                    <Button type="button" size="sm" variant="outline" aria-label={`Add ${panel.title}`} onClick={() => onAdd(panel.id, groupId)}>Add</Button>
                  </li>
                ))}
              </ul>
            </section>
          ))}
          {panels.length === 0 ? <p className="text-sm text-muted-foreground">No panel matches that search.</p> : null}
        </div>
      </DialogContent>
    </Dialog>
  );
}

export function describeNeeds(panel: PanelCapability): string {
  const names = (dimensions: ContextDimension[]) => dimensions.map((dimension) => dimensionLabel(dimension).toLowerCase()).join(", ");
  return [
    panel.requiredContext.length ? `Needs ${names(panel.requiredContext)}.` : "Needs no context.",
    panel.optionalContext.length ? `Can use ${names(panel.optionalContext)}.` : "",
    panel.emitsSelections.length ? `Shares ${names(panel.emitsSelections)}.` : ""
  ].filter(Boolean).join(" ");
}

// --- Set context ----------------------------------------------------------------------

export interface ContextEditRequest {
  dimension: ContextDimension;
  /** The panel the edit was opened from, offered as a target of its own. */
  panelId: string | null;
}

export function ContextDialog({ request, document, titleOf, today, shellAccountId, onClose, onApply }: {
  request: ContextEditRequest | null;
  document: PanelWorkspaceDocument;
  titleOf(panelId: string): string;
  today: string;
  shellAccountId: string | null;
  onClose(): void;
  onApply(target: ContextTarget, dimension: ContextDimension, value: ContextValues[ContextDimension] | null): void;
}) {
  return request
    ? <ContextEditor key={`${request.panelId}-${request.dimension}`} {...{ request, document, titleOf, today, shellAccountId, onClose, onApply }} />
    : null;
}

function ContextEditor({ request, document, titleOf, today, shellAccountId, onClose, onApply }: {
  request: ContextEditRequest;
  document: PanelWorkspaceDocument;
  titleOf(panelId: string): string;
  today: string;
  shellAccountId: string | null;
  onClose(): void;
  onApply(target: ContextTarget, dimension: ContextDimension, value: ContextValues[ContextDimension] | null): void;
}) {
  const titleId = useId();
  const panel = document.panels.find((entry) => entry.id === request.panelId) ?? null;
  const capability = panel ? findCapability(panel.type) : null;
  const [dimension, setDimension] = useState<ContextDimension>(request.dimension);
  const panelCanUse = capability !== null && capabilityUses(capability, dimension);
  const targets: { key: string; label: string; target: ContextTarget }[] = [
    ...document.groups.map((group) => ({ key: `group:${group.id}`, label: `${group.name} (linked panels)`, target: { kind: "group", groupId: group.id } as const })),
    { key: "workspace", label: "Whole workspace (where nothing nearer is set)", target: { kind: "workspace" } },
    ...(panel && panelCanUse ? [{ key: "panel", label: `${titleOf(panel.id)} only`, target: { kind: "panel", panelId: panel.id } as const }] : [])
  ];
  const [targetKey, setTargetKey] = useState(() => initialTarget(document, panel?.id ?? null, request.dimension));
  const chosen = targets.find((entry) => entry.key === targetKey) ?? targets[0];
  const current = valueAt(document, chosen.target, dimension);
  const [draft, setDraft] = useState<ContextValues[ContextDimension] | null>(null);
  const value = draft ?? current;
  const error = validate(dimension, value, today);
  const changed = draft !== null;

  return (
    <Dialog open onOpenChange={(next) => { if (!next) onClose(); }}>
      <DialogContent aria-labelledby={titleId} className="w-full max-w-lg">
        <DialogHeader>
          <div className="flex items-start justify-between gap-2">
            <DialogTitle id={titleId}>Set context</DialogTitle>
            <DialogCloseButton onClick={onClose} />
          </div>
          <DialogDescription>This changes only this workspace. The account and dates chosen in the rest of the workstation stay as they are.</DialogDescription>
        </DialogHeader>
        <form
          className="space-y-3"
          onSubmit={(event) => {
            event.preventDefault();
            if (value && !error) onApply(chosen.target, dimension, value);
          }}
        >
          <Labelled label="Context">
            <Select value={dimension} aria-label="Context" autoFocus onChange={(event) => { setDimension(event.target.value as ContextDimension); setDraft(null); }}>
              {CONTEXT_DIMENSIONS.map((entry) => <option key={entry.id} value={entry.id}>{entry.label}</option>)}
            </Select>
          </Labelled>
          <Labelled label="Applies to">
            <Select value={chosen.key} aria-label="Applies to" onChange={(event) => { setTargetKey(event.target.value); setDraft(null); }}>
              {targets.map((entry) => <option key={entry.key} value={entry.key}>{entry.label}</option>)}
            </Select>
          </Labelled>
          {panel && capability && !panelCanUse
            ? <p role="note" className="text-xs text-foreground">{titleOf(panel.id)} cannot apply {dimensionLabel(dimension).toLowerCase()}. Other panels may.</p> : null}
          {dimension === "asOf" ? (
            <Labelled label="Date (UTC, end of day)">
              <Input type="date" max={today} value={(value as string) ?? ""} aria-label="As-of date" onChange={(event) => setDraft(event.target.value || null)} />
            </Labelled>
          ) : dimension === "dateRange" ? (
            <RangeFields value={value as ContextValues["dateRange"] | null} onChange={setDraft} />
          ) : (
            <RecordField key={dimension} dimension={dimension} shellAccountId={shellAccountId} onChoose={setDraft} />
          )}
          <p className="text-sm text-foreground" aria-live="polite">
            <span className="text-muted-foreground">{changed ? "New value: " : "Current value: "}</span>
            {value && !(dimension === "dateRange" && error) ? formatContextValue(dimension, value) : "Not set"}
          </p>
          {changed && error ? <p role="alert" className="text-sm text-danger">{error}</p> : null}
          <div className="flex flex-wrap justify-end gap-2">
            {current ? <Button type="button" variant="outline" onClick={() => onApply(chosen.target, dimension, null)}>Clear</Button> : null}
            <Button type="submit" disabled={!changed || !value || error !== null}>Apply</Button>
          </div>
        </form>
      </DialogContent>
    </Dialog>
  );
}

function Labelled({ label, children }: { label: string; children: ReactNode }) {
  return <label className="grid gap-1 text-xs font-medium text-muted-foreground">{label}{children}</label>;
}

function RangeFields({ value, onChange }: { value: ContextValues["dateRange"] | null; onChange(value: ContextValues["dateRange"]): void }) {
  const range = value ?? { from: "", to: "" };
  return (
    <div className="grid grid-cols-2 gap-2">
      <Labelled label="From"><Input type="date" value={range.from} aria-label="From" onChange={(event) => onChange({ ...range, from: event.target.value })} /></Labelled>
      <Labelled label="To"><Input type="date" value={range.to} aria-label="To" onChange={(event) => onChange({ ...range, to: event.target.value })} /></Labelled>
    </div>
  );
}

function RecordField({ dimension, shellAccountId, onChoose }: {
  dimension: RecordDimension;
  shellAccountId: string | null;
  onChoose(value: ContextValues[ContextDimension]): void;
}) {
  const [query, setQuery] = useState("");
  const [state, setState] = useState<{ status: "loading" | "ready" | "failed"; options: ContextOption[]; message?: string }>({ status: "loading", options: [] });
  const [selected, setSelected] = useState("");
  const searches = dimension === "instrument";
  const label = dimensionLabel(dimension);

  useEffect(() => {
    const controller = new AbortController();
    setState({ status: "loading", options: [] });
    setSelected("");
    const timer = setTimeout(() => {
      loadContextOptions(dimension, query, { signal: controller.signal }).then(
        (options) => { if (!controller.signal.aborted) setState({ status: "ready", options }); },
        (error: unknown) => {
          if (controller.signal.aborted || isAbortError(error)) return;
          setState({ status: "failed", options: [], message: describeApiError(error, "Try again later.").summary });
        }
      );
    }, searches && query ? 250 : 0);
    return () => {
      clearTimeout(timer);
      controller.abort();
    };
  }, [dimension, query, searches]);

  const choose = (key: string) => {
    setSelected(key);
    const option = state.options.find((entry) => entry.key === key);
    if (option) onChoose(option.value);
  };
  const shellOption = dimension === "account" ? state.options.find((entry) => entry.key === shellAccountId?.toLowerCase()) : undefined;
  const waiting = searches && query.trim().length < 2;

  return (
    <div className="space-y-2">
      {searches ? (
        <Labelled label="Search">
          <Input type="search" value={query} aria-label="Search instruments" placeholder="Name, ticker, CUSIP or ISIN" onChange={(event) => setQuery(event.target.value)} />
        </Labelled>
      ) : null}
      {state.status === "failed" ? <p role="alert" className="text-sm text-danger">{label} choices could not be loaded. {state.message}</p> : (
        <Labelled label={label}>
          <Select value={selected} aria-label={label} disabled={state.options.length === 0} onChange={(event) => choose(event.target.value)}>
            <option value="">{waiting ? "Search first" : state.status === "loading" ? "Loading" : state.options.length === 0 ? "None found" : `Choose ${label.toLowerCase()}`}</option>
            {state.options.map((option) => <option key={option.key} value={option.key}>{option.label}</option>)}
          </Select>
        </Labelled>
      )}
      {shellOption ? <Button type="button" size="sm" variant="outline" onClick={() => choose(shellOption.key)}>Use the workstation's account</Button> : null}
    </div>
  );
}

function initialTarget(document: PanelWorkspaceDocument, panelId: string | null, dimension: ContextDimension): string {
  const panel = document.panels.find((entry) => entry.id === panelId);
  if (panel && (panel.overrides[dimension] !== undefined || panel.unresolved?.includes(dimension) || panel.groupId === null)) return "panel";
  if (panel?.groupId) {
    const group = document.groups.find((entry) => entry.id === panel.groupId);
    const setHere = group?.context[dimension] !== undefined || group?.unresolved?.includes(dimension);
    const setAbove = document.context[dimension] !== undefined || document.unresolved?.includes(dimension);
    return !setHere && setAbove ? "workspace" : `group:${panel.groupId}`;
  }
  return "workspace";
}

function valueAt(document: PanelWorkspaceDocument, target: ContextTarget, dimension: ContextDimension): ContextValues[ContextDimension] | null {
  switch (target.kind) {
    case "workspace": return document.context[dimension] ?? null;
    case "group": return document.groups.find((group) => group.id === target.groupId)?.context[dimension] ?? null;
    case "panel": return document.panels.find((panel) => panel.id === target.panelId)?.overrides[dimension] ?? null;
  }
}

function validate(dimension: ContextDimension, value: ContextValues[ContextDimension] | null, today: string): string | null {
  if (!value) return null;
  if (dimension === "asOf") return (value as string) > today ? "Choose today or an earlier date." : null;
  if (dimension === "dateRange") {
    const range = value as { from: string; to: string };
    if (!range.from || !range.to) return "Choose both dates.";
    return range.from > range.to ? "The first date must be on or before the last." : null;
  }
  return null;
}

// --- Name a workspace --------------------------------------------------------------------

export function NameDialog({ open, title, action, initialName, onClose, onSubmit }: {
  open: boolean;
  title: string;
  action: string;
  initialName: string;
  onClose(): void;
  onSubmit(name: string): void;
}) {
  return open ? <NameForm {...{ title, action, initialName, onClose, onSubmit }} /> : null;
}

function NameForm({ title, action, initialName, onClose, onSubmit }: { title: string; action: string; initialName: string; onClose(): void; onSubmit(name: string): void }) {
  const titleId = useId();
  const [name, setName] = useState(initialName);
  const trimmed = name.trim();
  return (
    <Dialog open onOpenChange={(next) => { if (!next) onClose(); }}>
      <DialogContent aria-labelledby={titleId} className="w-full max-w-md">
        <DialogHeader><DialogTitle id={titleId}>{title}</DialogTitle></DialogHeader>
        <form className="space-y-3" onSubmit={(event) => { event.preventDefault(); if (trimmed) onSubmit(trimmed); }}>
          <Labelled label="Name"><Input autoFocus value={name} maxLength={MAX_WORKSPACE_NAME_LENGTH} aria-label="Name" onChange={(event) => setName(event.target.value)} /></Labelled>
          <div className="flex justify-end gap-2">
            <Button type="button" variant="outline" onClick={onClose}>Cancel</Button>
            <Button type="submit" disabled={!trimmed}>{action}</Button>
          </div>
        </form>
      </DialogContent>
    </Dialog>
  );
}
