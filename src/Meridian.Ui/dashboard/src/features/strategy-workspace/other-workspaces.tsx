import { useCallback, useState, type ReactNode } from "react";
import type { StrategyRunMonitoring } from "@/types";
import { readOnlyReason, useReadOnly } from "./permissions";
import { Link } from "react-router-dom";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Select } from "@/components/ui/select";
import { getStrategyDesignerDraft, getStrategyDesignerDrafts } from "@/lib/api/strategy-designer-quant.api";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import { runMoney, runReturn } from "@/lib/strategy-performance";
import { authoritative, useRecord, verify } from "./resource";
import { history, registry, researchOnly, runRevision, runtime, type RetainedRun } from "./catalog";
import { engineRow, runRow, short, words } from "./library-model";
import { handoff, openStrategy, revisionPatch, runPath, type Selection } from "./navigation";
import { Shell, usePinSelection, useWorkspaceNavigation } from "./shell";
import { Facts, Failure, Stamp, State } from "./common";

function Unavailable({ error, retry }: { error?: string; retry: () => void }) {
  return <div className="space-y-3"><Link className="strategy-link" to={routes.strategyLibrary}>Return to strategy library</Link>
    {error ? <Failure error={error} retry={retry} /> : <p role="status">Reading strategy…</p>}</div>;
}

export function Registered({ strategyId, revision }: Selection) {
  const { params, section, href } = useWorkspaceNavigation();
  const read = useRecord(JSON.stringify([strategyId, revision]), async signal => {
    const matches = (await registry(signal)).filter(item => item.strategyId === strategyId);
    const entry = matches.find(item => !revision || item.version === revision);
    verify(entry);
    return { entry, versions: matches.map(item => item.version) };
  });
  usePinSelection(read.data ? { revision: read.data.entry.version } : null);
  if (!read.data) return <Unavailable error={read.error} retry={read.refresh} />;
  const { entry, versions } = read.data;
  const row = engineRow(entry);
  const target = entry.type === "VisualDesigner" ? routes.strategyDesigner : entry.type === "CoveredCall" ? routes.strategyCoveredCall
    : entry.type === "QuantScript" ? routes.strategyQuantLab : null;
  const action = target ? { label: "Open " + row.route.replace(" template", ""), to: handoff(params, target) }
    : section === "deploy" ? { label: "Review inputs", to: href({ workspace: "rules" }) }
    : { label: "Check compatibility", to: href({ workspace: "deploy" }) };
  return <Shell name={entry.name} id={strategyId} revision={entry.version} revisions={versions} route={row.route}
    lifecycle="Registered" sections={["overview", "rules", "deploy"]} compatibility={row.compatibility}
    inspector={<Facts items={[["Source", entry.source], ["Type", row.type], ["Asset class", row.asset]]} />} action={action} warnings={[]}>
    <section className="strategy-surface p-4 text-sm">
      <h3>{row.type}</h3>
      <p>{entry.description}</p>
      {section === "overview" && <>
        <Facts items={[["Universe", row.symbols], ["Source", entry.source], ["Asset class", row.asset],
          ["Required inputs", entry.requiredDataInputs.length], ["Parameters", entry.parameterSchema.length]]} />
        <Link className="strategy-link" to={href({ workspace: "rules" })}>Inspect registered parameters and data requirements</Link>
      </>}
      {section === "rules" && <>
        <p>The registry describes inputs. Rule editing stays in the strategy’s authoring tool.</p>
        <h3 className="mt-3">Parameters</h3>
        <Facts items={entry.parameterSchema.map(item => [item.name, item.currentValue ?? item.defaultValue])} />
        <h3 className="mt-3">Required inputs</h3>
        <Facts items={entry.requiredDataInputs.map(item => [item.kind, item.description + " · " + words(item.missingDataPolicy)])} />
      </>}
      {section === "deploy" && <h3 className="mt-3">Execution compatibility</h3>}
      <p>Declared modes · {row.compatibility}</p>
      <p>Registry metadata does not establish run eligibility, approval or authorization. Inspect a retained run for deployment history.</p>
      {target && <p>The tool opens separately. Select its template and check the inputs there.</p>}
    </section>
  </Shell>;
}

