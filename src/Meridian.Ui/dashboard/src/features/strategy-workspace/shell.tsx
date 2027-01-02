import { createContext, startTransition, useCallback, useContext, useEffect, useLayoutEffect, useOptimistic, useRef, useState, type ReactNode } from "react";
import { Link, useLocation, useNavigate, useSearchParams } from "react-router-dom";
import { ArrowLeft, PanelRight, X } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { Drawer, DrawerBody } from "@/components/ui/drawer";
import { useScreenPaletteActions } from "@/components/meridian/command-palette.actions";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import { Facts, Stamp, State } from "./common";
import { short } from "./library-model";
import { revisionPatch, sections, workspaceSearch, type ContextPatch, type Section } from "./navigation";

// The host owns permissions. A known refusal suppresses write affordances. Older hosts
// without named permissions still enforce every read and write at their endpoints.
export const StrategyReadOnly = createContext(false);
export const useReadOnly = () => useContext(StrategyReadOnly);
export const readOnlyReason = "This operator can inspect research. Managing strategies requires the Manage strategies permission.";

function useRouteSelection() {
  const [location, set] = useSearchParams();
  // BrowserRouter commits URL changes in a transition. Publish edits to the controls
  // and their links together so a fast second gesture cannot restore the old selection.
  const [params, show] = useOptimistic(location);
  const section = params.get("workspace") ?? "overview";
  const href = (patch: ContextPatch) => routes.strategyLibrary + "?" + workspaceSearch(params, patch);
  const change = useCallback((patch: ContextPatch, replace = false) => {
    // Retain the shell's own scope on internal transitions, including Back and Forward.
    const next = new URLSearchParams(params);
    for (const [key, value] of Object.entries(patch)) {
      if (value) next.set(key, value);
      else next.delete(key);
    }
    if (next.toString() === params.toString()) return;
    startTransition(() => {
      show(next);
      void set(next, { replace });
    });
  }, [params, set, show]);
  return { params, section, href, change };
}

const WorkspaceNavigation = createContext<ReturnType<typeof useRouteSelection> | null>(null);

export function WorkspaceLocation({ children }: { children: ReactNode }) {
  return <WorkspaceNavigation.Provider value={useRouteSelection()}>{children}</WorkspaceNavigation.Provider>;
}

export function useWorkspaceNavigation() {
  const navigation = useContext(WorkspaceNavigation);
  if (!navigation) throw new Error("Strategy navigation must be used inside the workspace.");
  return navigation;
}

// A link with no explicit defaults should become stable once they resolve. A new run
// arriving, or a different project sorting first, must not rewrite the investigation.
export function usePinSelection(patch: ContextPatch | null) {
  const { params, change } = useWorkspaceNavigation();
  const { key } = useLocation();
  useLayoutEffect(() => {
    // BrowserRouter updates the history entry before React commits a transition.
    // A late default for the prior entry must never replace a newer navigation.
    const currentKey = window.history.state?.key;
    if (!patch || (currentKey && currentKey !== key)) return;
    const missing = Object.entries(patch).filter(([key, value]) => value && !params.has(key));
    if (missing.length) change(Object.fromEntries(missing), true);
  }, [change, key, params, patch]);
}

const commands: Partial<Record<Section, string>> = {
  backtest: "Inspect backtest", experiments: "Inspect experiments", history: "Inspect research history",
  deploy: "Review compatibility", rules: "Inspect strategy rules", robustness: "Open research studies", monitor: "Monitor activity"
};

