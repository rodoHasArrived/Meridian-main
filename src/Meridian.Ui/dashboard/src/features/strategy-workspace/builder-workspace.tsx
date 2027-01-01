import { useCallback, useEffect, useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import type { StrategyBuilderBacktestResponse, StrategyBuilderSavedDefinition } from "@/types";
import { biasFindings, resultFindings } from "./findings";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import { builderActions, recordingLimit, standalone } from "./builder-actions";
import { useBuilderData } from "./builder-data";
import { Attempts } from "./attempts";
import { Facts, Failure, Stamp } from "./common";
import { Projects, ProjectSwitcher } from "./projects";
import { useResearchEdits, type ResearchEdits } from "./edits";
import { Configure } from "./configure";
import { Overview, RuleSnapshot } from "./overview";
import { Evidence, ExperimentInputs } from "./results";
import { findings, words } from "./library-model";
import { handoff, openStrategy, revisionPatch, type Section } from "./navigation";
import { Shell, readOnlyReason, usePinSelection, useReadOnly, useWorkspaceNavigation } from "./shell";

interface WindowFields { from: string; to: string; benchmarkSymbol: string; workingSetId: string }
export interface BuilderWorkspace {
  saved: StrategyBuilderSavedDefinition;
  section: Section;
  window: WindowFields;
  selectedDay: string | null;
  selectDay: (date: string) => void;
  onResearchChange: () => void;
  onWindowChange: (value: WindowFields) => void;
  report: (dirty: boolean, identity: { definitionId: string; revision: string } | null, run: StrategyBuilderBacktestResponse | null) => void;
}

export type BuilderSlot = (props: BuilderWorkspace) => ReactNode;

interface EditorState {
  dirty: boolean;
  run?: StrategyBuilderBacktestResponse | null;
  id?: string;
  revision?: string;
}

const tools = ["rules", "backtest", "explore", "robustness", "history"];
const available: Section[] = ["overview", "rules", "backtest", "explore", "robustness", "experiments", "history", "deploy", "monitor"];

export function BuilderResearch({ id, builder, edits }: {
  id: string; builder: BuilderSlot; edits: ResearchEdits;
}) {
  const { params, change, section, href } = useWorkspaceNavigation();
  const data = useBuilderData(id, params, edits);
  const { saved, research, current, experiment, revision, project, evidence, entry, retired, attempts } = data;
  const readOnly = useReadOnly() || retired;
  const { draft, configuration, edit, configure, projectKey: key } = useResearchEdits(edits, id, project?.projectId, revision);
  const researchEdits = !!draft || !!configuration;
  const [editor, setEditor] = useState<EditorState>({ dirty: false });
  const [loaded, setLoaded] = useState(false);
  const updated = editor.revision && (editor.id !== id || editor.revision !== revision);
  const resolved = !data.waiting && !data.invalid && !data.failed;
  const canEdit = current && !readOnly && (!updated || editor.dirty) && resolved;
  const interactive = canEdit && !experiment && !updated;
  const inTool = (interactive || (canEdit && section === "rules")) && tools.includes(section);
  useEffect(() => { if (inTool) setLoaded(true); }, [inTool]);
  const report = useCallback<BuilderWorkspace["report"]>((dirty, identity, run) => {
    setEditor(previous => previous.run === run && previous.dirty === dirty && previous.id === identity?.definitionId && previous.revision === identity?.revision
      ? previous : { dirty, run, id: identity?.definitionId, revision: identity?.revision });
  }, []);
  usePinSelection(resolved && !updated ? { revision, projectId: project?.projectId,
    attemptId: attempts.receipt.data?.attemptId, evidenceId: section === "history" ? entry?.record.evidenceId : null } : null);
  useEffect(() => {
    if (updated && !editor.dirty && editor.id && editor.revision) {
      change({ ...revisionPatch(editor.revision), strategyId: editor.id,
        projectId: editor.id === id ? project?.projectId : null, workspace: "rules" });
    }
  }, [updated, editor, id, project?.projectId, change]);
  if (!resolved || !revision || (updated && !editor.dirty)) return <div className="space-y-3">
    <Link className="strategy-link" to={routes.strategyLibrary}>Return to strategy library</Link>
    {data.invalid || data.failed ? <Failure error={data.invalid ?? data.failed!.error!} retry={data.failed?.refresh} />
      : <p role="status">Opening saved strategy…</p>}
    {data.invalid && saved.data && <Link className="strategy-link" to={openStrategy({ source: "builder", strategyId: id })}>Open current definition</Link>}
  </div>;
  const file = research.data;
  const reviewed = current && file?.currentRevision === revision ? file : undefined;
  const result = attempts.result.data;
  const trial = interactive && section === "backtest" ? editor.run : null;
  const reads = [research, data.linked, data.configurations, evidence, data.hypothesis];
  const warnings = [...new Set([
    ...reviewed ? findings(reviewed).map(item => (experiment ? "Builder review · " : "") + item.title + " · " + item.detail) : [],
    ...experiment ? [...experiment.dataset.findings, ...resultFindings(result),
      ...attempts.receipt.data?.failure ? [attempts.receipt.data.failure] : []] : [],
    ...(!experiment || section === "history" ? resultFindings(entry?.record) : []),
    ...trial ? [...trial.warnings ?? [], ...trial.dataQuality?.warnings ?? [], ...biasFindings(trial.biasWarnings)] : [],
    ...file?.unreadableRecords ? [file.unreadableRecords + " unreadable records"] : [],
    ...file && saved.data && file.currentRevision !== saved.data.revision ? ["The saved revision changed. Refresh before editing."] : [],
    ...[...reads, attempts.list, attempts.receipt, attempts.result].flatMap(read => read.error ?? [])
  ])];
  const { action, create, evidence: evidenceLink } = builderActions({
    data, params, section, href, readOnly, interactive, researchEdits, dirty: editor.dirty, warnings: warnings.length
  });
  const window = { from: params.get("researchFrom") ?? "", to: params.get("researchTo") ?? "",
    workingSetId: params.get("dataset") ?? "", benchmarkSymbol: params.get("benchmark") ?? "" };
  const editingInputs = interactive && ["backtest", "explore", "robustness", "experiments"].includes(section);
  const dataset = experiment ? experiment.dataset.workingSetId ?? experiment.dataset.datasetIdentity ?? words(experiment.dataset.status)
    : editingInputs ? window.workingSetId || "Mutable data root"
    : section === "history" && entry ? entry.record.assumptions.workingSetId ?? "Unsealed"
    : window.workingSetId || entry?.record.assumptions.workingSetId;
  const attemptPanel = experiment && project && <Attempts key={experiment.experimentId} experiment={experiment}
    archived={project.archived || retired} attempts={attempts}
    recordingLimit={recordingLimit(experiment, saved.data, editor.dirty || !!updated)} />;
  const native = canEdit && saved.data && (loaded || inTool) && builder({ saved: saved.data, window, report, section: section as Section,
    selectedDay: params.get("timestamp"), selectDay: timestamp => change({ timestamp }), onResearchChange: research.refresh,
    onWindowChange: value => change({ researchFrom: value.from, researchTo: value.to, dataset: value.workingSetId, benchmark: value.benchmarkSymbol }, true) });
  const study = section === "explore" || section === "robustness";
  return <Shell name={data.definition?.name || id} id={id} route="Builder" revision={revision} revisions={data.revisions}
    lifecycle={retired ? "Retired" : "Research only"} compatibility="Research only" sections={available}
    dataset={dataset} freshness={result?.dataReceivedThroughUtc ?? trial?.dataReceivedThroughUtc}
    action={action} warnings={warnings} unsaved={editor.dirty || researchEdits} extra={<ProjectSwitcher data={data} />}
    evidence={evidenceLink} createExperiment={create || undefined} interactive={interactive}
    compare={handoff(params, routes.strategyPromotions)}
    inspector={<Facts items={[["Revision review", reviewed ? words(reviewed.review.outcome) : "Not assessed for this revision"],
      ["Artifact", experiment?.strategyArtifactId], ["Attempt", attempts.receipt.data?.attemptId], ["Result", result?.resultId],
      ["Dataset checked", <Stamp value={experiment?.dataset.verifiedAt} />], ["Definition evidence", entry?.record.evidenceId],
      ["Selected time", <Stamp value={params.get("timestamp")} />], ["Technical execution", "Research only"], ["Approval", "Not applicable"]]} />}>
    {reads.map((read, index) => read.error && <Failure key={index} error={read.error} retry={read.refresh} />)}
    {readOnly && <Callout tone="info" title="Read-only research">{retired ? "The saved definition was deleted. Retained research remains available." : readOnlyReason}</Callout>}
    {updated && editor.dirty && <Callout tone="warning" title="The editor moved to another saved version">
      Save the remaining changes to {editor.id} before continuing. Research still refers to {id} at revision {revision}.
    </Callout>}
    {experiment && canEdit && section === "rules" && <Callout tone="info" title="Editing the saved strategy">
      Rule edits apply to the next saved revision. The selected experiment keeps its original rules and parameters.
    </Callout>}
    {editor.dirty && !updated && <Callout tone="warning" title="Unsaved rules">Interactive tests and studies use editor values. Retained research uses the saved revision.</Callout>}
    {!current && !retired && <Callout tone="info" title="Historical revision">Saved evidence is read-only. Open the current revision to edit or run interactive studies.</Callout>}
    {section === "overview" && <Overview data={data} warnings={warnings} />}
    {section === "experiments" && <div className="strategy-split">
      {!experiment && !readOnly ? <Configure key={key} data={data} draft={configuration} edit={configure} dirty={editor.dirty || !!draft || !!updated} /> :
        <div className="space-y-3 text-sm">{experiment && <ExperimentInputs data={data} />}
          {create && <Link className="strategy-link" to={create}>Configure a new experiment</Link>}</div>}
      <div className="min-w-0 space-y-3"><Projects key={key} data={data} draft={draft} edit={edit} />
        {attemptPanel}</div>
    </div>}
    {section === "backtest" && (attemptPanel || (!interactive && <Evidence data={data} />))}
    {section === "history" && <><div className="strategy-toolbar"><Button size="sm" variant="outline" onClick={research.refresh}>Refresh evidence</Button>
      <Link className="strategy-link text-sm" to={handoff(params, routes.strategyPromotions)}>Compare published runs</Link></div>
      <Evidence data={data} /></>}
    {!canEdit && section === "rules" && <RuleSnapshot data={data} />}
    {study && <div className="strategy-toolbar text-sm">
      {interactive ? <Link className="strategy-link" to={href({ workspace: "backtest" })}>Review interactive backtest inputs</Link> :
        <span>Inspect retained studies for this revision. Interactive studies use the current editor and its own assumptions.</span>}
      {canEdit && experiment && <Link className="strategy-link" to={href(standalone)}>Leave experiment and open interactive studies</Link>}
      <Link className="strategy-link ml-auto" to={handoff(params, routes.strategyQuantLab)}>Open Quant Lab separately</Link>
    </div>}
    {study && !interactive && <Evidence data={data} studies />}
    {section === "deploy" && <section className="strategy-surface p-4 text-sm">
      <h3>Execution compatibility</h3>
      <p>Builder definitions and published Builder results are research only. They cannot be promoted to paper or live trading.</p>
      <Facts items={[["Technical route", "Composed research"], ["Research evidence", reviewed ? words(reviewed.review.outcome) : "Unknown"],
        ["Promotion", "Ineligible"], ["Approval", "Not applicable"], ["Authorization", "Not applicable"], ["Runtime", "No execution route"]]} />
      <p>{reviewed?.review.authority}</p></section>}
    {section === "monitor" && (attemptPanel || <section className="strategy-surface p-4 text-sm"><h3>Research activity</h3>
      <p>Builder has no deployment runtime. Select an experiment to monitor research attempts.</p>
      <Link className="strategy-link" to={href({ workspace: "experiments" })}>Open experiments</Link></section>)}
    {native && <div hidden={!inTool}>
      {native}
    </div>}
  </Shell>;
}
