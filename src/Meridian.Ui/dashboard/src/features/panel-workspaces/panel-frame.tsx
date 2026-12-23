// One panel: its title, the context it is using and where that came from, its content, and its menu.
import { useCallback, useEffect, useRef, useState } from "react";
import { useNavigate } from "react-router-dom";
import { GripVertical, Link2, Link2Off, Maximize2, Minimize2 } from "lucide-react";
import { TimeSeriesChart } from "@/components/charts/TimeSeriesChart";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { formatNumber } from "@/lib/format";
import type { ContextMenuEntry } from "@/components/ui/context-menu";
import { Input } from "@/components/ui/input";
import { OverflowMenu } from "@/components/ui/overflow-menu";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError, isAbortError } from "@/lib/api-errors";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import { cn } from "@/lib/utils";
import { dimensionLabel, isFinancialScope, type PanelAction, type PanelCapability } from "./catalog";
import { SEARCH_PANEL_TYPES, StaleIdentityError, loadPanelContent, type PanelContent, type PanelRow } from "./content";
import { describeContext, describeSource, formatContextValue, type ResolvedDimension, type ResolvedPanelContext } from "./context";
import type { ContextDimension, ContextValues, PanelGroup, PanelInstance } from "./model";

type LoadState =
  | { status: "loading" }
  | { status: "ready"; content: PanelContent }
  | { status: "failed"; title: string; detail: string };

interface CachedPanel {
  key: string;
  query: string;
  state: LoadState;
}

/** Content already loaded in this session, so switching tabs or maximizing does not reload it. */
export type PanelContentCache = Map<string, CachedPanel>;

export interface PanelFrameProps {
  panel: PanelInstance;
  capability: PanelCapability | null;
  group: PanelGroup | null;
  resolved: ResolvedPanelContext;
  today: string;
  cache: PanelContentCache;
  focused: boolean;
  maximized: boolean;
  menuItems: ContextMenuEntry[];
  onFocusPanel(): void;
  onToggleMaximized(): void;
  onEditContext(dimension: ContextDimension): void;
  onPublish(selection: ContextValues): void;
  onStale(key: string): void;
  onDragStart(): void;
  onDragEnd(): void;
}

export function panelDomId(panelId: string): string {
  return `workspace-panel-${panelId}`;
}

export function panelTitle(panel: PanelInstance, capability: PanelCapability | null): string {
  return panel.title ?? capability?.title ?? "Unavailable panel";
}

