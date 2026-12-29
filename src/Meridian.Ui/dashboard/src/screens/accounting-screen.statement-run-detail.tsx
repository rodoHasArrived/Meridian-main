/**
 * Statement run detail tabs for Accounting → Reconciliation.
 *
 * The tab strip above the statement-run table was built with counts lifted from
 * the run summary, but every panel body rendered only the tab's own
 * description: Validation described validation issues without listing any, and
 * Breaks & Cases described breaks without showing one. The three per-run routes
 * were mapped the whole time and never called.
 *
 * Validation and Breaks & Cases render the statement service's rows. The Cash
 * tab also opens an independent, account-scoped broker comparison. Its history
 * and open findings stay separate from statement-to-book totals.
 */

import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { BrokerStatementCash } from "@/screens/broker-statement-cash";
import { StatementHoldings } from "@/screens/statement-holdings";
import { RefreshCcw } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { TabPanel, Tabs } from "@/components/ui/tabs";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { cn } from "@/lib/utils";
import {
  getStatementRunBreaks,
  getStatementRunValidation,
  reconcileStatementRun,
  resumeBankComparison
} from "@/lib/api/statement-run-detail.api";
import {
  buildStatementRunBreaksViewModel,
  buildStatementRunReconcileAction,
  buildStatementRunValidationViewModel,
  type StatementRunBreakRowViewModel,
  type StatementRunDetailTone,
  type StatementRunValidationRowViewModel
} from "@/screens/accounting-screen.statement-run-detail.view-model";
import type {
  StatementRunBreak,
  StatementRunReconcileAcknowledgement,
  StatementRunValidation
} from "@/types/statement-run-detail.types";
import type { ReconciliationRunDetailTabViewModel } from "@/screens/accounting-screen.view-model";
import { TimeText } from "@/components/ui/time-text";

export interface StatementRunDetailTabsProps {
  bankReportWorkflowId?: string | null;
  panelId: string;
  runId: string | null;
  tabs: ReconciliationRunDetailTabViewModel[];
  /** Called after a reconcile pass so the surrounding run list can refresh. */
  onRunReconciled?: (runId: string) => void;
}

