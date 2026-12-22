import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { PanelReload } from "@/components/ui/panel-reload";
import { StatusBanner } from "@/components/ui/status-banner";
import { getBrokerAccountChanges } from "@/lib/api/provider-ownership.api";
import { describeApiError } from "@/lib/api-errors";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import type {
  BrokerAccountChange,
  BrokerAccountChangeCoverage,
  BrokerAccountChangeKind,
  BrokerAccountChangeLog,
  BrokerAccountStateTransition
} from "@/types/provider-ownership.types";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";

const notReported = "Not reported";

const kindLabel: Record<BrokerAccountChangeKind, string> = {
  Changed: "Changed",
  Narrowed: "More restrictive",
  Widened: "Less restrictive",
  StoppedReporting: "No longer reported",
  StartedReporting: "Now reported",
  FellBelowMaintenance: "Below maintenance",
  RecoveredAboveMaintenance: "Back above maintenance",
  BorrowingStarted: "Borrowing started",
  BorrowingEnded: "Borrowing ended"
};

/** One change in one account, with the two reports it lies between. */
export interface BrokerChangeRow {
  id: string;
  transition: BrokerAccountStateTransition;
  change: BrokerAccountChange;
}

export function flattenBrokerChanges(log: BrokerAccountChangeLog): BrokerChangeRow[] {
  return log.transitions.flatMap(transition => transition.changes.map(change => ({
    id: `${transition.fundAccountId}:${transition.reportedAt}:${change.subject}`,
    transition,
    change
  })));
}

const changeColumns: TableWorkbenchColumn<BrokerChangeRow>[] = [
  { id: "seen", label: "First reported", exportValue: row => row.transition.reportedAt,
    render: row => <>{formatDateTimeLabel(row.transition.reportedAt)}</> },
  { id: "account", label: "Account", exportValue: row => `${row.transition.providerId} ${row.transition.externalAccountId}`,
    render: row => <>{row.transition.providerId} · {row.transition.externalAccountId}</> },
  { id: "environment", label: "Environment", exportValue: row => row.transition.environment, render: row => <>{row.transition.environment}</> },
  { id: "kind", label: "Change", exportValue: row => kindLabel[row.change.kind] ?? row.change.kind, render: row => (
    <Badge variant={row.change.needsAttention ? "warning" : "outline"}>{kindLabel[row.change.kind] ?? row.change.kind}</Badge>
  ) },
  { id: "subject", label: "What", exportValue: row => row.change.subject, render: row => <strong>{row.change.subject}</strong> },
  { id: "previous", label: "Before", exportValue: row => row.change.previous ?? notReported, render: row => <>{row.change.previous ?? notReported}</> },
  { id: "current", label: "Now", exportValue: row => row.change.current ?? notReported, render: row => <>{row.change.current ?? notReported}</> },
  { id: "last-unchanged", label: "Last report before the change", exportValue: row => row.transition.previousConfirmedAt,
    render: row => <>{formatDateTimeLabel(row.transition.previousConfirmedAt)}</> },
  { id: "detail", label: "Detail", exportValue: row => row.change.summary, render: row => (
    <>
      {row.change.summary}
      {row.transition.currentReadComplete ? null : (
        <span className="block text-muted-foreground">The broker did not certify this read as complete.</span>
      )}
    </>
  ) }
];

function coverageText(account: BrokerAccountChangeCoverage): string {
  if (!account.historyReadable) return "History could not be read; changes are unknown";
  if (account.retainedConditionCount === 0 || !account.earliestReportedAt || !account.latestConfirmedAt)
    return "No answered report retained yet";
  const span = `compared from ${formatDateTimeLabel(account.earliestReportedAt)} to ${formatDateTimeLabel(account.latestConfirmedAt)}`;
  return account.earlierHistoryDropped ? `${span}; older history was dropped` : span;
}

export interface BrokerAccountChangesPanelProps {
  api?: { load?: typeof getBrokerAccountChanges };
}

/**
 * What each linked broker changed between one retained sync and the next: permissions, blocks,
 * restrictions, figures it stopped or started reporting, a loan appearing, and the maintenance
 * requirement being crossed. Each row is the broker's own statement at two times. A value the
 * broker stopped reporting is shown as that, never as allowed or zero. Nothing here places or
 * blocks an order.
 */
