import { VALUE_STATE_LABELS } from "@/lib/format";
import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { Input } from "@/components/ui/input";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { LocalDateText } from "@/components/ui/local-date-text";
import { treatments, type AccountingRule, type RuleDefinition, type Treatment } from "@/lib/api/statement-accounting.api";
import { StatementPreview } from "./statement-audit";
import { withAttestation } from "@/lib/self-attested";
import type { StatementActions } from "./statement-commands";

const identity = (rule: AccountingRule) => rule.ruleId + "@" + rule.revision;

export function RuleEditor({ workspace, disabledReason, preview, simulate, clearPreview, execute }: StatementActions) {
  const [selected, select] = useState<AccountingRule | null>(null);
  const initial: RuleDefinition = {
    institution: "", transactionType: "", description: "", prefix: false, currency: workspace.currency,
    inflow: true, treatment: "CashInterest", priority: 10, effectiveFrom: "", policyId: workspace.policyId
  };
  const [form, change] = useState(initial);
  const [retireFrom, retire] = useState("");
  const [dirty, markDirty] = useState(false);
  const edit = (values: Partial<RuleDefinition>) => {
    change(current => ({ ...current, ...values }));
    markDirty(true);
    clearPreview();
  };
  const choose = (rule: AccountingRule | null) => {
    select(rule);
    change(rule?.definition ?? initial);
    markDirty(false);
    retire("");
    clearPreview();
  };
  const definition = { ...form, securityId: form.securityId?.trim() || null, effectiveThrough: form.effectiveThrough || null };
  const input = { definition, ruleId: selected?.ruleId };
  const editReason = !form.institution.trim() || !form.description.trim() || !form.transactionType.trim() ||
    !form.effectiveFrom || !Number.isInteger(form.priority) || form.priority < 1 || form.priority > 1000
    ? "Supply all predicates, a start date and priority from 1 to 1000" : undefined;
  const approvalReason = disabledReason || (!workspace.canApprove ? "Controller approval required" : dirty ? "Reselect the saved draft"
    : !workspace.singlePerson && workspace.actor.toLowerCase() === selected?.author.toLowerCase() ? "Another reviewer must approve this rule"
    : !preview?.promotion?.canPromote ? "Run a qualifying historical replay first" : undefined);
  const retirementReason = disabledReason || (!workspace.canApprove ? "Controller approval required"
    : !retireFrom || dirty ? "Select a saved revision and retirement date" : undefined);
  const canEdit = workspace.canManage && workspace.open;
  const saveReason = editReason || disabledReason || (!dirty || !preview ? "Edit and simulate this definition before saving" : undefined);

  return <>
    <DenseDataTable rows={workspace.rules} getRowId={identity} selectedRowId={selected && identity(selected)}
      onRowSelect={choose} getRowSelectAriaLabel={rule => "Inspect " + identity(rule)}
      tableId="statement-accounting-rules" ariaLabel="Classification rule revisions"
      caption="Select a revision to inspect its terms, simulate changes or create a successor."
      emptyText="No rules yet. Record individual decisions to establish replay evidence." maxVisibleRows={10}
      columns={[
        { id: "source", label: "Institution", sortValue: row => row.definition.institution, render: row => row.definition.institution },
        { id: "rule", label: "Rule", rowHeader: true, render: row => row.ruleId.slice(0, 8) + " v" + row.revision },
        { id: "condition", label: "Description", render: row => row.definition.description + (row.definition.prefix ? "…" : "") },
        { id: "target", label: "Treatment", render: row => treatments[row.definition.treatment] },
        { id: "start", label: "Effective from", render: row => <LocalDateText value={row.definition.effectiveFrom} /> },
        { id: "state", label: "State", sortValue: row => row.state, render: row => row.state },
        { id: "review", label: "Approved by", render: row => row.approval ? withAttestation(row.approval.promotedBy, row.approval) : VALUE_STATE_LABELS.unavailable }
      ]} />
    <div className="flex flex-wrap items-center gap-3">
      <h4 className="break-all font-semibold">{selected ? "Rule " + identity(selected) : "New rule"}</h4>
      {selected && <Button type="button" size="sm" variant="outline" onClick={() => choose(null)}>Start a new rule</Button>}
    </div>
    {selected && <p className="break-words">By {selected.author} · {selected.reason} · Evidence {selected.evidenceId}
      {selected.retiredFrom && <> · Inactive from <LocalDateText value={selected.retiredFrom} /></>}</p>}
    <div className="grid items-end gap-3 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4">
      <label className="text-xs font-semibold">Institution<Input maxLength={128} value={form.institution} onChange={e => edit({ institution: e.target.value })} /></label>
      <label className="text-xs font-semibold">Source type<Input value={form.transactionType} maxLength={80} onChange={e => edit({ transactionType: e.target.value })} /></label>
      <label className="text-xs font-semibold">Match description<Select value={form.prefix ? "prefix" : "exact"} onChange={e => edit({ prefix: e.target.value === "prefix" })}>
        <option value="exact">Exactly</option><option value="prefix">Starts with</option>
      </Select></label>
      <label className="text-xs font-semibold">Description<Input value={form.description} maxLength={256} onChange={e => edit({ description: e.target.value })} /></label>
      <label className="text-xs font-semibold">Cash direction · {workspace.currency}<Select value={form.inflow ? "in" : "out"} onChange={e => edit({ inflow: e.target.value === "in" })}>
        <option value="in">Inflow</option><option value="out">Outflow</option>
      </Select></label>
      <label className="text-xs font-semibold">Accounting treatment<Select value={form.treatment} onChange={e => edit({ treatment: e.target.value as Treatment })}>
        {Object.entries(treatments).map(([id, name]) => <option key={id} value={id}>{name}</option>)}
      </Select></label>
      <label className="text-xs font-semibold">Priority · 1 to 1000<Input type="number" min={1} max={1000} value={form.priority || ""}
        onChange={e => edit({ priority: Number(e.target.value) })} /></label>
      <label className="text-xs font-semibold">Security ID, optional<Input value={form.securityId ?? ""} onChange={e => edit({ securityId: e.target.value })} /></label>
      <label className="text-xs font-semibold">Effective from<Input type="date" value={form.effectiveFrom} onChange={e => edit({ effectiveFrom: e.target.value })} /></label>
      <label className="text-xs font-semibold">Through, inclusive<Input type="date" value={form.effectiveThrough ?? ""} onChange={e => edit({ effectiveThrough: e.target.value })} /></label>
    </div>
    <p className="text-muted-foreground">Simulation checks this period. Approval also checks retained account decisions{workspace.singlePerson
      ? ". Approving your own rule labels it self-attested." : " and requires an independent reviewer."}</p>
    <div className="flex flex-wrap items-end gap-2">
      <Button type="button" size="sm" variant="outline" disabled={!!editReason} disabledReason={editReason}
        onClick={() => simulate(input)}>Simulate rule</Button>
      {canEdit && <Button type="button" size="sm" disabled={!!saveReason} disabledReason={saveReason}
        onClick={() => execute({ ...input, action: "SaveRule" })}>{selected ? "Create new revision" : "Save draft rule"}</Button>}
      {canEdit && selected?.state === "Draft" && <Button type="button" size="sm" variant="outline" disabled={!!approvalReason}
        disabledReason={approvalReason} onClick={() => execute({ action: "ApproveRule", ruleId: selected.ruleId, ruleRevision: selected.revision })}>Approve saved revision</Button>}
      {canEdit && selected && ["Approved", "Draft"].includes(selected.state) && <>
        <label className="text-xs font-semibold">Inactive from<Input type="date" value={retireFrom} onChange={event => retire(event.target.value)} /></label>
        <Button type="button" size="sm" variant="outline" disabled={!!retirementReason} disabledReason={retirementReason}
          onClick={() => execute({ action: "RetireRule", ruleId: selected.ruleId, ruleRevision: selected.revision, retireFrom })}>Retire revision</Button>
      </>}
    </div>
    {preview && <StatementPreview preview={preview} />}
  </>;
}
