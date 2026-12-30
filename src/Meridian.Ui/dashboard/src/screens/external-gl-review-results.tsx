import { useEffect, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Checkbox } from "@/components/ui/checkbox";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { TextArea } from "@/components/ui/text-area";
import type { Bridge, PeriodReview, ReviewApi, ReviewLine, ReviewWorkspace, Run, Transfer, Variance, Verification } from "@/lib/api/external-gl-review.api";
import { formatMoney, formatTimestamp, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import type { RunAction } from "./external-gl-review";

const present = (code: string) => code.replace(/([a-z])([A-Z])/g, "$1 $2");
const money = (raw: string | null) => raw == null ? VALUE_STATE_LABELS.unavailable
  : formatMoney(raw, { currency: null, decimals: Math.max(2, raw.split(".")[1]?.length ?? 0) });
type Context = { api: ReviewApi; update: RunAction };

function Account({ row, currency }: { row: Variance; currency: string }) {
  const aggregate = Boolean(row.group) || row.meridianAccounts.length > 1;
  const agreement = aggregate ? "Aggregate agreement only" : row.meridianAccounts.length === 1 ? "Individual account agreement" : "Matched";
  const rows: { label: string; bridge: Bridge }[] = [
    ...(row.group?.contributions ?? []).flatMap(part => part.balance
      ? [{ label: "Contribution · " + part.meridianAccount, bridge: part.balance }] : []),
    { label: row.group ? "Combined Meridian" : "Meridian", bridge: row.meridian }, { label: "Provider", bridge: row.provider },
    { label: "Provider less Meridian", bridge: row.difference }
  ];
  return <details className="min-w-0 border-b border-border py-2" open={!row.isMatched}>
    <summary className="cursor-pointer break-words">
      {row.externalAccountName} · {row.externalAccountId} · {row.isMatched ? agreement : "Review required"} · Closing difference {money(row.difference.closing)} {currency}
    </summary>
    <div className="mt-2 min-w-0 space-y-2">
      {aggregate && <p>Only the combined balance is compared. Offsetting differences between individual accounts can remain undetected.</p>}
      {row.group && <p>{row.group.definition.reportingPurpose} · {row.group.definition.members.join(", ")}</p>}
      {row.group?.contributions.filter(p => !p.balance).map(p => <p key={p.meridianAccount}>Missing balance · {p.meridianAccount}</p>)}
      {row.issues.length > 0 && <p>{row.issues.map(present).join(" · ")}</p>}
      {row.firstObserved && <p>First observed {row.firstObserved}</p>}
      <DenseDataTable ariaLabel={"Opening and movement for " + row.externalAccountName} rows={rows} getRowId={r => r.label}
        tableClassName="min-w-[640px]" emptyText="No comparable data" columns={[
          { id: "source", label: "Source", rowHeader: true, render: r => r.label },
          { id: "open", label: "Opening", render: r => money(r.bridge.opening) },
          { id: "debit", label: "Debits", render: r => money(r.bridge.debit) },
          { id: "credit", label: "Credits", render: r => money(r.bridge.credit) },
          { id: "close", label: "Closing", render: r => money(r.bridge.closing) },
          { id: "residual", label: "Unexplained", render: r => money(r.bridge.unexplained) }
        ]}/>
      <p>Meridian accounts · {row.meridianAccounts.join(", ") || "Unmapped"}</p>
      <p className="break-all">Meridian journals · {row.meridianJournalIds.join(", ") || "None"}</p>
      <p className="break-all">Provider journals · {row.externalJournalIds.join(", ") || "None"}</p>
    </div>
  </details>;
}

function JournalLines({ lines }: { lines: ReviewLine[] }) {
  return <DenseDataTable ariaLabel="Journal lines selected for review" rows={lines} getRowId={l => l.lineId}
    tableClassName="min-w-[640px]" emptyText="No posted lines" columns={[
      { id: "meridian", label: "Meridian account", rowHeader: true, render: l => l.meridianAccount },
      { id: "provider", label: "Provider account", render: l => l.externalAccountId ?? "Unmapped" },
      { id: "debit", label: "Debit", render: l => money(l.debit) },
      { id: "credit", label: "Credit", render: l => money(l.credit) },
      { id: "dimensions", label: "Dimensions", render: l => Object.entries(l.dimensions).map(([key,value]) => key + " = " + value).join(", ") || "None" }
    ]}/>;
}

function PeriodResult({ api, runId, row, update, canCertify }: Context & {
  runId: string; row: PeriodReview; canCertify: boolean;
}) {
  const [chosen, setChosen] = useState<string[]>([]);
  const [evidence, setEvidence] = useState("");
  const links = evidence.split(/\r?\n/).map(item => item.trim()).filter(Boolean);
  const result = row.comparison;
  const journalLines = new Map<string, ReviewLine[]>();
  for (const line of result?.ledgerActivity ?? []) {
    const lines = journalLines.get(line.journalId) ?? [];
    lines.push(line); journalLines.set(line.journalId, lines);
  }
  const grouped = new Set(result?.accounts.filter(a => a.group).map(a => a.externalAccountId));
  const eligible = (lines: ReviewLine[]) => lines.every(l => l.externalAccountId && !grouped.has(l.externalAccountId));
  const allowTransfer = canCertify && result && !result.isReconciled && result.issues.length === 0
    && [...journalLines.values()].some(eligible)
    && result.accounts.every(a => a.group ? a.isMatched : a.issues.every(issue => issue === "OffsettingGrossActivity"));
  return <section className="min-w-0 space-y-3 rounded-md border border-border p-3" aria-label={"Review " + row.label}>
    <div className="flex flex-wrap items-center gap-2">
      <h4 className="font-semibold">{row.label}</h4>
      <Badge variant={result?.isReconciled ? "success" : "warning"}>
        {result ? result.isReconciled ? "Reconciled" : "Review differences" : present(row.status)}
      </Badge>
      <span>{row.attempts} {row.attempts === 1 ? "attempt" : "attempts"}</span>
    </div>
    {row.recovery && <StatusBanner tone="warning" title={row.recovery}/>}
    {result && <>
      <p>{row.accountingBasis} {present(result.balanceBasis)} · {result.currency} · Signed balances use debit less credit.</p>
      {result.issues.length > 0 && <StatusBanner tone="warning" title={result.issues.map(present).join(" · ")}/>}
      {result.accounts.map(account => <Account key={account.externalAccountId} row={account} currency={result.currency}/>)}
      <details>
        <summary className="cursor-pointer">Source revisions and {pluralizeCount(journalLines.size, "posted journal")}</summary>
        <div className="my-2 space-y-1 break-all text-xs">
          <p>Import {row.importRevisionId}</p>
          {row.openingImportRevisionId && <p>Opening import {row.openingImportRevisionId}</p>}
          <p>Mapping {row.policyId}</p><p>Ledger {row.ledgerRevision}</p><p>Comparison {row.comparisonHash}</p>
        </div>
        {[...journalLines].map(([id, lines]) => <div key={id} className="my-3 space-y-1">
          {allowTransfer && eligible(lines) ? <Checkbox checked={chosen.includes(id)} onCheckedChange={checked => setChosen(old =>
            checked ? [...old,id] : old.filter(item => item !== id))} label={<span className="break-all">{lines[0]?.date} · {id}</span>}/>
            : <p className="break-all">{lines[0]?.date} · {id}</p>}
          <JournalLines lines={lines}/>
        </div>)}
        {allowTransfer && <div className="space-y-2">
          <p>Select whole journals that explain all differences. An independent reviewer must approve the file before download.</p>
          <FormRow label="Evidence references, one per line" labelFor={"evidence-" + row.selection.periodId}>
            <TextArea id={"evidence-" + row.selection.periodId} value={evidence} onChange={e => setEvidence(e.target.value)}/>
          </FormRow>
          <Button type="button" disabled={!chosen.length || !links.length} onClick={() => void update(
            () => api.prepare(runId, row.selection.periodId, chosen, links), "Transfer prepared for independent review.")}>
            Prepare reviewed CSV
          </Button>
        </div>}
      </details>
    </>}
  </section>;
}

function downloadReview(run: Run) {
  const url = URL.createObjectURL(new Blob([JSON.stringify(run, null, 2)], { type: "application/json" }));
  const link = document.createElement("a");
  link.href = url;
  link.download = "reconciliation-" + run.runId + ".json";
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

export function ReviewResults({ api, run, update, canCertify }: Context & { run: Run; canCertify: boolean }) {
  return <div className="min-w-0 space-y-3">
    <p>{present(run.status)} · {formatTimestamp(run.createdAtUtc)} · {run.requestedBy}</p>
    {run.periods.some(p => p.comparison) && <Button type="button" variant="outline" onClick={() => downloadReview(run)}>
      Download reconciliation evidence (JSON)
    </Button>}
    {run.status !== "Completed" && <Button type="button" variant="outline" onClick={() => void update(
      () => api.resume(run.runId), "Review resumed. Completed periods retained their source revisions.")}>Resume unfinished periods</Button>}
    {run.periods.map(row => <PeriodResult key={row.selection.periodId} api={api} runId={run.runId} row={row}
      update={update} canCertify={canCertify}/>)}
  </div>;
}

function VerificationList({ history }: { history: Verification[] }) {
  return <>{history.map(result => <div key={result.importRevisionId + result.verifiedAtUtc} className="space-y-1">
    <p>{formatTimestamp(result.verifiedAtUtc)} · {result.verifiedBy} · {present(result.status)} ·
      {result.trialBalanceReconciled ? " Balances reconciled" : " Balance review required"}</p>
    {result.journals.map(j => <p key={j.journalId} className="break-all">
      {j.reference} · {present(j.status)} · {j.observedLines}/{j.expectedLines} lines · {j.providerJournalIds.join(", ") || "No provider journal"}
    </p>)}
  </div>)}</>;
}

function TransferReview({ api, workspace, update, transfer }: Context & { workspace: ReviewWorkspace; transfer: Transfer }) {
  const [approval, setApproval] = useState("");
  const [revision, setRevision] = useState("");
  const [inspect, setInspect] = useState(false);
  const [history, setHistory] = useState<Verification[] | null>(null);
  const [failed, setFailed] = useState(false);
  const period = workspace.periods.find(p => p.periodId === transfer.periodId);
  const imports = workspace.history.revisions.filter(r => r.kind === "Import" && r.revisionId !== transfer.sourceRevisionId
    && period != null && r.periodStart === period.startDate && r.periodEnd === period.endDate);
  const id = transfer.packageId;
  useEffect(() => {
    if (!inspect) return;
    const controller = new AbortController();
    void api.verificationHistory(id, controller.signal).then(rows => {
      if (!controller.signal.aborted) setHistory(rows);
    }).catch(() => { if (!controller.signal.aborted) setFailed(true); });
    return () => controller.abort();
  }, [api, id, inspect, transfer.verification?.importRevisionId]);

  return <details className="min-w-0 rounded-md border border-border p-3">
    <summary className="cursor-pointer">{period?.label} · {pluralizeCount(transfer.documents.length, "journal")} · {present(transfer.status)} · {transfer.preparedBy}</summary>
    <div className="mt-3 space-y-2">
      <p>{transfer.format} · {transfer.currency} · Debit {money(transfer.debits)} · Credit {money(transfer.credits)}</p>
      <p className="break-all text-xs">File digest {transfer.fileHash}</p>
      <p className="break-all">Evidence · {transfer.evidenceLinks.join(", ")}</p>
      {transfer.documents.map(doc => <div key={doc.journalId}>
        <p className="break-all">{doc.accountingDate} · {doc.reference} · {doc.journalId}</p>
        <JournalLines lines={doc.lines}/>
      </div>)}
      {transfer.approvedBy && <p>Approved by {transfer.approvedBy} · {transfer.approvalReference}</p>}
      {workspace.canCertify && transfer.status === "PendingApproval" && <>
        <FormRow label="Independent transfer approval reference" labelFor={"transfer-" + id}>
          <Input id={"transfer-" + id} maxLength={512} value={approval} onChange={e => setApproval(e.target.value)}/>
        </FormRow>
        <Button type="button" disabled={!approval.trim()} onClick={() => void update(
          () => api.approve(id, transfer.fileHash, approval.trim()), "Transfer approved for download.")}>Approve this file</Button>
      </>}
      {workspace.canCertify && transfer.status === "Approved" && <p>
        <a href={api.download(id)} download className="font-medium text-primary underline">Download approved CSV</a>
        {" "}Keep the exact journal references in the provider, then re-import the period.
      </p>}
      {transfer.approvedBy && <>
        <FormRow label="Post-approval import" labelFor={"reimport-" + id}>
          <Select id={"reimport-" + id} placeholder="Select the latest new import" value={revision} onChange={e => setRevision(e.target.value)}>
            {imports.map(r => <option key={r.revisionId} value={r.revisionId}>Revision {r.sequence} · {formatTimestamp(r.recordedAtUtc)}</option>)}
          </Select>
        </FormRow>
        <Button type="button" disabled={!revision || !imports.some(r => r.revisionId === revision)} onClick={() => void update(
          () => api.verify(id, revision), "Verification recorded. Compare the same revision before close.")}>Verify re-import</Button>
      </>}
      {transfer.verification && <>
        <VerificationList history={[transfer.verification]}/>
        <Button type="button" variant="outline" onClick={() => { setFailed(false); setInspect(old => !old); }}>
          {inspect ? "Hide verification history" : "Show verification history"}
        </Button>
        {inspect && (failed ? <StatusBanner tone="danger" title="Verification history unavailable."/> :
          history ? <VerificationList history={history.slice(1)}/> : <p role="status">Loading previous checks…</p>)}
      </>}
    </div>
  </details>;
}

export function ReviewTransfers({ api, workspace, update }: Context & { workspace: ReviewWorkspace }) {
  return <section aria-label="Controlled transfers" className="min-w-0 space-y-2">
    <h3 className="font-semibold">Reviewed CSV transfers</h3>
    {workspace.transfers.map(transfer => <TransferReview key={transfer.packageId} api={api} workspace={workspace} transfer={transfer} update={update}/>)}
  </section>;
}