export function StatementRunDetailTabs({ panelId, runId, tabs, onRunReconciled, bankReportWorkflowId }: StatementRunDetailTabsProps) {
  // Validation and breaks are only ever read for the run they were served for. The
  // selected run can change while a read is in flight, and a verdict from the previous
  // run must never decide whether this run's Reconcile action is enabled.
  const [activeTab, setActiveTab] = useState<string>(tabs[0]?.id ?? "");
  const currentRunId = useRef(runId);
  currentRunId.current = runId;
  const refreshRevision = useRef(0);
  const [loadedRunId, setLoadedRunId] = useState<string | null>(null);
  const [validationState, setValidation] = useState<StatementRunValidation | null>(null);
  const [breaksState, setBreaks] = useState<StatementRunBreak[] | null>(null);
  const validation = loadedRunId === runId ? validationState : null;
  const breaks = loadedRunId === runId ? breaksState : null;
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [recovery, setRecovery] = useState<{ id: string; message: string } | null>(null);
  const [reconcileInFlight, setReconcileInFlight] = useState(false);
  const [forbidden, setForbidden] = useState(false);
  const [acknowledgement, setAcknowledgement] = useState<StatementRunReconcileAcknowledgement | null>(null);

  const refresh = useCallback(async () => {
    // A refresh captured for a run that is no longer selected (for example the refetch
    // that follows a reconcile pass) must not supersede the selected run's own read.
    if (currentRunId.current !== runId) {
      return;
    }

    const requestRevision = ++refreshRevision.current;
    if (!runId) {
      setLoadedRunId(null);
      setValidation(null);
      setBreaks(null);
      setError(null);
      setLoading(false);
      return;
    }

    setLoading(true);
    setError(null);
    const [validationResult, breaksResult] = await Promise.allSettled([
      getStatementRunValidation(runId),
      getStatementRunBreaks(runId)
    ]);

    // Only the latest read for the selected run is applied; a late response for an
    // earlier run, or an older read of this run, is discarded.
    if (currentRunId.current !== runId || refreshRevision.current !== requestRevision) {
      return;
    }

    setLoadedRunId(runId);
    // Each half is reported on its own: a run can validate cleanly and still
    // fail to return breaks, and collapsing both into one error would hide that.
    setValidation(validationResult.status === "fulfilled" ? validationResult.value : null);
    setBreaks(breaksResult.status === "fulfilled" ? breaksResult.value : null);

    const failures = [
      validationResult.status === "rejected" ? `Validation: ${errorMessage(validationResult.reason)}` : null,
      breaksResult.status === "rejected" ? `Breaks: ${errorMessage(breaksResult.reason)}` : null
    ].filter((entry): entry is string => entry !== null);
    setError(failures.length > 0 ? failures.join(" ") : null);
    setLoading(false);
  }, [runId]);

  useEffect(() => {
    setAcknowledgement(null);
    setForbidden(false);
    void refresh();
  }, [refresh]);

  const validationView = useMemo(() => buildStatementRunValidationViewModel(validation), [validation]);
  const breaksView = useMemo(() => buildStatementRunBreaksViewModel(breaks), [breaks]);
  const matchingStopped = acknowledgement?.status === "Failed" || acknowledgement?.status === 8;
  const reconcileAction = useMemo(
    () => buildStatementRunReconcileAction({
      runId,
      forbidden,
      inFlight: reconcileInFlight,
      blockedByValidation: validationView.blocked,
      lastAcknowledgement: acknowledgement
    }),
    [acknowledgement, forbidden, reconcileInFlight, runId, validationView.blocked]
  );

  async function resumeReport() {
    if (!runId || !bankReportWorkflowId || reconcileInFlight) return;
    setReconcileInFlight(true);
    setRecovery(null);
    setError(null);
    try {
      const report = await resumeBankComparison(bankReportWorkflowId, runId);
      if (currentRunId.current !== runId) return;
      setRecovery({
        id: report.statementRunId,
        message: report.recoveryAction || `Statement report status is ${report.status}.`
      });
      onRunReconciled?.(report.statementRunId);
      if (runId === report.statementRunId) await refresh();
    } catch (reason) {
      if (currentRunId.current === runId) setError(errorMessage(reason));
    } finally {
      setReconcileInFlight(false);
    }
  }

  async function runReconcile() {
    if (!runId || !reconcileAction.enabled) {
      return;
    }

    setReconcileInFlight(true);
    setError(null);
    try {
      const result = await reconcileStatementRun(runId);
      if (currentRunId.current === runId) {
        setAcknowledgement(result);
        await refresh();
        if (currentRunId.current === runId) onRunReconciled?.(runId);
      }
    } catch (reason) {
      if (isForbidden(reason)) {
        setForbidden(true);
      }
      setError(errorMessage(reason));
    } finally {
      setReconcileInFlight(false);
    }
  }

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
          <span>Validation issues</span>
          <Badge variant={validationView.blocked ? "danger" : "outline"}>{validationView.countLabel}</Badge>
          <span>Breaks</span>
          <Badge variant={breaksView.breachedCount > 0 ? "danger" : "outline"}>{breaksView.countLabel}</Badge>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <Button
            size="sm"
            variant="outline"
            onClick={() => void refresh()}
            disabled={!runId || loading}
            aria-label="Refresh statement run validation and breaks."
          >
            <RefreshCcw className="mr-2 h-4 w-4" />
            Refresh
          </Button>
          <Button
            size="sm"
            onClick={() => void runReconcile()}
            disabled={!reconcileAction.enabled}
            title={reconcileAction.disabledReason ?? undefined}
            aria-label={reconcileAction.ariaLabel}
          >
            {reconcileAction.label}
          </Button>
          {bankReportWorkflowId && runId ? (
            <Button size="sm" onClick={() => void resumeReport()} disabled={loading || reconcileInFlight}
              title="Retain a new comparison if the evidence changed and check whether the report can be issued.">
              Resume statement report
            </Button>
          ) : null}
        </div>
      </div>

      {recovery?.id === runId ? (
        <StatusBanner role="status" tone="info" title="Bank reconciliation" detail={recovery.message} />
      ) : null}
      {reconcileAction.disabledReason && runId ? (
        <p className="text-xs text-muted-foreground">{reconcileAction.disabledReason}</p>
      ) : null}
      {reconcileAction.lastOutcome ? (
        <StatusBanner role="status" tone={matchingStopped ? "danger" : "info"} title={matchingStopped ? "Matching did not finish" : "Matching complete"} detail={reconcileAction.lastOutcome} />
      ) : null}
      {error ? <StatusBanner role="alert" tone="danger" title="Statement run detail unavailable" detail={error} /> : null}

      <Tabs
        id={panelId}
        className="min-w-0 grid-cols-1"
        value={activeTab}
        onValueChange={setActiveTab}
        aria-label="Statement run detail tabs"
        tabs={tabs.map((tab) => ({
          ariaLabel: tab.ariaLabel,
          count: resolveTabCount(tab, validationView, breaksView),
          disabled: tab.disabled,
          id: tab.id,
          label: tab.label
        }))}
      >
        {tabs.map((tab) => (
          <TabPanel key={tab.id}>
            {tab.id === "cash" && runId && !tab.disabled
              ? activeTab === "cash" && <BrokerStatementCash key={runId} runId={runId}
                  validationReady={validationView.loaded && !validationView.blocked && !loading} />
              : renderTabBody(tab, validationView, breaksView, loading)}
            {tab.id === "positions" && activeTab === "positions" && runId && !tab.disabled
              ? <StatementHoldings key={runId} runId={runId}
                  validationReady={validationView.loaded && !validationView.blocked && !loading} />
              : null}
          </TabPanel>
        ))}
      </Tabs>
    </div>
  );
}

