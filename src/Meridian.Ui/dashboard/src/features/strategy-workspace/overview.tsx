import { useState } from "react";
import { Link, useNavigate } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { FormRow } from "@/components/ui/form";
import { Select } from "@/components/ui/select";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { saveStrategyBuilderDefinition } from "@/lib/api/strategy-builder.api";
import type { BuilderData } from "./builder-data";
import { Facts, Stamp, Failure } from "./common";
import { useCommand } from "./command";
import { Findings, useWorkspaceNavigation } from "./shell";
import { useReadOnly } from "./permissions";
import { Assumptions, Metrics, StudyResult } from "./results";
import { short } from "./library-model";
import { openStrategy } from "./navigation";
import { verify } from "./resource";

export function Duplicate({ data }: { data: BuilderData }) {
  const navigate = useNavigate();
  const command = useCommand(data.revision!);
  const [name, setName] = useState("");
  const [id, setId] = useState("");
  const definition = data.definition;
  if (useReadOnly() || data.retired || !definition) return null;
  return <details className="strategy-surface p-3 text-sm">
    <summary>Duplicate strategy</summary>
    <form className="mt-3 space-y-2" onSubmit={e => {
      e.preventDefault();
      void command.run(async signal => {
        const { saved } = await saveStrategyBuilderDefinition({ definitionId: id.trim(), definition: { ...definition, name: name.trim() } }, { signal });
        verify(saved.definitionId === id.trim() && saved.revision);
        return saved;
      }, saved => { void navigate(openStrategy({ source: "builder", strategyId: saved.definitionId, revision: saved.revision })); });
    }}>
      <p>Copy saved rules and parameters only. Research and deployment history remain with the original.</p>
      <FormRow label="New identifier"><Input required pattern={".*\\S.*"} value={id} onChange={e => setId(e.target.value)} /></FormRow>
      <FormRow label="New strategy name"><Input required pattern={".*\\S.*"} value={name} onChange={e => setName(e.target.value)} /></FormRow>
      <Button type="submit" size="sm" busy={command.pending}>Save copy</Button>
      {command.error && <Failure error={command.error} />}
    </form>
  </details>;
}

export function RuleSnapshot({ data }: { data: BuilderData }) {
  const definition = data.definition;
  if (!definition) return <p>No rules retained with this revision. Only recorded assumptions are available.</p>;
  return <section className="strategy-surface space-y-2 p-4 text-sm"><h3>Saved rules · {short(data.revision)}</h3>
    <DenseDataTable ariaLabel="Saved entry and exit rules" rows={definition.rules} getRowId={rule => rule.name}
      emptyText="No trade rules. Inspect allocations and rebalances below." columns={[
        { id: "rule", label: "Rule", rowHeader: true, render: rule => rule.name },
        { id: "entry", label: "Entry", render: rule => rule.entry },
        { id: "exit", label: "Exit", render: rule => rule.exits.map(exit => exit.when).join(", ") || "None" },
        { id: "size", label: "Notional", render: rule => rule.notional }
      ]} />
    <details><summary>Complete saved definition</summary><pre className="overflow-auto whitespace-pre-wrap text-xs">{JSON.stringify(definition, null, 2)}</pre></details>
  </section>;
}

