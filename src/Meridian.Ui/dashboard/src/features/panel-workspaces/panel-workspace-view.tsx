// The workspace page: toolbar, panels, details, keyboard control and command palette actions.
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { useSearchParams } from "react-router-dom";
import { Plus } from "lucide-react";
import { useScreenPaletteActions, type ScreenPaletteActionSpec } from "@/components/meridian/command-palette.actions";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import type { ContextMenuEntry } from "@/components/ui/context-menu";
import { OverflowMenu } from "@/components/ui/overflow-menu";
import { PageHeading } from "@/components/ui/page-heading";
import { StatusBanner } from "@/components/ui/status-banner";
import { useOperatingFundAccountId } from "@/lib/operating-scope/operating-fund-account-context";
import type { WorkspaceSyncRemote } from "@/lib/workspace-sync";
import { CONTEXT_DIMENSION_IDS, PANEL_WORKSPACE_CATALOG, dimensionLabel, findCapability, findTemplate } from "./catalog";
import { formatContextValue, resolvePanelContext } from "./context";
import { ContextDialog, NameDialog, PanelPickerDialog, type ContextEditRequest } from "./dialogs";
import { MAX_WORKSPACE_PANELS } from "./document";
import { LayoutView, type DropZone } from "./layout-view";
import type { ContextDimension, PanelInstance, PanelWorkspaceDocument } from "./model";
import {
  activatePanel, addGroup, addPanel, findTabsOf, followersOf, listTabs, movePanelToTabs, publishSelection, removePanel,
  resetToTemplate, resizeSplit, setContextValue, setPanelGroup, setTabsCollapsed, splitPanel, toggleMaximized, type Edge
} from "./operations";
import { PanelFrame, panelDomId, panelTitle, type PanelContentCache } from "./panel-frame";
import { utcToday } from "@/lib/local-date";
import { usePanelWorkspace, type PanelWorkspaceController } from "./use-panel-workspace";
import { RestoreReviewView, WorkspaceHome } from "./workspace-home";
import { WorkspaceInspector } from "./workspace-inspector";

const WORKSPACE_PARAM = "workspace";
const EDGES: { edge: Edge; label: string }[] = [
  { edge: "left", label: "Split left" }, { edge: "right", label: "Split right" }, { edge: "top", label: "Split up" }, { edge: "bottom", label: "Split down" }
];

export interface PanelWorkspaceViewProps {
  /** Test seams. */
  storage?: Storage | null;
  remote?: WorkspaceSyncRemote | null;
  today?: string;
}

export function PanelWorkspaceView({ storage, remote, today = utcToday() }: PanelWorkspaceViewProps) {
  const shellAccountId = useOperatingFundAccountId();
  const controller = usePanelWorkspace({
    shellAccountId,
    ...(storage === undefined ? {} : { storage }),
    ...(remote === undefined ? {} : { remote })
  });
  const [params, setParams] = useSearchParams();
  const requestedId = params.get(WORKSPACE_PARAM);
  const { phase, open, close } = controller;
  const openId = phase.kind === "open" ? phase.document.workspaceId
    : phase.kind === "review" ? phase.review.document.workspaceId
      : phase.kind === "refused" ? phase.id : null;

  // The address names the open workspace, so reload, back and bookmarks work.
  const lastRequested = useRef<string | null>(null);
  useEffect(() => {
    if (requestedId === lastRequested.current) return;
    lastRequested.current = requestedId;
    if (requestedId === openId) return;
    if (requestedId) open(requestedId);
    else close();
  }, [close, open, openId, requestedId]);

  const show = useCallback((id: string | null, replace = false) => {
    lastRequested.current = id;
    setParams((current) => {
      const next = new URLSearchParams(current);
      if (id) next.set(WORKSPACE_PARAM, id);
      else next.delete(WORKSPACE_PARAM);
      return next;
    }, { replace });
  }, [setParams]);

  const goHome = () => { close(); show(null); };
  if (phase.kind === "open") {
    return <OpenWorkspace key={phase.document.workspaceId} {...{ controller, document: phase.document, shellAccountId, today, show, goHome }} />;
  }
  return (
    <div className="space-y-4">
      <PageHeading title="Panel workspaces" purpose="Arrange linked panels for research and review. A choice in one panel updates the others in its group." />
      {phase.kind === "review"
        ? <RestoreReviewView review={phase.review} onAccept={controller.acceptReview} onCancel={goHome} />
        : (
          <WorkspaceHome
            controller={controller}
            onOpen={(id) => { open(id); show(id); }}
            onCreate={(templateId) => show(controller.create(templateId))}
          />
        )}
    </div>
  );
}

