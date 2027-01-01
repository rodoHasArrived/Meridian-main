import { useState } from "react";
import { Link } from "react-router-dom";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import { Library, initialOptions } from "./library";
import { BuilderResearch } from "./builder-workspace";
import { Designer, Registered, RunWorkspace, type RunTools } from "./other-workspaces";
import type { BuilderSlot } from "./builder-slot";
import type { ResearchEdits } from "./edits";
import { StrategyReadOnly } from "./permissions";
import { WorkspaceLocation, useWorkspaceNavigation } from "./shell";
import "./workspace.css";

interface WorkspaceProps {
  account?: string | null;
  edits: ResearchEdits;
  resume: () => void;
  builder: BuilderSlot;
  tools: RunTools;
}

export default function StrategyWorkspace({ readOnly, ...props }: WorkspaceProps & { readOnly?: boolean }) {
  return <StrategyReadOnly.Provider value={!!readOnly}><WorkspaceLocation><Selection {...props} /></WorkspaceLocation></StrategyReadOnly.Provider>;
}

function Selection({ account, resume, builder, tools, edits }: WorkspaceProps) {
  const { params } = useWorkspaceNavigation();
  const [options, update] = useState(initialOptions);
  const source = params.get("source");
  const strategyId = params.get("strategyId");
  const revision = params.get("revision") ?? undefined;
  if (!source && !strategyId) return <Library account={account} resume={resume} options={options} update={update} />;
  if (strategyId) {
    const key = JSON.stringify([source, strategyId, revision]);
    switch (source) {
      case "builder": return <BuilderResearch key={key} id={strategyId} builder={builder} edits={edits} />;
      case "designer": return <Designer key={key} source={source} strategyId={strategyId} revision={revision} />;
      case "engine": return <Registered key={key} source={source} strategyId={strategyId} revision={revision} />;
      case "history": return <RunWorkspace key={key} source={source} strategyId={strategyId} revision={revision} account={account} tools={tools} />;
    }
  }
  return <p role="alert">Invalid strategy link. <Link className="strategy-link" to={routes.strategyLibrary}>Open library</Link></p>;
}