export function Overview({ data, warnings }: { data: BuilderData; warnings: string[] }) {
  const { params, href, change } = useWorkspaceNavigation();
  const { definition, thesis, current, research, project, experiment, entry, hypothesis, attempts } = data;
  const readOnly = useReadOnly() || data.retired;
  const instruments = experiment?.universe ?? definition?.instruments.map(item => item.symbol) ?? [];
  const selected = params.get("instrument");
  const assumptions = experiment?.assumptions ?? entry?.record.assumptions;
  const projectSnapshot = experiment ? hypothesis.data : project;
  const changes = current ? research.data?.review.changesSinceSupersededRevision : undefined;
  const result = entry?.record;
  return <div className="strategy-split">
    <div className="space-y-3">
      <section className="strategy-surface p-3 text-sm"><h3>Instruments</h3>
        {instruments.length ? <Select aria-label="Selected instrument" value={selected ?? ""} onChange={e => change({ instrument: e.target.value })}>
          <option value="">All instruments</option>{instruments.map(symbol => <option key={symbol}>{symbol}</option>)}
        </Select> : <p>Unknown universe</p>}
        <p className="mt-2">{selected && instruments.includes(selected) ? selected : instruments.join(", ")}</p>
        {definition?.instruments.filter(item => !selected || item.symbol === selected).map(item =>
          <p key={item.alias}>{item.alias} · {item.symbol}</p>)}
      </section>
      <section className="strategy-surface p-3"><h3>{experiment ? "Effective parameters" : "Saved parameters"}</h3>
        <Facts items={Object.entries(experiment?.parameters ?? definition?.parameters ?? {})} />
        <Link className="strategy-link text-sm" to={href({ workspace: "rules" })}>{current && !readOnly ? "Edit rules" : "Inspect saved rules"}</Link>
      </section>
      {assumptions && <section className="strategy-surface p-3"><h3>{experiment ? "Experiment inputs" : "Evidence inputs"}</h3><Assumptions value={assumptions} /></section>}
      <Duplicate data={data} />
    </div>
    <div className="min-w-0 space-y-3 text-sm">
      <section className="strategy-surface space-y-2 p-4">
        <h3>Strategy and hypothesis</h3>
        <p>{definition?.description || "No description retained for this revision."}</p>
        {thesis && <Facts items={[["Rationale", thesis.rationale], ["Expected edge", thesis.expectedEdge],
          ["Falsification", thesis.falsificationCriterion], ["Benchmark", thesis.benchmark], ["Horizon", thesis.horizon]]} />}
        {projectSnapshot && <p>
          <strong className="block">{projectSnapshot.name} · {experiment ? "experiment snapshot" : "current project"} v{projectSnapshot.revision}</strong>
          {projectSnapshot.hypothesis || "No project hypothesis recorded."}
        </p>}
        {!thesis && !projectSnapshot && <p>No linked hypothesis available.</p>}
        <Link className="strategy-link" to={href({ workspace: "experiments" })}>{project || readOnly ? "Review project and experiments" : "Create research project"}</Link>
      </section>
      <section className="strategy-surface space-y-3 p-4">
        {experiment ? <>
          <h3>Experiment results · {short(experiment.experimentId)}</h3>
          {[attempts.list, attempts.receipt, attempts.result].map((read, index) => read.error &&
            <Failure key={index} error={read.error} retry={read.refresh} />)}
          {attempts.receipt.data && <p>Attempt {short(attempts.receipt.data.attemptId)} · {attempts.receipt.data.status}
            {" · "}<Stamp value={attempts.receipt.data.submittedAt} /></p>}
          {attempts.list.loading || attempts.receipt.loading || attempts.result.loading ? <p role="status">Reading experiment…</p> :
            !attempts.list.error && !attempts.receipt.error && !attempts.result.error && <Metrics result={attempts.result.data?.backtest} currency={experiment.currency} />}
          {attempts.result.data && <p>Result · {attempts.result.data.resultId}</p>}
          {attempts.result.data && attempts.receipt.data?.kind === "Backtest" &&
            <p className="text-muted-foreground">This result belongs to the experiment. Builder review uses backtests recorded in strategy history.</p>}
          <Link className="strategy-link" to={href({ workspace: "experiments" })}>Inspect experiment attempts and results</Link>
        </> : <>
          <div className="strategy-toolbar"><h3 className="mr-auto">{params.has("evidenceId") ? "Selected evidence" : "Retained research"}</h3>
            {result && <span>{result.kind} · <Stamp value={result.recordedAt} /></span>}</div>
          {research.loading ? <p role="status">Reading retained evidence…</p> :
            result && !result.backtest ? <StudyResult record={result} /> : !research.error && <Metrics result={result?.backtest} />}
          {result && <p className="text-xs text-muted-foreground">Amounts use the stored prices’ currency. The record supplies no currency code.</p>}
          {result && <Link className="strategy-link" to={href({ workspace: "history", evidenceId: result.evidenceId })}>Inspect evidence {short(result.evidenceId)}</Link>}
        </>}
      </section>
      <section className="strategy-surface p-4"><h3>Findings and changes</h3>
        <Findings items={warnings} />
        {changes?.map((item, i) => <p key={i}>{item.area} · {item.detail}</p>)}
        {current && <p className="mt-2">Saved <Stamp value={data.saved.data?.updatedAt} /> · {data.saved.data?.updatedBy}</p>}
        {definition && <p>Price policy · {definition.data.requireFreshPrices ? "Fresh prices required" : "Stale prices permitted"} · maximum {definition.data.maxStaleDays} days</p>}
        <Link className="strategy-link" to={href({ workspace: "deploy" })}>Review execution compatibility</Link>
      </section>
      <RuleSnapshot data={data} />
    </div>
  </div>;
}