export function Designer({ strategyId, revision }: Selection) {
  const { params, section } = useWorkspaceNavigation();
  const read = useRecord(JSON.stringify([strategyId, revision]), async signal => {
    const options = authoritative(signal);
    const [doc, drafts] = await Promise.all([getStrategyDesignerDraft(strategyId, options), getStrategyDesignerDrafts(options)]);
    const draft = drafts.find(item => item.documentId === strategyId);
    verify(doc.documentId === strategyId && draft && draft.revision === doc.revision && (!revision || doc.revision === revision));
    return { doc, draft };
  });
  usePinSelection(read.data ? { revision: read.data.doc.revision } : null);
  if (!read.data) return <Unavailable error={read.error} retry={read.refresh} />;
  const { doc, draft } = read.data;
  const action = { label: "Open draft in Designer", to: handoff(params, routes.strategyDesigner, { draft: strategyId }) };
  return <Shell name={doc.name} id={strategyId} revision={doc.revision} revisions={doc.revision ? [doc.revision] : []}
    lifecycle="Draft" route="Designer" sections={draft.retainedStrategyId ? ["overview", "rules", "history", "deploy"] : ["overview", "rules", "deploy"]}
    compatibility="Check template" dataset={doc.datasetReference} action={action}
    warnings={doc.cells.flatMap(cell => cell.disabledReason ? [cell.label + " · " + cell.disabledReason] : [])}
    inspector={<Facts items={[["Version", doc.version], ["Updated", <Stamp value={doc.updatedAt} />], ["Run strategy", draft.retainedStrategyId]]} />}>
    <section className="strategy-surface space-y-3 p-4 text-sm">
      {section === "overview" && <><h3>Saved design</h3><p>{doc.description || "No description saved."}</p>
      <Facts items={[["Universe", doc.universe.join(", ")], ["Validation", draft.validationSummary], ["Dataset", doc.datasetReference]]} />
      <p>{doc.cells.length} cells · {doc.transitions.length} transitions · Updated <Stamp value={doc.updatedAt} /></p>
      <Link className="strategy-link" to={action.to}>Edit or backtest this design</Link></>}
      {section === "rules" && <><h3>Saved design cells</h3>
      <DenseDataTable rows={doc.cells} getRowId={item => item.cellId} ariaLabel="Design cells" emptyText="No cells." columns={[
        { id: "cell", label: "Cell", rowHeader: true, render: item => item.label },
        { id: "kind", label: "Kind", render: item => words(item.kind) },
        { id: "purpose", label: "Purpose", render: item => item.purpose },
        { id: "source", label: "Source", render: item => item.source }
      ]} />
      <DenseDataTable rows={doc.transitions} getRowId={item => item.transitionId} ariaLabel="Design transitions" emptyText="No transitions." columns={[
        { id: "from", label: "From", rowHeader: true, render: item => item.fromCellId },
        { id: "to", label: "To", render: item => item.toCellId },
        { id: "kind", label: "Kind", render: item => words(item.kind) },
        { id: "condition", label: "Condition", render: item => item.condition }
      ]} /></>}
      {section === "deploy" && <><h3>Template compatibility</h3>
        <p>Designer validates the saved document, supported template and account before a backtest. Observation replays confer no deployment authority.</p>
        <Facts items={[["Document validation", draft.validationSummary], ["Technical route", "Check in Designer"],
          ["Promotion", "Review the retained run"], ["Approval", "Unknown"], ["Authorization", "Unknown"], ["Runtime", "Unknown"]]} /></>}
      {section === "history" && <><h3>Retained history</h3><p>The host links runs by design. Inspect the recorded revision on each run.</p></>}
      {draft.retainedStrategyId && (section === "history" || section === "overview") && <p><Link className="strategy-link" to={openStrategy({ source: "history", strategyId: draft.retainedStrategyId }, { workspace: "history" })}>
        Review recent runs across design revisions</Link></p>}
    </section>
  </Shell>;
}