export function PanelFrame(props: PanelFrameProps) {
  const { panel, capability, group, resolved, cache, today, onPublish, onStale } = props;
  const navigate = useNavigate();
  const title = panelTitle(panel, capability);
  const cached = cache.get(panel.id);
  const [query, setQuery] = useState(cached?.query ?? "");
  const [reloads, setReloads] = useState(0);
  const [loaded, setLoaded] = useState<{ key: string; state: LoadState }>(() => (
    cached?.key === resolved.key ? cached : { key: resolved.key, state: { status: "loading" } }
  ));
  // Content loaded for another context is never shown, not even for one frame.
  const state: LoadState = loaded.key === resolved.key ? loaded.state : { status: "loading" };
  const searches = SEARCH_PANEL_TYPES.has(panel.type);
  const latest = useRef({ values: resolved.values, onStale });
  latest.current = { values: resolved.values, onStale };

  useEffect(() => {
    if (!resolved.canLoad) return;
    const key = resolved.key;
    const setState = (next: LoadState) => setLoaded({ key, state: next });
    const previous = cache.get(panel.id);
    if (previous && previous.key === key && previous.query === query && previous.state.status === "ready") {
      setState(previous.state);
      return;
    }
    const controller = new AbortController();
    const finish = (next: LoadState) => {
      if (controller.signal.aborted) return;
      cache.set(panel.id, { key, query, state: next });
      setState(next);
    };
    setState({ status: "loading" });
    const timer = setTimeout(() => {
      loadPanelContent(panel.type, { values: latest.current.values, query, today, signal: controller.signal }).then(
        (content) => finish({ status: "ready", content }),
        (error: unknown) => {
          if (controller.signal.aborted || isAbortError(error)) return;
          if (error instanceof StaleIdentityError) {
            latest.current.onStale(error.key);
            return;
          }
          const shown = describeApiError(error, "Try again, or check that the workstation host is reachable.");
          finish({ status: "failed", title: `${title} could not be loaded`, detail: shown.summary });
        }
      );
    }, searches && query ? 250 : 0);
    return () => {
      clearTimeout(timer);
      controller.abort();
    };
  }, [cache, panel.id, panel.type, query, reloads, resolved.canLoad, resolved.key, searches, title, today]);

  const reload = useCallback(() => {
    cache.delete(panel.id);
    setReloads((count) => count + 1);
  }, [cache, panel.id]);
  useOnGlobalRefresh(reload);

  const runAction = (action: PanelAction) => {
    if (action.kind === "refresh") return reload();
    const route = action.route ? fillRoute(action.route, resolved.values) : null;
    if (route) navigate(route);
  };
  const actionItems: ContextMenuEntry[] = (capability?.actions ?? []).map((action) => {
    const blocked = action.kind === "navigate" && !(action.route && fillRoute(action.route, resolved.values));
    return {
      id: `action-${action.id}`,
      label: action.label,
      disabled: blocked,
      description: blocked ? "Choose the panel's context first." : undefined,
      onSelect: () => runAction(action)
    };
  });

  const shownContext = resolved.dimensions.filter((entry) => entry.state !== "not-set" && !isOwnSelection(entry, capability));
  return (
    <section
      id={panelDomId(panel.id)}
      aria-label={`${title} panel`}
      tabIndex={-1}
      data-panel-id={panel.id}
      className={cn(
        "flex h-full min-h-0 min-w-0 flex-col bg-background focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-[var(--interaction-focus)]",
        props.focused && "border-t-2 border-t-[var(--interaction-selected)]"
      )}
      onFocusCapture={props.onFocusPanel}
      onMouseDownCapture={props.onFocusPanel}
    >
      <header
        className="flex shrink-0 cursor-grab items-center gap-1 border-b border-border px-2 py-1"
        draggable
        onDragStart={(event) => {
          event.dataTransfer.effectAllowed = "move";
          event.dataTransfer.setData("text/plain", panel.id);
          props.onDragStart();
        }}
        onDragEnd={props.onDragEnd}
      >
        <GripVertical className="h-4 w-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        {/* The tab above already shows the title, except while the panel is maximized. */}
        <h3 className={props.maximized ? "min-w-0 truncate text-sm font-semibold text-foreground" : "sr-only"}>{title}</h3>
        <span className="flex-1" />
        <span className="inline-flex shrink-0 items-center gap-1 text-xs text-muted-foreground">
          {group ? <Link2 className="h-3.5 w-3.5" aria-hidden="true" /> : <Link2Off className="h-3.5 w-3.5" aria-hidden="true" />}
          {group ? <><span className="sr-only">Linked to </span>{group.name}</> : "Independent"}
        </span>
        <Button
          type="button" size="icon" variant="ghost"
          aria-label={props.maximized ? `Restore ${title}` : `Maximize ${title}`}
          title={props.maximized ? "Restore (Esc)" : "Maximize (Alt+Shift+M)"}
          onClick={props.onToggleMaximized}
        >
          {props.maximized ? <Minimize2 className="h-4 w-4" aria-hidden="true" /> : <Maximize2 className="h-4 w-4" aria-hidden="true" />}
        </Button>
        <OverflowMenu label={`${title} options`} items={[...actionItems, ...(actionItems.length ? [{ id: "actions-end", type: "divider" as const }] : []), ...props.menuItems]} />
      </header>

      {shownContext.length > 0 ? (
        <ul className="flex shrink-0 flex-wrap gap-1 border-b border-border px-2 py-1" aria-label={`${title} context`}>
          {shownContext.map((entry) => (
            <li key={entry.dimension} className="min-w-0">
              <ContextChip entry={entry} group={group} onEdit={() => props.onEditContext(entry.dimension)} />
            </li>
          ))}
        </ul>
      ) : null}

      {searches ? (
        <div className="shrink-0 border-b border-border px-2 py-1.5">
          <Input
            type="search" value={query} aria-label="Search instruments" placeholder="Name, ticker, CUSIP or ISIN"
            onChange={(event) => setQuery(event.target.value)}
          />
        </div>
      ) : null}

      <div className="min-h-0 flex-1 overflow-auto p-2" aria-busy={resolved.canLoad && state.status === "loading"}>
        {!capability ? (
          <StatusBanner tone="warning" title="This panel is not available here"
            detail={`"${panel.type}" is not in this version of Meridian. Its place and settings are kept if you save.`} />
        ) : !resolved.canLoad ? (
          <UnresolvedNotice resolved={resolved} group={group} onEdit={props.onEditContext} />
        ) : state.status === "loading" ? (
          <p role="status" className="text-sm text-muted-foreground">Loading {title.toLowerCase()}.</p>
        ) : state.status === "failed" ? (
          <div className="space-y-2">
            <StatusBanner tone="danger" role="alert" title={state.title} detail={state.detail} />
            <Button type="button" size="sm" variant="outline" onClick={reload}>Retry</Button>
          </div>
        ) : (
          <PanelContentView content={state.content} linked={group !== null} onPublish={onPublish} selected={group?.context ?? {}} />
        )}
      </div>
    </section>
  );
}