export function BrokerAccountChangesPanel({ api = {} }: BrokerAccountChangesPanelProps) {
  const read = api.load ?? getBrokerAccountChanges;
  const [data, setData] = useState<BrokerAccountChangeLog | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const pendingRead = useRef<AbortController | null>(null);

  const load = useCallback(async () => {
    pendingRead.current?.abort();
    const controller = new AbortController();
    pendingRead.current = controller;
    setLoading(true);
    setError(null);
    try {
      const response = await read({ signal: controller.signal });
      if (!controller.signal.aborted && pendingRead.current === controller) setData(response);
    } catch (reason) {
      if (!controller.signal.aborted && pendingRead.current === controller)
        setError(describeApiError(reason, "Changes in broker account reports were not returned.").summary);
    } finally {
      if (!controller.signal.aborted && pendingRead.current === controller) setLoading(false);
    }
  }, [read]);

  useEffect(() => {
    void load();
    return () => pendingRead.current?.abort();
  }, [load]);

  const rows = useMemo(() => (data ? flattenBrokerChanges(data) : []), [data]);
  const flagged = rows.filter(row => row.change.needsAttention).length;
  const unreadable = (data?.accountsWithUnreadableHistory ?? 0) > 0;
  const truncated = data !== null && data.totalTransitionCount > data.transitions.length;

  return (
    <Card role="region" aria-label="Changes in broker account reports">
      <CardHeader className="border-b border-border p-4">
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>What changed at your brokers between syncs</CardTitle>
            <CardDescription>
              Permissions, blocks, restrictions, reported figures and the margin condition, compared from one retained
              account report to the next. A value the broker stopped reporting is shown as that; it is never read as
              allowed, not blocked or zero.
            </CardDescription>
          </div>
          <PanelReload reload={() => load()} failed={error !== null} busy={loading} what="broker account changes" />
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-4 p-4">
        {loading && !data ? <p role="status" className="text-sm">Loading broker account changes…</p> : null}
        {error ? (
          <StatusBanner tone="danger" role="alert" title="Broker account changes were not loaded"
            detail={data ? `${error} The last loaded changes remain visible; the refresh failed.` : error} />
        ) : null}
        {data ? (
          <>
            <p className="text-xs text-muted-foreground" role="status">
              {rows.length === 0
                ? (unreadable ? "No change could be read for the accounts you may see." : "No change is retained for the accounts you may see.")
                : `${rows.length} ${rows.length === 1 ? "change" : "changes"} shown; ${flagged} flagged for reading.`}
              {truncated ? ` Only the newest ${data.transitions.length} of ${data.totalTransitionCount} changed reports are shown.` : ""}
              {" "}Read from retained account syncs at {formatDateTimeLabel(data.generatedAt)}. No broker was contacted.
            </p>
            {data.accountsWithUnreadableHistory > 0 ? (
              <StatusBanner tone="danger" role="alert" title="Some history could not be read"
                detail={data.accountsWithUnreadableHistory === 1
                  ? "1 account's retained history could not be read. Its changes are unknown, not absent."
                  : `${data.accountsWithUnreadableHistory} accounts' retained histories could not be read. Their changes are unknown, not absent.`} />
            ) : null}
            <div className="overflow-x-auto">
              <TableWorkbench<BrokerChangeRow>
                workbenchId="broker-account-changes"
                sourceKey={JSON.stringify(data.transitions)}
                rows={rows}
                columns={changeColumns}
                getRowId={row => row.id}
                getSearchText={row => `${row.transition.providerId} ${row.transition.externalAccountId} ${row.transition.environment} ${row.change.subject} ${kindLabel[row.change.kind] ?? row.change.kind} ${row.change.summary}`}
                completePopulation={!truncated && !unreadable}
                sourceDescription="Differences between consecutive retained broker account reports, newest first. A change that reverted between two syncs was not seen."
                ariaLabel="Changes in broker account reports"
                emptyText={unreadable
                  ? "No change could be read. At least one account's history is unreadable, so its changes are unknown."
                  : "No change between retained reports. An account needs two answered syncs before a change can be seen."}
              />
            </div>
            <section aria-label="How far back each account's history goes" className="grid gap-1 text-xs">
              <h4 className="font-medium">How far back each account has been compared</h4>
              {data.accounts.length === 0 ? (
                <p className="text-muted-foreground">No broker account is linked, or none is within your access.</p>
              ) : (
                <ul className="grid gap-1">
                  {data.accounts.map(account => (
                    <li key={account.fundAccountId}>
                      {account.providerId} · {account.externalAccountId} ({account.environment}): {coverageText(account)}
                    </li>
                  ))}
                </ul>
              )}
            </section>
            <ul className="grid gap-1 text-xs text-muted-foreground" aria-label="What to know about these changes">
              {data.notes.map(note => <li key={note}>{note}</li>)}
            </ul>
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}