interface Reports {
  deployment: (runId: string, warnings: string[]) => void;
  monitor: (runId: string, observation: StrategyRunMonitoring | null, error: string | null) => void;
}
export type RunTools = (run: RetainedRun, section: "monitor" | "deploy", reports: Reports) => ReactNode;

function useRunReports(run?: RetainedRun) {
  const [review, setReview] = useState<{ id: string; warnings: string[] }>();
  const [last, setLast] = useState<{ id: string; observation: StrategyRunMonitoring | null; error: string | null }>();
  const deployment = useCallback<Reports["deployment"]>((id, warnings) => setReview({ id, warnings }), []);
  const monitor = useCallback<Reports["monitor"]>((id, observation, error) => setLast({ id, observation, error }), []);
  const observed = last?.id === run?.runId && last?.observation?.strategyId === run?.strategyId ? last?.observation : null;
  const warnings = [
    ...review && review.id === run?.runId ? review.warnings : [],
    ...last?.id === run?.runId && last?.error ? [last.error] : [],
    ...observed?.findings.filter(item => item.severity !== "information").map(item => item.summary) ?? []
  ];
  const status = observed?.activity.status;
  const lifecycle = status === "active" ? run?.mode + " running" : status === "paused" ? "Paused"
    : status === "not-loaded" ? "Open · engine unloaded" : status === "ended" ? "Ended" : undefined;
  return { reports: { deployment, monitor }, warnings, observed, lifecycle };
}