/** A panel that publishes a dimension is where the group's value came from, so "not applied" would mislead. */
export function isOwnSelection(entry: ResolvedDimension, capability: PanelCapability | null): boolean {
  return entry.state === "unsupported" && entry.source === "group" && (capability?.emitsSelections.includes(entry.dimension) ?? false);
}

/** The four context states differ in words as well as colour. */
export function contextStateLabel(entry: ResolvedDimension, group: PanelGroup | null): string {
  switch (entry.state) {
    case "inherited": return entry.source === "workspace" ? "Workspace" : describeSource(entry, group);
    case "overridden": return "This panel only";
    case "unsupported": return "Not applied";
    case "unresolved": return entry.reason === "missing" ? "Needed" : "Unresolved";
    default: return "Not set";
  }
}

const chipVariants = { inherited: "outline", overridden: "research", unsupported: "default", unresolved: "danger", "not-set": "default" } as const;

function ContextChip({ entry, group, onEdit }: { entry: ResolvedDimension; group: PanelGroup | null; onEdit(): void }) {
  const description = describeContext(entry, group);
  const value = formatContextValue(entry.dimension, entry.value ?? entry.withheld);
  const variant = entry.state === "unsupported" && isFinancialScope(entry.dimension) ? "warning" : chipVariants[entry.state];
  return (
    <Button
      type="button" variant="ghost" size="sm" className="h-auto max-w-full gap-1 px-1 py-0.5 text-xs font-normal"
      aria-label={`${description} Change ${dimensionLabel(entry.dimension).toLowerCase()}.`} title={description}
      data-context-state={entry.state} onClick={onEdit}
    >
      <span className="text-muted-foreground">{dimensionLabel(entry.dimension)}</span>
      {value ? <span className={cn("truncate font-medium", entry.value === null && "line-through")}>{value}</span> : null}
      <Badge variant={variant}>{contextStateLabel(entry, group)}</Badge>
    </Button>
  );
}

function UnresolvedNotice({ resolved, group, onEdit }: { resolved: ResolvedPanelContext; group: PanelGroup | null; onEdit(dimension: ContextDimension): void }) {
  const unresolved = resolved.dimensions.filter((entry) => entry.state === "unresolved");
  return (
    <div className="space-y-3">
      <ul className="space-y-1 text-sm text-foreground">
        {unresolved.map((entry) => <li key={entry.dimension}>{describeContext(entry, group)}</li>)}
      </ul>
      <div className="flex flex-wrap gap-2">
        {unresolved.map((entry) => (
          <Button key={entry.dimension} type="button" size="sm" variant="outline" onClick={() => onEdit(entry.dimension)}>
            Choose {dimensionLabel(entry.dimension).toLowerCase()}
          </Button>
        ))}
      </div>
    </div>
  );
}

