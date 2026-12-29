import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { useEffect, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { PanelSurface } from "@/components/ui/panel-surface";
import { Select } from "@/components/ui/select";
import { listStatementInbox, type StatementInboxView } from "@/lib/api/statement-inbox.api";
import { getReconciliationStatementRun } from "@/lib/api/security-master.api";
import { formatTimestamp } from "@/lib/format";
import { workstationRouteWithQuery } from "@/lib/workspace";
import type { StatementImportAccount, StatementRunSummary } from "@/types";
import type { StatementImportPanelViewModel } from "./statement-import-panel.view-model";

export function StatementInbox({ viewModel: vm }: { viewModel: StatementImportPanelViewModel }) {
  const [search] = useSearchParams();
  const [accountId, setAccountId] = useState(search.get("inboxAccount") ?? "");
  const eligible = vm.accounts.filter(a => a.supportsInbox);
  const account = eligible.find(a => a.accountId === accountId);
  const current = vm.selectedFile && "deliveryId" in vm.selectedFile ? vm.selectedFile : undefined;
  const [refresh, setRefresh] = useState(0);
  if (!accountId && !vm.loading && eligible.length === 0) return null;
  return (
    <PanelSurface className="flex flex-col gap-2 p-4" aria-label="Statement inbox">
      <div className="flex flex-wrap items-center gap-3">
        <h3 className="text-sm font-semibold">Statement inbox</h3>
        <Select aria-label="Inbox account" value={accountId} disabled={vm.loading || Boolean(current)}
          onChange={e => setAccountId(e.target.value)} className="max-w-sm">
          <option value="">Choose an account for scheduled files or REST statements</option>
          {eligible.map(a => <option key={a.accountId} value={a.accountId}>{a.institution} · {a.accountCode}</option>)}
        </Select>
        {account && <Button size="sm" variant="outline" onClick={() => setRefresh(n => n + 1)}>Refresh inbox</Button>}
        {current && <Button size="sm" variant="outline" onClick={() => vm.selectFile(null)}>Clear delivery</Button>}
      </div>
      {current?.recovery && <p role="status" className="text-sm">
        A previous submission has no confirmed receipt. Verify the original period and decisions below before retrying.
      </p>}
      {account && <Deliveries key={[account.accountId, refresh, vm.commitResult?.runId].join("-")} account={account}
        requested={search.get("delivery")} current={current?.deliveryId} select={vm.selectDelivery} />}
      {!account && !vm.loading && accountId && <p role="alert">This account is unavailable in the current scope.</p>}
    </PanelSurface>
  );
}

function Deliveries({ account, requested, current, select }: {
  account: StatementImportAccount;
  requested: string | null;
  current?: string;
  select: StatementImportPanelViewModel["selectDelivery"];
}) {
  const [view, setView] = useState<StatementInboxView>();
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    const controller = new AbortController();
    void listStatementInbox(account.accountId, controller.signal).then(items => {
      if (!controller.signal.aborted) setView(items);
    }).catch(() => { if (!controller.signal.aborted) setFailed(true); });
    return () => controller.abort();
  }, [account.accountId]);
  if (failed) return <p role="alert">Cannot read this inbox. Check account access and statement services, then refresh.</p>;
  if (!view) return <p role="status">Checking for deliveries…</p>;
  const items = requested ? [...view.items].sort((a, b) => Number(b.id === requested) - Number(a.id === requested)) : view.items;
  return <>
    {view.schedules.map(s => <p key={s.schedule} className="text-xs text-muted-foreground">
      {s.schedule} · {s.owner} · {formatTimestamp(s.checkedAt)} · {s.outcome}
    </p>)}
    {requested && !items.some(i => i.id === requested) && <p role="alert">The requested delivery is unavailable for this account.</p>}
    {items.length === 0 ? <p className="text-xs">No deliveries for this account.</p> : (
      <div className="max-h-72 overflow-auto">
        <DenseDataTable ariaLabel="Retained statements" rows={items} getRowId={item => item.id}
          maxVisibleRows={null} emptyText="No deliveries for this account." columns={[
            { id: "source", label: "Source", rowHeader: true, render: item => item.channel + " · " + item.sourceId },
            { id: "name", label: "Statement", render: item => <>{item.id === requested && <strong>Requested · </strong>}
              {item.name}<br />{item.profileId}</> },
            { id: "received", label: "Received", render: item => formatTimestamp(item.receivedAt) },
            { id: "owner", label: "Owner", render: item => item.owner },
            { id: "action", label: "Review", render: item => item.runId
              ? <Receipt key={item.runId} runId={item.runId} />
              : current === item.id ? "Selected" : <Button size="sm" aria-label={(item.recovery ? "Recover " : "Review ") + item.name}
                disabled={Boolean(current)}
                onClick={() => select(account, item.id, item.channel + " · " + item.name, item.recovery)}>
                  {item.recovery ? "Recover submission" : "Review"}
                </Button> }
          ]} />
      </div>
    )}
  </>;
}

function Receipt({ runId }: { runId: string }) {
  const [opened, setOpened] = useState(false);
  const [result, setResult] = useState<StatementRunSummary>();
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    if (!opened) return;
    const controller = new AbortController();
    setFailed(false);
    void getReconciliationStatementRun(runId, { signal: controller.signal, requireCompleteResponse: true, allowDevelopmentFallback: false })
      .then(summary => {
        if (controller.signal.aborted) return;
        if (summary.runId !== runId) setFailed(true);
        else setResult(summary);
      }).catch(() => { if (!controller.signal.aborted) setFailed(true); });
    return () => controller.abort();
  }, [opened, runId]);
  return <div className="max-w-sm space-y-1">
    <Button size="sm" variant="outline" aria-expanded={opened} aria-label={(opened ? "Close" : "Open") + " run " + runId}
      onClick={() => { setOpened(!opened); setResult(undefined); }}>{opened ? "Close receipt" : "Open receipt"}</Button>
    {opened && (failed ? <p role="alert">Cannot verify this run. Check access and reopen the receipt.</p>
      : result ? <>
        <p className="break-all">{runId}</p>
        <p>{result.status ?? "Status unknown"} · {formatTimestamp(result.completedAtUtc)} · {result.openExceptionCount} open exceptions</p>
        <Link className="text-primary underline" to={workstationRouteWithQuery("reportingEvidence",
          { subjectKind: "statement-run", subjectId: runId, documentClassification: "Statement" })}>View evidence</Link>
        {(result.breakCount ?? 0) > 0 && <Link className="ml-2 text-primary underline"
          to={workstationRouteWithQuery("accountingReconciliationMatch", { runId })}>Review breaks</Link>}
      </> : <p role="status">Reading receipt…</p>)}
  </div>;
}