export function RunWorkspace({ strategyId, revision, account, tools }: Selection & { account?: string | null; tools: RunTools }) {
  const { params, change, section, href } = useWorkspaceNavigation();
  const selectedRun = params.get("selectedRun");
  const read = useRecord(JSON.stringify([strategyId, account]), async signal =>
    (await history(signal, account, strategyId)).filter(run => run.strategyId === strategyId));
  const readOnly = useReadOnly();
  const runs = read.data ?? [];
  const run = runs.find(item => (!selectedRun || item.runId === selectedRun) && (!revision || runRevision(item) === revision));
  const feedback = useRunReports(run);
  usePinSelection(run ? { selectedRun: run.runId, revision: runRevision(run) } : null);
  if (!read.data) return <Unavailable error={read.error} retry={read.refresh} />;
  const shown = runs.filter(item => run && runRevision(item) === runRevision(run));
  if (!run) return <Unavailable error="No matching run in the selected scope and revision." retry={read.refresh} />;
  const row = runRow(shown);
  const research = researchOnly(run);
  const versions = [...new Set(runs.flatMap(item => runRevision(item) ?? []))];
  const promotion = run.promotion;
  const monitor = run.mode !== "Backtest" && !research;
  const compare = params.get("compare")?.split(",").find(id => id !== run.runId && shown.some(item => item.runId === id));
  const tableRows = section === "history" ? runs : shown;
  const comparison = runPath(params, run.runId, compare ? [run.runId, compare].join(",") : undefined);
  const action = research || section === "monitor" || (!monitor && section === "deploy") ?
    { label: compare ? "Compare results" : "Inspect run", to: comparison } : monitor
    ? { label: "Monitor deployment", to: href({ workspace: "monitor" }) }
    : { label: "Review preparation", to: href({ workspace: "deploy" }) };
  return <Shell name={run.strategyName} id={strategyId} revision={runRevision(run)} revisions={versions} route={row.route}
    lifecycle={feedback.lifecycle ?? runRow([run]).lifecycle} sections={monitor ? ["overview", "history", "deploy", "monitor"] : ["overview", "history", "deploy"]}
    compatibility={row.compatibility} dataset={run.datasetReference ?? run.feedReference} action={action}
    freshness={feedback.observed?.activity.lastMarketEventAt ?? run.paperStatus?.lastMarketEventAt}
    warnings={[...new Set([...feedback.warnings, ...promotion?.requiresReview ? [promotion.reason] : []])]} deployment={research ? undefined : href({ workspace: "deploy" })}
    compare={comparison} evidence={runPath(params, run.runId)}
    inspector={<Facts items={[["Run", run.runId], ["Data identity", run.datasetIdentity], ["Engine", run.engine], ["Reproducibility", run.reproducibility],
      ["Last broker poll", <Stamp value={run.liveStatus?.lastBrokerPollAt} />]]} />}>
    <section className="strategy-surface space-y-3 p-4 text-sm">
      <div className="strategy-toolbar"><h3 className="mr-auto">Run {short(run.runId)} · {run.mode}</h3>
        <State value={feedback.lifecycle ?? runtime(run)} /><Link className="strategy-link" to={runPath(params, run.runId)}>Inspect retained run</Link></div>
      <div className="strategy-run-facts"><Facts items={[["Started", <Stamp value={run.startedAt} />], ["Last activity", <Stamp value={run.lastUpdatedAt} />],
        ["Technical route", research ? "Research only" : "Review artifact in run evidence"],
        ["Promotion state", research ? "Ineligible" : promotion?.state && words(promotion.state)], ["Approval", promotion?.approvalStatus],
        ["Authorization", "Unknown"], ["Recorded status", run.status], ["Review", promotion?.reason], ["Engine checked", <Stamp value={feedback.observed?.asOf} />]]} /></div>
      {section === "deploy" && readOnly && <p>{readOnlyReason}</p>}
      {section === "deploy" && (research ? <p>Builder research cannot enter paper or live deployment.</p> : tools(run, "deploy", feedback.reports))}
      {section === "monitor" && monitor && tools(run, "monitor", feedback.reports)}
      {(section === "overview" || section === "history") && <>
        <p>{section === "history" ? "Showing up to 500 recent runs across revisions, including unknown versions." :
          "Showing the selected revision in up to 500 recent runs. Open History for other versions."}
          {" "}{monitor && "Runtime activity is verified in Monitor."}</p>
        <DenseDataTable rows={tableRows} getRowId={item => item.runId} ariaLabel="Strategy run history" emptyText="No recent runs." columns={[
          { id: "id", label: "Run", rowHeader: true, render: item => <Link className="strategy-link" to={href({ ...revisionPatch(runRevision(item) ?? ""), selectedRun: item.runId })}>{short(item.runId)}</Link> },
          { id: "version", label: "Revision", render: item => short(runRevision(item)) },
          { id: "mode", label: "Mode", render: item => item.mode },
          { id: "status", label: "Recorded status", render: item => item.status },
          { id: "pnl", label: "Net P&L", numeric: true, render: item => runMoney(item.netPnlValue).text },
          { id: "return", label: "Return", numeric: true, render: item => runReturn(item.totalReturnValue, item.totalReturn).text },
          { id: "fills", label: "Fills", numeric: true, render: item => item.fillCount }
        ]} />
        {shown.length > 1 && <div className="strategy-toolbar"><label>Compare with <Select value={compare ?? ""} onChange={e =>
          change({ compare: e.target.value ? [run.runId, e.target.value].join(",") : null, selectedRun: run.runId })}>
          <option value="">Choose run</option>{shown.filter(item => item.runId !== run.runId).map(item =>
            <option key={item.runId} value={item.runId}>{item.runId}</option>)}</Select></label>
          {compare && <Link className="strategy-link" to={comparison}>Compare results</Link>}</div>}
      </>}
    </section>
  </Shell>;
}