function renderTabBody(
  tab: ReconciliationRunDetailTabViewModel,
  validationView: ReturnType<typeof buildStatementRunValidationViewModel>,
  breaksView: ReturnType<typeof buildStatementRunBreaksViewModel>,
  loading: boolean
) {
  if (tab.disabled) {
    return (
      <StatusBanner role="status" tone="warning" title={tab.label} detail={tab.disabledReason ?? tab.description} />
    );
  }

  if (tab.id === "validation") {
    return (
      <div className="space-y-3">
        {validationView.blockedNotice ? (
          <StatusBanner role="alert" tone="danger" title="Run blocked" detail={validationView.blockedNotice} />
        ) : null}
        <DenseDataTable
          columns={validationColumns}
          rows={validationView.rows}
          getRowId={(row) => row.issueId}
          getRowAriaLabel={(row) => row.ariaLabel}
          emptyText={loading ? "Loading validation issues…" : validationView.emptyState}
          ariaLabel="Statement run validation issues"
          caption={tab.description}
        />
      </div>
    );
  }

  if (tab.id === "breaks-cases") {
    return (
      <DenseDataTable
        columns={breakColumns}
        rows={breaksView.rows}
        getRowId={(row) => row.breakId}
        getRowAriaLabel={(row) => row.ariaLabel}
        emptyText={loading ? "Loading breaks…" : breaksView.emptyState}
        ariaLabel="Statement run breaks"
        caption={tab.description}
      />
    );
  }

  return <StatusBanner role="status" tone="info" title={tab.label} detail={tab.description} />;
}

/**
 * Once a route has answered, its tab shows the served count; until then the tab
 * keeps the count the run summary supplied. Replacing a real summary count with
 * a placeholder while the fetch is in flight would lose information the screen
 * already had.
 */
function resolveTabCount(
  tab: ReconciliationRunDetailTabViewModel,
  validationView: ReturnType<typeof buildStatementRunValidationViewModel>,
  breaksView: ReturnType<typeof buildStatementRunBreaksViewModel>
): string | null {
  if (tab.id === "validation") {
    return validationView.loaded ? validationView.countLabel : tab.badgeLabel;
  }

  if (tab.id === "breaks-cases") {
    return breaksView.loaded ? breaksView.countLabel : tab.badgeLabel;
  }

  return tab.badgeLabel;
}

const validationColumns: DenseDataTableColumn<StatementRunValidationRowViewModel>[] = [
  {
    id: "severity",
    label: "Severity",
    render: (row) => <span className={cn("font-mono", toneClass(row.severityTone))}>{row.severityLabel}</span>
  },
  {
    id: "code",
    label: "Code",
    render: (row) => <span className="font-mono text-foreground">{row.code}</span>
  },
  {
    id: "message",
    label: "Issue",
    render: (row) => (
      <div className="space-y-1">
        <div className="text-foreground">{row.message}</div>
        {row.recommendedAction ? (
          <div className="text-xs text-muted-foreground">Recommended: {row.recommendedAction}</div>
        ) : null}
      </div>
    )
  },
  {
    id: "source",
    label: "Source",
    render: (row) => (
      <div className="space-y-1">
        <div className="font-mono text-muted-foreground">{row.sourceLabel}</div>
        {row.rawValue ? <div className="font-mono text-xs text-muted-foreground">{row.rawValue}</div> : null}
      </div>
    )
  }
];

const breakColumns: DenseDataTableColumn<StatementRunBreakRowViewModel>[] = [
  {
    id: "type",
    label: "Break",
    render: (row) => (
      <div className="space-y-1">
        <div className="text-foreground">{row.typeLabel}</div>
        <div className="text-xs text-muted-foreground">{row.category}</div>
      </div>
    )
  },
  {
    id: "reference",
    label: "Source reference",
    render: (row) => <span className="font-mono text-muted-foreground">{row.sourceReference}</span>
  },
  {
    id: "delta",
    label: "Delta",
    align: "right",
    render: (row) => (
      <span className={cn("font-mono tabular-nums", toneClass(row.toleranceTone))}>{row.deltaLabel}</span>
    )
  },
  {
    id: "tolerance",
    label: "Tolerance",
    align: "right",
    render: (row) => (
      <span className="font-mono tabular-nums text-muted-foreground" title={row.toleranceNote}>
        {row.toleranceLabel}
      </span>
    )
  },
  {
    id: "status",
    label: "Status",
    render: (row) => <span className="font-mono text-foreground">{row.status}</span>
  },
  {
    id: "created",
    label: "Raised",
    render: (row) => <span className="font-mono text-muted-foreground"><TimeText value={row.createdAtUtc} precision="second" /></span>
  }
];

function toneClass(tone: StatementRunDetailTone): string {
  if (tone === "danger") {
    return "text-destructive";
  }

  if (tone === "warning") {
    return "text-warning";
  }

  return tone === "success" ? "text-success" : "text-foreground";
}

function isForbidden(reason: unknown): boolean {
  return typeof reason === "object"
    && reason !== null
    && "status" in reason
    && (reason as { status?: unknown }).status === 403;
}

function errorMessage(reason: unknown): string {
  return reason instanceof Error ? reason.message : "Request failed.";
}
