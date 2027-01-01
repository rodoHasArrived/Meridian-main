import type { ConfigurationDraft } from "./edits";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { getResearchWorkingSets } from "@/lib/api/research-working-sets.api";
import { authoritative, useRecord, verify } from "./resource";
import { createResearchExperiment } from "@/lib/api/research-projects.api";
import type { ResearchExperimentCreate } from "@/types";
import type { BuilderData } from "./builder-data";
import { useCommand } from "./command";
import { Failure } from "./common";
import { experimentPatch } from "./navigation";
import { useWorkspaceNavigation } from "./shell";

const costs = {
  maxParticipationRate: "Participation (fraction)", slippageBasisPoints: "Slippage (bp)",
  commissionPerShare: "Commission per share (USD)", commissionMinimum: "Minimum commission (USD)"
} as const;

const defaults: ConfigurationDraft = {
  cash: "100000", overrides: {},
  fees: { maxParticipationRate: "0.1", slippageBasisPoints: "5", commissionPerShare: "0.005", commissionMinimum: "1" }
};

export function Configure({ data, dirty, draft, edit }: {
  data: BuilderData; dirty: boolean; draft?: ConfigurationDraft; edit: (value?: ConfigurationDraft) => void;
}) {
  const { project, current, revision, entry, saved, definition } = data;
  const { params, change } = useWorkspaceNavigation();
  const command = useCommand(JSON.stringify([project?.projectId, revision, current ? null : entry?.record.evidenceId]));
  const { overrides, cash, fees } = draft ?? defaults;
  const update = (patch: Partial<ConfigurationDraft>) => edit({ overrides, cash, fees, ...patch });
  const sets = useRecord(current ? data.id : null, signal => getResearchWorkingSets(authoritative(signal)));
  const available = sets.data?.workingSets.filter(row => row.isActive) ?? [];
  const from = params.get("researchFrom") ?? "";
  const to = params.get("researchTo") ?? "";
  const benchmark = params.get("benchmark") ?? "";
  const dataset = params.get("dataset") ?? "";
  const reason = !project ? "Create or select a research project first." : project.archived ? "Choose an active project to create an experiment."
    : dirty ? "Save or discard edits before using the saved revision."
    : current && dataset && !available.some(row => row.workingSetId === dataset)
      ? "Select an active working set or explicitly choose the mutable data root."
    : !current && !entry?.record.backtest ? "Select retained backtest evidence to create a historical experiment." : "";
  function create() {
    if (reason || !project || !revision) return;
    const base = { expectedProjectRevision: project.revision, definitionId: saved.data!.definitionId, definitionRevision: revision };
    const request: ResearchExperimentCreate = current ? {
      ...base, assumptions: { from, to, initialCash: Number(cash), workingSetId: dataset.trim() || null,
        benchmarkSymbol: benchmark.trim().toUpperCase() || null, corporateActions: "SecurityMaster", useStoredDividends: true,
        maxParticipationRate: Number(fees.maxParticipationRate), slippageBasisPoints: Number(fees.slippageBasisPoints),
        commissionPerShare: Number(fees.commissionPerShare), commissionMinimum: Number(fees.commissionMinimum) },
      parameterOverrides: Object.fromEntries(Object.entries(overrides).map(([key, value]) => [key, Number(value)]))
    } : { ...base, sourceEvidenceId: entry!.record.evidenceId };
    void command.run(async signal => {
      const result = await createResearchExperiment(project.projectId, request, { signal });
      verify(result.projectId === project.projectId && result.projectRevision === project.revision &&
        result.definitionId === data.id && result.definitionRevision === revision && result.experimentId);
      return result;
    }, result => {
      edit();
      data.configurations.refresh();
      change(experimentPatch(result));
    });
  }
  return <form className="strategy-surface space-y-3 p-3 text-sm" onSubmit={e => { e.preventDefault(); create(); }}>
    <h3>New experiment</h3>
    {reason && <p>{reason}</p>}
    {current ? <fieldset className="space-y-2" disabled={command.pending || !project || project.archived || dirty}>
      <FormRow label="From"><Input type="date" required value={from} max={to} onChange={e => change({ researchFrom: e.target.value }, true)} /></FormRow>
      <FormRow label="Through"><Input type="date" required min={from} value={to} onChange={e => change({ researchTo: e.target.value }, true)} /></FormRow>
      <FormRow label="Data basis" hint="The host verifies coverage and integrity before a run.">
        <Select value={dataset} onChange={e => change({ dataset: e.target.value }, true)}>
          <option value="">Live data root · mutable</option>
          {available.map(row => <option key={row.workingSetId} value={row.workingSetId}>{row.name} · {row.from} – {row.to}</option>)}
          {dataset && !available.some(row => row.workingSetId === dataset) && <option value={dataset}>Check working set · {dataset}</option>}
        </Select>
      </FormRow>
      {sets.error && <Failure error={sets.error} retry={sets.refresh} />}
      {sets.data && !sets.data.complete && <p>Some working sets could not be read.</p>}
      <FormRow label="Benchmark symbol"><Input value={benchmark} onChange={e => change({ benchmark: e.target.value }, true)} /></FormRow>
      <FormRow label="Initial cash (USD)"><Input type="number" step="any" required min="0.01" value={cash} onChange={e => update({ cash: e.target.value })} /></FormRow>
      {Object.entries(definition?.parameters ?? {}).map(([name, value]) =>
        <FormRow label={name} key={name}><Input type="number" required step="any" value={overrides[name] ?? String(value)}
          onChange={e => update({ overrides: { ...overrides, [name]: e.target.value } })} /></FormRow>)}
      <details><summary>Costs and participation</summary>
        {(Object.keys(costs) as Array<keyof typeof costs>).map(field => <FormRow key={field} label={costs[field]}
          hint={field === "maxParticipationRate" ? "Enter 0 to remove the participation cap." : undefined}>
          <Input type="number" required step="any" min={0} max={field === "maxParticipationRate" ? 1 : undefined} value={fees[field]}
            onChange={e => update({ fees: { ...fees, [field]: e.target.value } })} />
        </FormRow>)}
      </details>
      <p className="text-xs text-muted-foreground">Security Master actions and stored dividends. Review costs before creating the experiment.</p>
    </fieldset> : <p>Reproduction only. Keep the exact assumptions and rules from {entry?.record.evidenceId ?? "a retained backtest"}.</p>}
    {draft && <Button type="button" variant="outline" size="sm" disabled={command.pending} onClick={() => edit()}>Reset costs and parameters</Button>}
    <Button type="submit" disabled={!!reason} disabledReason={reason || undefined} busy={command.pending}>Create experiment</Button>
    {command.error && <Failure error={command.error} retry={data.linked.refresh} />}
  </form>;
}