export function Shell({ name, id, revision, revisions, route, lifecycle, sections: available, children,
  compatibility, dataset, freshness, warnings, inspector, action, unsaved, extra, evidence, compare, deployment, createExperiment, interactive }: {
  name: string; id: string; revision?: string | null; revisions: string[]; route: string; lifecycle: string;
  sections: Section[]; children: ReactNode; compatibility: string; dataset?: string | null; freshness?: string | null;
  warnings: string[]; inspector: ReactNode; action: { label: string; to: string }; unsaved?: boolean; extra?: ReactNode;
  evidence?: string; compare?: string; deployment?: string; createExperiment?: string; interactive?: boolean;
}) {
  const { params, section, change, href } = useWorkspaceNavigation();
  const navigate = useNavigate();
  const readOnly = useReadOnly();
  const experiment = route === "Builder" ? params.get("experimentId") : null;
  const surface = useRef<HTMLElement>(null);
  // The same workbench scrolls every section. A previous chart offset can hide
  // the new section's controls behind the sticky strategy header.
  useLayoutEffect(() => {
    const viewport = surface.current?.closest(".workbench-scroll");
    if (viewport) viewport.scrollTop = 0;
  }, [id, revision, route, section]);
  const inspectorTrigger = useRef<HTMLButtonElement>(null);
  const aside = useRef<HTMLElement>(null);
  const inspecting = params.get("inspector");
  const [compact, setCompact] = useState(() => window.innerWidth < 1600);
  useEffect(() => {
    const resize = () => setCompact(window.innerWidth < 1600);
    window.addEventListener("resize", resize);
    return () => window.removeEventListener("resize", resize);
  }, []);
  useEffect(() => {
    if (!unsaved) return;
    const warn = (event: BeforeUnloadEvent) => { event.preventDefault(); event.returnValue = true; };
    window.addEventListener("beforeunload", warn);
    return () => window.removeEventListener("beforeunload", warn);
  }, [unsaved]);
  const links = available.map(key => ({ key, to: href({ workspace: key }) }));
  useScreenPaletteActions("selected-strategy", [
    ...links.map(({ key, to }) => ({ label: key === "backtest" && interactive ? "Run current strategy" : commands[key] ?? sections[key], to })),
    { label: "Create experiment", to: readOnly ? undefined : createExperiment },
    { label: "Inspect selected evidence", to: evidence }, { label: "Compare results", to: compare },
    { label: "Open deployment preparation", to: deployment },
    { label: "Open strategy library", to: routes.strategyLibrary },
    { label: "Create strategy", to: readOnly ? undefined : routes.strategyBuilder }
  ].flatMap(({ label, to }) => to ? [{
    id: "workspace-" + label, verbLabel: label, description: name + " · " + short(revision),
    run: () => { void navigate(to); }
  }] : []));
  function close() {
    change({ inspector: null });
    if (!compact) inspectorTrigger.current?.focus();
  }
  useEffect(() => {
    if (!compact && inspecting) aside.current?.focus();
  }, [compact, inspecting]);
  const details = <div className="space-y-4 text-sm">
    <div className="strategy-toolbar">
      <Button size="sm" variant="outline" aria-pressed={inspecting === "metadata"} onClick={() => change({ inspector: "metadata" }, true)}>Details</Button>
      <Button size="sm" variant="outline" aria-pressed={inspecting === "findings"} onClick={() => change({ inspector: "findings" }, true)}>Findings ({warnings.length})</Button>
    </div>
    {inspecting === "findings" ? <>
      <Findings items={warnings} />
      {warnings.length > 0 && <div className="strategy-toolbar">
        {available.includes("history") && <Link className="strategy-link" to={href({ workspace: "history", inspector: null })}>Inspect history</Link>}
        {interactive && <Link className="strategy-link" to={href({ workspace: "robustness", inspector: null })}>Review studies</Link>}
        {deployment && <Link className="strategy-link" to={href({ workspace: "deploy", inspector: null })}>Review deployment drafts</Link>}
      </div>}
    </> : <>
      <Facts items={[["Identifier", id], ["Revision", revision], ["Dataset", dataset], ["Experiment", experiment ?? "None selected"],
        ["Compatibility", compatibility], ["Freshness", freshness]]} />{inspector}
    </>}
  </div>;
  const supported = links.some(link => link.key === section);
  return <section ref={surface} className="strategy-workspace" aria-label="Strategy workspace">
    <header className="strategy-header">
      <div className="strategy-toolbar">
        <Link className="strategy-link inline-flex items-center gap-1 text-sm" to={routes.strategyLibrary}><ArrowLeft size={15} aria-hidden="true" />Library</Link>
        <h2 className="mr-auto min-w-0 text-lg font-semibold">{name}</h2>
        <span className="text-xs" title={id}>{short(id)}</span>
        <div className="max-w-full"><Select value={revision ?? ""} aria-label="Strategy revision"
          title={revisions.length < 2 && revision ? "Only available revision · " + revision : revision ?? "No revision recorded for this selection"}
          disabled={revision ? revisions.length < 2 : !revisions.length} onChange={e => change(revisionPatch(e.target.value))}>
          {!revision && <option value="">Revision unknown</option>}
          {revisions.map((value, index) => <option key={value} value={value}>
            {index === 0 && route === "Builder" && lifecycle !== "Retired" ? "Saved" : "Revision"} · {short(value)}
          </option>)}
        </Select></div>
        <Button size="sm" asChild><Link to={action.to}>{action.label}</Link></Button>
        <Button ref={inspectorTrigger} size="sm" variant="outline" aria-expanded={!!inspecting} onClick={() => change({ inspector: inspecting ? null : "metadata" })}>
          <PanelRight size={15} aria-hidden="true" />Inspector</Button>
      </div>
      <div className="strategy-toolbar mt-2 text-xs">
        <State value={lifecycle} /><span>{route}</span><strong role="status">{unsaved ? "Unsaved edits" : "Saved"}</strong>
        <span title={dataset ?? undefined}>Data · {dataset ? short(dataset) : "Unselected"}</span>
        <span title={experiment ?? undefined}>Experiment · {experiment ? short(experiment) : "None"}</span>
        <span>Freshness · <Stamp value={freshness} /></span>
        {compatibility !== lifecycle && <span>Compatibility · {compatibility}</span>}
        <button className="strategy-link ml-auto" onClick={() => change({ inspector: "findings" })}>{warnings.length} {warnings.length === 1 ? "warning" : "warnings"}</button>
      </div>
      {extra}
      <nav aria-label="Strategy sections" className="strategy-sections">
        {links.map(({ key, to }) => <Link key={key} to={to} aria-current={key === section ? "page" : undefined}>{sections[key]}</Link>)}
      </nav>
    </header>
    <div className="strategy-body">
      <div className="min-w-0 flex-1 space-y-3">
        {supported ? children : <p>This section is unavailable for the selected source. <Link className="strategy-link" to={href({ workspace: "overview" })}>Open overview</Link></p>}
      </div>
      {!compact && inspecting && <aside ref={aside} tabIndex={-1} onKeyDown={event => {
        if (event.key === "Escape") { event.preventDefault(); close(); }
      }} className="strategy-surface w-80 shrink-0 p-3" aria-label="Strategy inspector">
        <Button variant="outline" size="sm" className="float-right" aria-label="Close inspector" onClick={close}><X size={15} /></Button>{details}
      </aside>}
    </div>
    <Drawer open={compact && !!inspecting} title="Strategy inspector" onClose={close}><DrawerBody>{details}</DrawerBody></Drawer>
  </section>;
}

export function Findings({ items }: { items: string[] }) {
  return items.length ? <ul className="list-disc space-y-1 pl-5 text-sm">{items.map((item, index) => <li key={index}>{item}</li>)}</ul>
    : <p className="text-sm text-muted-foreground">No findings reported in the available records.</p>;
}