function PanelContentView({ content, linked, selected, onPublish }: {
  content: PanelContent;
  linked: boolean;
  selected: ContextValues;
  onPublish(selection: ContextValues): void;
}) {
  const [crosshair, setCrosshair] = useState<number | null>(null);
  const { series, table } = content;
  const selectable = linked && (table?.rows.some((row) => row.selection) ?? false);
  const selectedRow = selectable ? table?.rows.find((row) => row.selection && isSelected(row, selected))?.id ?? null : null;
  return (
    <div className="space-y-3">
      <p className="text-xs text-muted-foreground">{content.basis}</p>
      {content.facts?.length ? (
        <dl className="grid grid-cols-[repeat(auto-fit,minmax(9rem,1fr))] gap-x-3 gap-y-2 text-sm">
          {content.facts.map((fact, index) => (
            <div key={`${fact.label}-${index}`} className="min-w-0">
              <dt className="text-xs text-muted-foreground">{fact.label}</dt>
              <dd className="break-words font-medium tabular-nums text-foreground">{fact.value}</dd>
            </div>
          ))}
        </dl>
      ) : null}
      {series ? (
        <div className="h-52 min-w-0">
          <TimeSeriesChart
            ariaLabel={series.label}
            labels={series.dates}
            series={[{ label: series.label, color: "var(--chart-primary)", points: series.values.map((value, index) => ({ index, value })) }]}
            valueFmt={(value) => formatNumber(value, { maximumFractionDigits: series.format === "price" ? 2 : 0 })}
            crosshairIndex={crosshair}
            onCrosshairChange={setCrosshair}
            accessibleData={{ columns: ["Date", series.label], rows: series.dates.map((date, index) => [date, series.values[index]]) }}
          />
        </div>
      ) : null}
      {table ? (
        <DenseDataTable
          columns={table.columns.map((column) => ({ id: column.id, label: column.label, numeric: column.numeric, render: (row: PanelRow) => row.cells[column.id] }))}
          rows={table.rows}
          getRowId={(row) => row.id}
          getRowAriaLabel={(row) => Object.values(row.cells)[0]}
          onRowSelect={selectable ? (row) => { if (row.selection) onPublish(row.selection); } : undefined}
          getRowSelectAriaLabel={(row) => (row.selection ? `Show ${Object.values(row.cells)[0]} in linked panels` : `${Object.values(row.cells)[0]} cannot be linked`)}
          selectedRowId={selectedRow}
          emptyText={table.empty}
          ariaLabel={table.label}
        />
      ) : null}
      {!linked && table?.rows.some((row) => row.selection)
        ? <p className="text-xs text-muted-foreground">Link this panel to a group to show a chosen row in other panels.</p> : null}
      {content.notes.map((note) => <p key={note} role="note" className="text-xs text-foreground">{note}</p>)}
      {content.evidence.length ? (
        <dl className="flex flex-wrap gap-x-4 gap-y-1 border-t border-border pt-2 text-xs text-muted-foreground" aria-label="Where this came from">
          {content.evidence.map((fact) => (
            <div key={fact.label} className="flex min-w-0 gap-1">
              <dt>{fact.label}:</dt>
              <dd className="break-all text-foreground">{fact.value}</dd>
            </div>
          ))}
        </dl>
      ) : null}
    </div>
  );
}

function isSelected(row: PanelRow, context: ContextValues): boolean {
  const { instrument, strategy, dataset } = row.selection ?? {};
  if (instrument) return context.instrument?.id === instrument.id;
  if (strategy) return context.strategy?.id === strategy.id && context.strategy.runId === strategy.runId;
  return dataset !== undefined && context.dataset?.id === dataset.id;
}

/** Fills `{instrument}` or `{strategy.runId}` from context in force. Null when a value is missing. */
export function fillRoute(template: string, values: ContextValues): string | null {
  let complete = true;
  const route = template.replace(/\{([A-Za-z]+)(?:\.([A-Za-z]+))?\}/g, (_match, dimension: string, field?: string) => {
    const value = (values as Record<string, Record<string, string> | string | undefined>)[dimension];
    const text = typeof value === "string" ? value : value?.[field ?? "id"];
    if (!text) complete = false;
    return encodeURIComponent(text ?? "");
  });
  return complete ? route : null;
}
