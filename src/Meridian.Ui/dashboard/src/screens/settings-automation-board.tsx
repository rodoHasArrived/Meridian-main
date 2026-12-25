// Scheduled work section of Settings diagnostics: every schedule the operator may see, in one
// read-only list. Starting, stopping and editing stay on each schedule's own page.
import { CalendarClock } from "lucide-react";
import { Link } from "react-router-dom";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ErrorNotice } from "@/components/ui/error-notice";
import { StatusBanner } from "@/components/ui/status-banner";
import { TimeText } from "@/components/ui/time-text";
import { usePolledRead } from "@/hooks/use-polled-read";
import { getAutomationBoard } from "@/lib/api/operations-visibility.api";
import { pluralizeCount } from "@/lib/format";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import type { AutomationKind, AutomationSchedule, AutomationState } from "@/types/operations-visibility";

const POLL_INTERVAL_MS = 60_000;

const KINDS: Record<AutomationKind, { label: string; href: string }> = {
  Backfill: { label: "Data backfill", href: WORKSTATION_ROUTE_CATALOG.dataBackfills },
  Report: { label: "Report", href: WORKSTATION_ROUTE_CATALOG.reportingScheduled },
  StatementFetch: { label: "Statement collection", href: WORKSTATION_ROUTE_CATALOG.accountingStatementImport },
  ArchiveMaintenance: { label: "Archive maintenance", href: WORKSTATION_ROUTE_CATALOG.dataAssurance },
  AccrualJournal: { label: "Accrual", href: WORKSTATION_ROUTE_CATALOG.accountingJournalEntries },
  FundFeeJournal: { label: "Fund fee", href: WORKSTATION_ROUTE_CATALOG.accountingFundFees },
  DepreciationJournal: { label: "Depreciation", href: WORKSTATION_ROUTE_CATALOG.accountingFixedAssets },
  RecurringJournal: { label: "Recurring journal", href: WORKSTATION_ROUTE_CATALOG.accountingJournalEntries },
  MonthlyJournal: { label: "Monthly journal", href: WORKSTATION_ROUTE_CATALOG.accountingJournalEntries },
  DailyValuation: { label: "Daily valuation", href: WORKSTATION_ROUTE_CATALOG.accountingJournalEntries },
  BondRecheck: { label: "Bond study", href: WORKSTATION_ROUTE_CATALOG.accountingSecurityMaster },
  DiscoveryScreen: { label: "Discovery screen", href: WORKSTATION_ROUTE_CATALOG.strategyBuilder },
  ProviderLedgerReconciliation: { label: "Broker comparison", href: WORKSTATION_ROUTE_CATALOG.accountingReconciliation }
};

const STATES: Record<AutomationState, { label: string; variant: "success" | "warning" | "danger" | "outline" }> = {
  Missed: { label: "Missed", variant: "danger" },
  Blocked: { label: "Blocked", variant: "danger" },
  Failed: { label: "Failed", variant: "danger" },
  Unknown: { label: "Not known", variant: "warning" },
  Due: { label: "Due now", variant: "warning" },
  Running: { label: "Running", variant: "outline" },
  OnSchedule: { label: "On schedule", variant: "success" },
  Paused: { label: "Paused", variant: "outline" },
  Ended: { label: "Finished", variant: "outline" }
};
const STATE_ORDER = Object.keys(STATES) as AutomationState[];

export function AutomationBoardPanel() {
  const { data, error } = usePolledRead(getAutomationBoard, POLL_INTERVAL_MS);
  const rows = [...(data?.schedules ?? [])].sort((a, b) => STATE_ORDER.indexOf(a.state) - STATE_ORDER.indexOf(b.state) || a.name.localeCompare(b.name));
  const attention = rows.filter(row => STATES[row.state].variant === "danger").length;
  const unavailable = data?.sources.filter(source => source.state === "Unavailable") ?? [];
  const refused = data?.sources.filter(source => source.state === "NotPermitted") ?? [];
  const read = data?.sources.filter(source => source.state === "Read") ?? [];
  return (
    <Card id="scheduled-work" className="panel-surface scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base"><CalendarClock className="h-4 w-4 text-primary" aria-hidden="true" />Scheduled work</CardTitle>
        <CardDescription>What Meridian runs on a schedule, how the last run ended and when the next one is due. Change a schedule on its own page.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        {error ? <ErrorNotice error={error} title="Scheduled work could not be read." /> : null}
        {data && !error ? (
          <>
            <p role="status" className="text-sm">
              Checked <TimeText value={data.checkedAtUtc} />. {pluralizeCount(rows.length, "schedule")}, {attention} missed, blocked or failed.
            </p>
            {unavailable.length > 0 ? (
              <StatusBanner tone="warning" title="Some schedules could not be read and are not in this list" detail={
                <ul className="list-disc space-y-1 pl-4">{unavailable.map(source => <li key={source.id}>{source.name}: {source.detail}</li>)}</ul>
              } />
            ) : null}
            {refused.length > 0 ? (
              <p className="text-sm text-muted-foreground">You do not have permission to see: {refused.map(source => source.name).join("; ")}.</p>
            ) : null}
            <DenseDataTable<AutomationSchedule> ariaLabel="Scheduled work" rows={rows} getRowId={row => `${row.kind}:${row.id}`}
              emptyText={unavailable.length > 0 || refused.length > 0 ? "No schedules are set up in the areas that could be read." : "No schedules are set up."}
              columns={[
                { id: "name", label: "Schedule", rowHeader: true, render: row => <Link className="underline underline-offset-2" to={KINDS[row.kind].href}>{row.name}</Link> },
                { id: "kind", label: "Kind", render: row => KINDS[row.kind].label },
                { id: "state", label: "State", render: row => <>
                  <Badge variant={STATES[row.state].variant}>{STATES[row.state].label}</Badge>
                  {row.detail ? <span className="mt-1 block text-xs text-muted-foreground">{row.detail}</span> : null}
                </> },
                { id: "success", label: "Last success", render: row => <TimeText value={row.lastSuccessUtc} fallback="None recorded" /> },
                { id: "result", label: "Last result", render: row => row.lastResult },
                { id: "next", label: "Next run", render: row => <TimeText value={row.nextRunUtc} fallback={row.state === "Paused" || row.state === "Ended" ? "None planned" : "Not known"} /> }
              ]} />
            <details className="text-sm">
              <summary className="cursor-pointer">When a schedule is marked missed</summary>
              <ul className="mt-2 list-disc space-y-1 pl-5 text-xs text-muted-foreground">{read.map(source => <li key={source.id}>{source.name}: {source.missedRule}</li>)}</ul>
              <p className="mt-2 text-xs text-muted-foreground">Not listed here: {data.notIncluded.join("; ")}.</p>
            </details>
          </>
        ) : !error ? <p role="status" className="text-sm">Reading scheduled work…</p> : null}
      </CardContent>
    </Card>
  );
}
