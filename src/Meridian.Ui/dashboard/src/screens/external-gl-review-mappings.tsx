import { useState } from "react";
import { Checkbox } from "@/components/ui/checkbox";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { DatePicker } from "@/components/ui/date-picker";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import type { PolicyDraft, ReviewScope, ReviewApi, ReviewWorkspace, RetainedEvidence, ReviewPolicy } from "@/lib/api/external-gl-review.api";
import type { RunAction } from "./external-gl-review";

type Props = { api: ReviewApi; scope: ReviewScope; workspace: ReviewWorkspace; selected: RetainedEvidence | null; update: RunAction };
type Dimension = { source: string; value: string; target: string; mapped: string };
const emptyAccount = () => ({ meridianAccount: "", externalAccountId: "" });
const sourceOptions = { costCenterId: "Cost center", portfolioId: "Portfolio", projectId: "Project",
  counterpartyId: "Counterparty", investorId: "Investor", entityId: "Entity", fundId: "Fund" };

function MappingVersion({ policy, api, canCertify, update }: {
  policy: ReviewPolicy; api: ReviewApi; canCertify: boolean; update: RunAction;
}) {
  const [approval, setApproval] = useState("");
  const profile = policy.profile;
  return <details className="rounded-md border border-border px-3 py-2">
    <summary className="cursor-pointer break-words">
      {profile.displayName} · {policy.effectiveFrom} – {policy.effectiveThrough} · {profile.certificationState}
      {policy.requiredForClose && <> · Required for close</>}
    </summary>
    <div className="mt-3 space-y-2">
      <p>Prepared by {policy.preparedBy} · {policy.currency} · {policy.basis}</p>
      <p className="break-all text-xs">Chart revision {policy.chartRevisionId}</p>
      <p className="break-all text-xs">Connection {policy.connectionId}</p>
      <ul className="list-inside list-disc">
        {Object.entries(profile.accountMappings).map(([account, target]) => <li key={account}>{account} → {target}</li>)}
        {profile.dimensionMappings.map(row => <li key={row.profileId}>{row.displayName} → {Object.entries(row.externalDimensions.externalGlDimensions ?? {})
          .map(([k,v]) => k + " = " + v).join(", ")}</li>)}
      </ul>
      {policy.groups?.map(g => <p key={g.externalAccountId} className="break-words">
        {g.reportingPurpose} · {g.members.join(", ")} ({g.meridianAccountType}) → {g.externalAccountId} ({g.providerAccountType})
        {" · "}{g.balanceSign} · {g.currencyTreatment}. Certification covers these terms for aggregate review only.
      </p>)}
      {policy.certifiedBy && <p>Reviewed by {policy.certifiedBy} · {policy.approvalEvidence}</p>}
      {profile.certificationState === "Draft" && canCertify && <>
        <FormRow label="Independent mapping approval reference" labelFor={"approval-" + policy.policyId}>
          <Input id={"approval-" + policy.policyId} value={approval} maxLength={256} onChange={e => setApproval(e.target.value)}/>
        </FormRow>
        <Button type="button" disabled={!approval.trim()} onClick={() => void update(
          () => api.certify(policy.policyId, approval.trim()), "Mapping certified for its effective dates.")}>Certify mapping</Button>
      </>}
    </div>
  </details>;
}

export function ReviewMappings({ api, scope, workspace, selected, update }: Props) {
  return <section aria-label="Review mappings" className="min-w-0 space-y-3">
    <h3 className="font-semibold">Account and dimension mappings</h3>
    {workspace.policies.map(p => <MappingVersion key={p.policyId} api={api} policy={p} update={update} canCertify={workspace.canCertify}/>)}
    {!workspace.policies.length && <p>Comparisons need a mapping certified by a second operator for the entire period.</p>}
    {workspace.canCertify && (selected?.import
      ? <MappingEditor key={selected.revision.revisionId} selected={selected} workspace={workspace} scope={scope} api={api} update={update}/>
      : <p className="text-muted-foreground">Inspect a retained import to prepare a mapping from its chart.</p>)}
  </section>;
}