function OpenWorkspace({ controller, document, shellAccountId, today, show, goHome }: {
  controller: PanelWorkspaceController;
  document: PanelWorkspaceDocument;
  shellAccountId: string | null;
  today: string;
  show(id: string | null, replace?: boolean): void;
  goHome(): void;
}) {
  const { edit, stale, dirty } = controller;
  const cache = useRef<PanelContentCache>(new Map());
  const rootRef = useRef<HTMLDivElement>(null);
  const [focusedId, setFocusedId] = useState<string | null>(document.panels[0]?.id ?? null);
  const [dragging, setDragging] = useState<string | null>(null);
  const [picking, setPicking] = useState(false);
  const [contextRequest, setContextRequest] = useState<ContextEditRequest | null>(null);
  const [naming, setNaming] = useState<"copy" | "rename" | "first-save" | null>(null);
  const [changedElsewhere, setChangedElsewhere] = useState(false);
  const [notice, setNotice] = useState<{ tone: "info" | "danger"; text: string; undo?: PanelWorkspaceDocument } | null>(null);
  const [announcement, setAnnouncement] = useState("");
  const pendingFocus = useRef<string | null>(null);

  const panelById = useMemo(() => new Map(document.panels.map((panel) => [panel.id, panel])), [document.panels]);
  const titles = useMemo(() => buildTitles(document.panels), [document.panels]);
  const titleOf = useCallback((panelId: string) => titles.get(panelId) ?? "Panel", [titles]);
  const tabs = listTabs(document.layout);
  const visibleIds = document.maximizedPanelId ? [document.maximizedPanelId] : tabs.filter((entry) => !entry.collapsed).map((entry) => entry.activePanelId);
  const resolved = useMemo(
    () => new Map(document.panels.map((panel) => [panel.id, resolvePanelContext(document, panel, { today, staleIdentities: stale })])),
    [document, stale, today]
  );
  const focused = focusedId ? panelById.get(focusedId) ?? null : null;

  // Moving or closing a panel redraws it, so focus is put back on the panel the user is working with.
  useEffect(() => {
    const target = pendingFocus.current;
    if (!target) return;
    pendingFocus.current = null;
    window.document.getElementById(panelDomId(target))?.focus();
  }, [document]);

  const focusPanel = useCallback((panelId: string) => {
    setFocusedId(panelId);
    window.document.getElementById(panelDomId(panelId))?.focus();
    setAnnouncement(`${titleOf(panelId)} panel`);
  }, [titleOf]);

  const change = useCallback((next: (current: PanelWorkspaceDocument) => PanelWorkspaceDocument, options: { focus?: string | null; say?: string } = {}) => {
    if (options.focus) {
      pendingFocus.current = options.focus;
      setFocusedId(options.focus);
    }
    if (options.say) setAnnouncement(options.say);
    edit(next);
  }, [edit]);

  const closePanel = (panelId: string) => {
    const siblings = findTabsOf(document.layout, panelId)?.panelIds ?? [];
    const next = removePanel(document, panelId);
    const neighbour = siblings.find((id) => id !== panelId) ?? listTabs(next.layout)[0]?.activePanelId ?? null;
    cache.current.delete(panelId);
    change(() => next, { focus: neighbour && findTabsOf(next.layout, neighbour)?.activePanelId, say: `${titleOf(panelId)} closed` });
    if (!neighbour) {
      setFocusedId(null);
      rootRef.current?.focus();
    }
  };

  const add = (type: string, groupId: string | null) => {
    const result = addPanel(document, type, { groupId, besidePanelId: focusedId });
    setPicking(false);
    if (!result.panelId) {
      setNotice({ tone: "danger", text: `A workspace holds at most ${MAX_WORKSPACE_PANELS} panels.` });
      return;
    }
    change(() => result.document, { focus: result.panelId, say: `${findCapability(type)?.title} added` });
  };

  const maximize = (panelId: string) => {
    const restoring = document.maximizedPanelId === panelId;
    change((current) => toggleMaximized(current, panelId), { focus: panelId, say: `${titleOf(panelId)} ${restoring ? "restored" : "maximized"}` });
  };

  const drop = (tabsId: string, zone: DropZone) => {
    if (!dragging) return;
    const panelId = dragging;
    setDragging(null);
    change((current) => (zone === "centre" ? movePanelToTabs(current, panelId, tabsId) : splitPanel(current, panelId, tabsId, zone)), { focus: panelId, say: `${titleOf(panelId)} moved` });
  };

  const menuFor = (panel: PanelInstance): ContextMenuEntry[] => {
    const own = findTabsOf(document.layout, panel.id);
    const others = tabs.filter((entry) => entry.id !== own?.id);
    const title = titleOf(panel.id);
    const index = own?.panelIds.indexOf(panel.id) ?? 0;
    const overridden = Object.keys(panel.overrides).length > 0 || (panel.unresolved?.length ?? 0) > 0;
    return [
      ...document.groups.filter((group) => group.id !== panel.groupId).map((group): ContextMenuEntry => ({
        id: `link-${group.id}`, label: `Link to ${group.name}`,
        onSelect: () => change((current) => setPanelGroup(current, panel.id, group.id), { focus: panel.id, say: `${title} linked to ${group.name}` })
      })),
      {
        id: "link-new", label: "Link to a new group", onSelect: () => {
          const result = addGroup(document);
          if (result.groupId) change(() => setPanelGroup(result.document, panel.id, result.groupId), { focus: panel.id, say: `${title} linked to a new group` });
          else setNotice({ tone: "danger", text: "This workspace already has the most groups it can hold." });
        }
      },
      ...(panel.groupId ? [{
        id: "unlink", label: "Make independent", description: "Keeps what it shows now.",
        onSelect: () => change((current) => setPanelGroup(current, panel.id, null), { focus: panel.id, say: `${title} is independent` })
      }] : []),
      ...(overridden ? [{
        id: "clear-overrides", label: "Remove this panel's own context",
        onSelect: () => change((current) => CONTEXT_DIMENSION_IDS.reduce(
          (next, dimension) => setContextValue(next, { kind: "panel", panelId: panel.id }, dimension, null), current), { focus: panel.id, say: `${title} uses shared context` })
      }] : []),
      { id: "arrange", type: "divider" },
      ...EDGES.map(({ edge, label }): ContextMenuEntry => ({
        id: `split-${edge}`, label, disabled: !own || own.panelIds.length < 2,
        description: own && own.panelIds.length < 2 ? "It is the only tab here." : undefined,
        onSelect: () => { if (own) change((current) => splitPanel(current, panel.id, own.id, edge), { focus: panel.id, say: `${title} moved` }); }
      })),
      ...others.map((entry): ContextMenuEntry => ({
        id: `move-${entry.id}`, label: `Move next to ${titleOf(entry.activePanelId)}`,
        onSelect: () => change((current) => movePanelToTabs(current, panel.id, entry.id), { focus: panel.id, say: `${title} moved` })
      })),
      ...(own && own.panelIds.length > 1 ? [
        { id: "tab-earlier", label: "Move tab earlier", disabled: index === 0, onSelect: () => change((current) => movePanelToTabs(current, panel.id, own.id, index - 1), { focus: panel.id }) },
        { id: "tab-later", label: "Move tab later", disabled: index === own.panelIds.length - 1, onSelect: () => change((current) => movePanelToTabs(current, panel.id, own.id, index + 1), { focus: panel.id }) }
      ] : []),
      { id: "close-divider", type: "divider" },
      { id: "close", label: "Close panel", onSelect: () => closePanel(panel.id) }
    ];
  };

  // --- Saving -------------------------------------------------------------------------

  const report = (outcome: ReturnType<PanelWorkspaceController["save"]>) => {
    setChangedElsewhere(outcome === "changed-elsewhere");
    setNotice(outcome === "saved" || outcome === "changed-elsewhere" ? null : { tone: "danger", text: SAVE_MESSAGES[outcome] });
    if (outcome === "saved") setAnnouncement(`${document.name} saved`);
  };
  const neverSaved = !controller.saved.some((entry) => entry.id === document.workspaceId);
  const save = () => (neverSaved ? setNaming("first-save") : report(controller.save()));
  const submitName = (name: string) => {
    const purpose = naming;
    setNaming(null);
    if (purpose === "copy") {
      const result = controller.saveCopy(name);
      report(result.outcome);
      if (result.outcome === "saved") show(result.id, true);
      return;
    }
    edit((current) => ({ ...current, name }));
    if (purpose === "first-save") setSaveRequested(true);
  };
  // Saving waits for the new name to be part of the document.
  const [saveRequested, setSaveRequested] = useState(false);
  useEffect(() => {
    if (!saveRequested) return;
    setSaveRequested(false);
    report(controller.save());
    // `report` and `controller` are fresh each render; only the request matters.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [saveRequested]);

  const template = findTemplate(document.templateId);
  const reset = () => {
    cache.current.clear();
    change((current) => resetToTemplate(current), { focus: template?.panels[0]?.id, say: `Layout reset to ${template?.name}` });
    setNotice({ tone: "info", text: "Layout reset to the template. The context you chose is kept.", undo: document });
  };

  // --- Keyboard -------------------------------------------------------------------------

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.defaultPrevented) return;
    if (event.key === "F6" && visibleIds.length > 0) {
      event.preventDefault();
      const index = focusedId ? visibleIds.indexOf(focusedId) : -1;
      focusPanel(visibleIds[(index + (event.shiftKey ? -1 : 1) + visibleIds.length) % visibleIds.length]);
    } else if (event.altKey && event.shiftKey && event.code === "KeyM" && focusedId) {
      event.preventDefault();
      maximize(focusedId);
    } else if (event.key === "Escape" && document.maximizedPanelId && rootRef.current?.contains(event.target as Node)) {
      event.preventDefault();
      maximize(document.maximizedPanelId);
    }
  };

  const paletteActions: ScreenPaletteActionSpec[] = [
    { id: "workspace-add-panel", verbLabel: "Add a panel to this workspace", description: document.name, keywords: ["panel", "dock"], run: () => setPicking(true) },
    { id: "workspace-save", verbLabel: "Save this workspace", description: document.name, disabled: !dirty, disabledReason: "Nothing has changed.", run: save },
    { id: "workspace-context", verbLabel: "Set context for this workspace", description: "Instrument, account, dates and more", keywords: ["as of", "account"], run: () => setContextRequest({ dimension: "instrument", panelId: focusedId }) },
    { id: "workspace-reset", verbLabel: "Reset layout to its template", description: template?.name ?? "", disabled: !template, disabledReason: "This workspace did not start from a template.", run: reset },
    ...(focused ? [
      { id: "workspace-maximize", verbLabel: `${document.maximizedPanelId === focused.id ? "Restore" : "Maximize"} ${titleOf(focused.id)}`, description: "Alt+Shift+M", run: () => maximize(focused.id) },
      { id: "workspace-close-panel", verbLabel: `Close ${titleOf(focused.id)}`, description: document.name, run: () => closePanel(focused.id) }
    ] : []),
    ...document.panels.map((panel) => ({
      id: `workspace-go-${panel.id}`, verbLabel: `Go to ${titleOf(panel.id)} panel`, description: document.name, keywords: ["panel", "focus"],
      run: () => change((current) => activatePanel(current, panel.id), { focus: panel.id, say: `${titleOf(panel.id)} panel` })
    })),
    ...PANEL_WORKSPACE_CATALOG.panels.filter((panel) => panel.hosts.includes("browser")).map((panel) => ({
      id: `workspace-add-${panel.id}`, verbLabel: `Add ${panel.title} panel`, description: panel.description, keywords: panel.keywords,
      run: () => add(panel.id, document.groups[0]?.id ?? null)
    }))
  ];
  useScreenPaletteActions("panel-workspace", paletteActions);

  const renderPanel = (panelId: string) => {
    const panel = panelById.get(panelId);
    const context = resolved.get(panelId);
    if (!panel || !context) return null;
    const group = document.groups.find((entry) => entry.id === panel.groupId) ?? null;
    return (
      <PanelFrame
        key={panelId}
        panel={panel.title ? panel : { ...panel, title: titleOf(panelId) }}
        capability={findCapability(panel.type)}
        group={group}
        resolved={context}
        today={today}
        cache={cache.current}
        focused={focusedId === panelId}
        maximized={document.maximizedPanelId === panelId}
        menuItems={menuFor(panel)}
        onFocusPanel={() => setFocusedId(panelId)}
        onToggleMaximized={() => maximize(panelId)}
        onEditContext={(dimension) => setContextRequest({ dimension, panelId })}
        onPublish={(selection) => {
          const followers = followersOf(document, panelId).length;
          change((current) => publishSelection(current, panelId, selection), {
            say: `${Object.entries(selection).map(([dimension, value]) => formatContextValue(dimension as ContextDimension, value)).join(", ")} sent to ${followers} linked ${followers === 1 ? "panel" : "panels"}`
          });
        }}
        onStale={controller.reportStale}
        onDragStart={() => setDragging(panelId)}
        onDragEnd={() => setDragging(null)}
      />
    );
  };

  const moreItems: ContextMenuEntry[] = [
    { id: "copy", label: "Save a copy", onSelect: () => setNaming("copy") },
    { id: "rename", label: "Rename", onSelect: () => setNaming("rename") },
    {
      id: "revert", label: neverSaved ? "Discard this workspace" : "Revert to saved", disabled: !dirty, danger: neverSaved,
      onSelect: () => { cache.current.clear(); controller.revert(); if (neverSaved) show(null); }
    },
    { id: "reset", label: "Reset layout to template", disabled: !template, description: template ? "Keeps the context you chose." : "It did not start from a template.", onSelect: reset }
  ];
  const workspaceContext = CONTEXT_DIMENSION_IDS.filter((dimension) => document.context[dimension] !== undefined || document.unresolved?.includes(dimension));
  const inspectedContext = focused ? resolved.get(focused.id) : undefined;

  return (
    <div ref={rootRef} tabIndex={-1} className="flex min-h-[calc(100vh-11rem)] flex-col gap-2 focus-visible:outline-hidden" onKeyDown={onKeyDown}>
      <PageHeading
        title={document.name}
        actions={(
          <>
            {dirty ? <Badge variant="warning">Unsaved changes</Badge> : null}
            <Button type="button" size="sm" variant="outline" onClick={() => setPicking(true)}><Plus className="h-4 w-4" aria-hidden="true" />Add panel</Button>
            <Button type="button" size="sm" onClick={save} disabled={!dirty}>Save</Button>
            <Button type="button" size="sm" variant="ghost" onClick={goHome}>All workspaces</Button>
            <OverflowMenu label="Workspace options" items={moreItems} />
          </>
        )}
      />
      <div className="flex flex-wrap items-center gap-1 text-xs text-muted-foreground" role="group" aria-label="Workspace context">
        <span>Workspace context:</span>
        {workspaceContext.map((dimension) => (
          <Button key={dimension} type="button" size="sm" variant="ghost" className="h-auto px-1 py-0.5 text-xs" onClick={() => setContextRequest({ dimension, panelId: null })}>
            {dimensionLabel(dimension)}: {document.unresolved?.includes(dimension) ? "choose again" : formatContextValue(dimension, document.context[dimension] ?? null)}
          </Button>
        ))}
        {workspaceContext.length === 0 ? <span>none</span> : null}
        <Button type="button" size="sm" variant="ghost" className="h-auto px-1 py-0.5 text-xs" onClick={() => setContextRequest({ dimension: "asOf", panelId: null })}>Set context</Button>
      </div>
      <p className="sr-only" role="status" aria-live="polite">{announcement}</p>
      {controller.draftAtRisk ? <StatusBanner tone="warning" title="Unsaved changes are not being kept" detail="This browser refused to store them. Save before you leave this page." /> : null}
      {notice ? (
        <div className="flex items-center gap-2">
          <StatusBanner className="flex-1" tone={notice.tone} role={notice.tone === "danger" ? "alert" : "status"} title={notice.text} />
          {notice.undo ? <Button type="button" size="sm" variant="outline" onClick={() => { change(() => notice.undo!, { say: "Reset undone" }); setNotice(null); }}>Undo</Button> : null}
          <Button type="button" size="sm" variant="ghost" onClick={() => setNotice(null)}>Dismiss</Button>
        </div>
      ) : null}
      {changedElsewhere ? (
        <div className="space-y-2">
          <StatusBanner tone="warning" role="alert" title="The saved copy changed on another device" detail="Nothing was saved. Keep both by saving a copy, or replace the other version." />
          <div className="flex gap-2">
            <Button type="button" size="sm" onClick={() => { setChangedElsewhere(false); setNaming("copy"); }}>Save a copy</Button>
            <Button type="button" size="sm" variant="outline" onClick={() => report(controller.save({ replace: true }))}>Replace it</Button>
          </div>
        </div>
      ) : null}
      <div className="flex min-h-0 flex-1 border border-border">
        <div className="min-h-0 min-w-0 flex-1" style={{ height: "calc(100vh - 17rem)", minHeight: "28rem" }} role="group" aria-label={`${document.name} panels`}>
          {document.maximizedPanelId ? renderPanel(document.maximizedPanelId) : document.layout ? (
            <LayoutView
              layout={document.layout}
              titleOf={titleOf}
              renderPanel={renderPanel}
              dragging={dragging}
              onActivate={(panelId) => { setFocusedId(panelId); edit((current) => activatePanel(current, panelId)); }}
              onResize={(path, sizes) => edit((current) => resizeSplit(current, path, sizes))}
              onCollapse={(tabsId, collapsed) => edit((current) => setTabsCollapsed(current, tabsId, collapsed))}
              onDrop={drop}
            />
          ) : (
            <div className="flex h-full flex-col items-center justify-center gap-3 text-sm text-muted-foreground">
              <p>This workspace has no panels.</p>
              <Button type="button" onClick={() => setPicking(true)}>Add panel</Button>
            </div>
          )}
        </div>
        <WorkspaceInspector
          collapsed={document.inspectorCollapsed}
          onToggle={() => edit((current) => ({ ...current, inspectorCollapsed: !current.inspectorCollapsed }))}
          onEditContext={(dimension) => setContextRequest({ dimension, panelId: focusedId })}
          inspected={focused && inspectedContext ? {
            panel: focused,
            title: titleOf(focused.id),
            capability: findCapability(focused.type),
            group: document.groups.find((group) => group.id === focused.groupId) ?? null,
            resolved: inspectedContext,
            followers: followersOf(document, focused.id).map((panel) => titleOf(panel.id))
          } : null}
        />
      </div>
      <p className="text-xs text-muted-foreground">F6 moves between panels. Alt+Shift+M maximizes one. Arrow keys resize a focused divider.</p>

      {picking ? <PanelPickerDialog open document={document} onClose={() => setPicking(false)} onAdd={add} /> : null}
      <ContextDialog
        request={contextRequest}
        document={document}
        titleOf={titleOf}
        today={today}
        shellAccountId={shellAccountId}
        onClose={() => setContextRequest(null)}
        onApply={(target, dimension, value) => {
          setContextRequest(null);
          change((current) => setContextValue(current, target, dimension, value), {
            say: value ? `${dimensionLabel(dimension)} set to ${formatContextValue(dimension, value)}` : `${dimensionLabel(dimension)} cleared`
          });
        }}
      />
      <NameDialog
        open={naming !== null}
        title={naming === "rename" ? "Rename workspace" : naming === "copy" ? "Save a copy" : "Save workspace"}
        action={naming === "rename" ? "Rename" : "Save"}
        initialName={naming === "copy" ? `${document.name} copy`.slice(0, 80) : document.name}
        onClose={() => setNaming(null)}
        onSubmit={submitName}
      />
    </div>
  );
}

const SAVE_MESSAGES: Record<"limit-reached" | "too-large" | "storage-unavailable", string> = {
  "limit-reached": "You have the most saved workspaces this browser can hold. Delete one, then save again.",
  "too-large": "This workspace is too large to save. Close some panels, then save again.",
  "storage-unavailable": "This browser refused to store the workspace, so it was not saved."
};

/** Panel titles, numbered when a workspace holds several of one type. */
function buildTitles(panels: readonly PanelInstance[]): Map<string, string> {
  const base = panels.map((panel) => panelTitle(panel, findCapability(panel.type)));
  return new Map(panels.map((panel, index) => {
    const repeats = base.filter((title) => title === base[index]).length;
    const position = base.slice(0, index + 1).filter((title) => title === base[index]).length;
    return [panel.id, repeats > 1 ? `${base[index]} ${position}` : base[index]];
  }));
}