function MappingEditor({ api, scope, workspace, selected, update }: Props & { selected: RetainedEvidence }) {
  const [name, setName] = useState("");
  const [from, setFrom] = useState(selected.revision.periodStart ?? "");
  const [through, setThrough] = useState(selected.revision.periodEnd ?? "");
  const [required, setRequired] = useState(false);
  const [replacement, setReplacement] = useState("");
  const [accounts, setAccounts] = useState([emptyAccount()]);
  const [purposes, setPurposes] = useState<Record<string, string>>({});
  const [dimensions, setDimensions] = useState<Dimension[]>([]);
  const active = workspace.policies.filter(p => p.profile.certificationState === "Certified");
  const prior = active.find(p => p.policyId === replacement);
  const coverage = selected.import?.summary?.journalCoverage;
  const verified = Boolean(coverage?.source) && !/(?:-fixture$|^trial-balance-file$)/i.test(scope.providerId);
  const chart = selected.import?.chartAccounts.filter(a => a.isActive) ?? [];
  const counts = new Map<string, number>();
  for (const { externalAccountId: id } of accounts) counts.set(id, (counts.get(id) ?? 0) + 1);
  const groups = chart.filter(a => (counts.get(a.externalAccountId) ?? 0) > 1)
    .map(({ externalAccountId }) => ({ externalAccountId, reportingPurpose: purposes[externalAccountId]?.trim() ?? "" }));
  const complete = groups.every(g => g.reportingPurpose) && accounts.every(r => r.meridianAccount.trim() && chart.some(a => a.externalAccountId === r.externalAccountId))
    && dimensions.every(r => r.value.trim() && r.target.trim() && r.mapped.trim());
  const duplicate = new Set(accounts.map(r => r.meridianAccount.trim().toLowerCase())).size !== accounts.length;
  const overlap = active.some(p => p !== prior && from <= p.effectiveThrough && through >= p.effectiveFrom);

  function save() {
    const rules: PolicyDraft["dimensions"] = dimensions.map((r, index) => ({
      profileId: "review-" + (index + 1), displayName: r.source + " = " + r.value.trim(), providerId: scope.providerId,
      meridianDimensions: { [r.source]: r.value.trim() }, externalDimensions: { externalGlDimensions: { [r.target.trim()]: r.mapped.trim() } }
    }));
    void update(() => api.draft({ chartRevisionId: selected.revision.revisionId, effectiveFrom: from, effectiveThrough: through,
      displayName: name.trim(), requiredForClose: required, accounts, groups, dimensions: rules, supersedesId: replacement || null }),
    "Mapping draft saved. A different operator must review and certify it.");
  }

  return <details className="min-w-0 rounded-md border border-border p-3">
    <summary className="cursor-pointer font-medium">Prepare a mapping from import {selected.revision.sequence}</summary>
    <div className="mt-3 space-y-3">
      <FormGrid>
        <FormRow label="Mapping name" labelFor="review-map-name">
          <Input id="review-map-name" maxLength={256} value={name} onChange={e => setName(e.target.value)}/>
        </FormRow>
        <FormRow label="Version to replace" labelFor="review-replace">
          <Select id="review-replace" value={replacement} onChange={e => {
            const target = active.find(p => p.policyId === e.target.value);
            setReplacement(e.target.value);
            if (!target) return;
            setFrom(target.effectiveFrom); setThrough(target.effectiveThrough); setRequired(target.requiredForClose);
            setPurposes(Object.fromEntries((target.groups ?? []).map(g => [g.externalAccountId, g.reportingPurpose])));
            setAccounts(Object.entries(target.profile.accountMappings).map(([meridianAccount, externalAccountId]) => ({ meridianAccount, externalAccountId })));
          }}>
            <option value="">New effective dates</option>
            {active.map(p => <option key={p.policyId} value={p.policyId}>{p.profile.displayName} · {p.effectiveFrom} – {p.effectiveThrough}</option>)}
          </Select>
        </FormRow>
        <DatePicker label="Effective from" value={from} disabled={Boolean(prior)} onChange={setFrom}/>
        <DatePicker label="Effective through" value={through} disabled={Boolean(prior)} onChange={setThrough}/>
      </FormGrid>
      <Checkbox checked={required} disabled={!verified || prior?.requiredForClose} onCheckedChange={setRequired}
        label="Require reconciliation before closing this book"/>
      {!verified && <p className="text-muted-foreground">A complete ledger import from a connected company is required for close and transfers.</p>}
      {prior && prior.profile.dimensionMappings.length > 0 && <StatusBanner tone="warning" title="Review all prior dimensions and re-enter them for the replacement chart."/>}
      {overlap && <StatusBanner tone="warning" title="These dates overlap a certified version. Select that version to replace it."/>}
      <p className="text-muted-foreground">Map each Meridian account once. Multiple accounts may roll into one provider balance.</p>
      {accounts.map((row, i) => <div key={i} className="grid gap-2 md:grid-cols-[1fr_1fr_auto]">
        <Input aria-label={"Meridian account " + (i + 1)} placeholder="Meridian account name" value={row.meridianAccount}
          onChange={e => setAccounts(old => old.map((a, j) => j === i ? { ...a, meridianAccount: e.target.value } : a))}/>
        <Select aria-label={"Provider account " + (i + 1)} placeholder="Choose provider account" value={row.externalAccountId}
          onChange={e => setAccounts(old => old.map((a, j) => j === i ? { ...a, externalAccountId: e.target.value } : a))}>
          {chart.map(account => <option key={account.externalAccountId} value={account.externalAccountId}>
            {account.accountCode} · {account.displayName} · {account.accountType} · {account.currency}</option>)}
        </Select>
        <Button type="button" variant="outline" disabled={accounts.length < 2} onClick={() => setAccounts(old => old.filter((_, j) => j !== i))}>Remove account</Button>
      </div>)}
      {groups.map(({ externalAccountId: id }) => <div key={id} className="space-y-1">
        <p>Aggregate only · {accounts.filter(a => a.externalAccountId === id).map(a => a.meridianAccount).join(", ")} → {id}.
          All members must match the provider classification. Debit less credit, book currency only. Journals containing these accounts cannot be transferred.</p>
        <FormRow label={"Reporting purpose for " + id} labelFor={"purpose-" + id}>
          <Input id={"purpose-" + id} maxLength={256} value={purposes[id] ?? ""}
            onChange={e => setPurposes(old => ({ ...old, [id]: e.target.value }))}/>
        </FormRow>
      </div>)}
      {duplicate && <StatusBanner role="alert" tone="danger" title="Each Meridian account needs one unique mapping."/>}
      {dimensions.map((row, i) => {
        const change = (key: keyof Dimension, value: string) => setDimensions(old => old.map((d,j) => j === i ? { ...d, [key]: value } : d));
        return <div key={i} className="grid gap-2 sm:grid-cols-2 lg:grid-cols-4">
          <Select aria-label={"Dimension " + (i + 1)} value={row.source} onChange={e => change("source", e.target.value)}>
            {Object.entries(sourceOptions).map(([key,label]) => <option key={key} value={key}>{label}</option>)}
          </Select>
          <Input aria-label={"Meridian value " + (i + 1)} placeholder="Meridian value" value={row.value} onChange={e => change("value", e.target.value)}/>
          <Input aria-label={"Provider dimension " + (i + 1)} placeholder="Provider dimension" value={row.target} onChange={e => change("target", e.target.value)}/>
          <Input aria-label={"Provider value " + (i + 1)} placeholder="Provider value" value={row.mapped} onChange={e => change("mapped", e.target.value)}/>
          <Button type="button" variant="outline" onClick={() => setDimensions(old => old.filter((_,j) => i !== j))}>Remove dimension</Button>
        </div>;
      })}
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" variant="outline" onClick={() => setAccounts(old => [...old, emptyAccount()])}>Add account</Button>
        <Button type="button" variant="outline" onClick={() => setDimensions(old => [...old, { source: "costCenterId", value: "", target: "", mapped: "" }])}>Add dimension</Button>
        <Button type="button" disabled={!complete || duplicate || overlap || (required && !verified) || !name.trim() || !from || !through || through < from
          || Boolean(prior?.profile.dimensionMappings.length && !dimensions.length)} onClick={save}>Save mapping draft</Button>
        <Badge variant="outline">Review only</Badge>
      </div>
    </div>
  </details>;
}
