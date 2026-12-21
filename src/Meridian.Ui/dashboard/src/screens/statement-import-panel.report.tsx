import { useEffect, useId, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { PanelReload } from "@/components/ui/panel-reload";
import { PanelSurface } from "@/components/ui/panel-surface";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { getStatementReport, receiptReportId, statementReportPath, type StatementReport } from "@/lib/api/statement-reconciliation-report.api";
import { ApiResponseFormatError, isApiError } from "@/lib/api-errors";
import { formatCount, formatTimestamp } from "@/lib/format";
import { narrowRowsWithFundScopeContext, useFundScopeNarrowingContext } from "@/lib/operating-scope/fund-scope-context";
import { WORKSTATION_ROUTE_CATALOG, workstationRouteWithQuery } from "@/lib/workspace";
import type { StatementImportCommitResult, StatementReconciliationAccountingScope } from "@/types/statement-import.types";
import type { StatementImportCommitFormState } from "./statement-import-panel.view-model";

interface ImportContext {
  result: StatementImportCommitResult;
  form: StatementImportCommitFormState;
}

export function statementCloseRoute(workflowId: string, scope: StatementReconciliationAccountingScope, fundAccountId?: string) {
  return workstationRouteWithQuery("accountingOperationsContinuity", {
    workflowId, ledgerBookId: scope.ledgerBookId, periodId: scope.accountingPeriodId,
    ...(fundAccountId ? { fundProfileId: scope.fundProfileId, fundAccountId, recordScope: "1" } : {})
  });
}

export function StatementReportContinuation({ result, form }: ImportContext) {
  const [open, setOpen] = useState(false);
  const id = useId();
  const workflowId = receiptReportId(result);
  if (!workflowId) {
    return <p className="text-sm text-muted-foreground">Report unavailable. This receipt lacks a verified report link or accounting scope.</p>;
  }
  return (
    <div className="flex flex-col items-start gap-2">
      <Button type="button" variant="outline" size="sm" aria-controls={id} aria-expanded={open} onClick={() => setOpen(!open)}>
        {open ? "Hide statement report" : "Review statement report"}
      </Button>
      <div id={id} hidden={!open} className="w-full min-w-0">
        {open ? <ReportReader workflowId={workflowId} receipt={{ result, form }} /> : null}
      </div>
    </div>
  );
}

/** A bookmark carries just the opaque workflow. Re-read the host's authorized scope on every visit. */
export function StatementReportPage({ search }: { search: URLSearchParams }) {
  const workflowId = search.get("statementReport");
  return (
    <section aria-label="Statement report" className="flex flex-col items-start gap-3">
      <Link className="text-sm text-primary underline" to={WORKSTATION_ROUTE_CATALOG.accountingStatementImport}>Back to statement import</Link>
      {workflowId && search.getAll("statementReport").length === 1 && statementReportPath(workflowId)
        ? <ReportReader key={search.toString()} workflowId={workflowId} />
        : <StatusBanner role="alert" tone="warning" title="Invalid statement report link" detail="Open the report from the original import receipt." />}
    </section>
  );
}

function matchesReceipt(report: StatementReport, { result, form }: ImportContext) {
  const scope = report.accountingScope;
  const expected = result.accountingScope;
  if (!scope || !expected) return false;
  return report.workflowId === result.statementReconciliationReportWorkflowId
    && report.statementRunId === result.runId && report.operationsWorkflowId === result.operationsWorkflowId
    && scope.ledgerBookId === expected.ledgerBookId && scope.accountingPeriodId === expected.accountingPeriodId
    && scope.fundProfileId === expected.fundProfileId && scope.asOfDate === expected.asOfDate
    && report.sourceInstitution === form.sourceInstitution.trim() && report.externalAccountId === form.externalAccountId.trim()
    && report.fundAccountId === form.fundAccountId.trim() && report.periodStart === form.periodStart.trim() && report.periodEnd === form.periodEnd.trim();
}

function readFailure(error: unknown) {
  if (isApiError(error)) {
    if (error.status === 401 || error.status === 403) return "You don’t have access to this report. Check your session and reconciliation permissions.";
    if (error.status === 404) return "The service could not find this report. Check the original import receipt.";
  }
  if (error instanceof ApiResponseFormatError) return "The response is incomplete or inconsistent. Report evidence is hidden until the service confirms it.";
  return "The service could not confirm the current report. Retry this check without importing the statement again.";
}

function ReportReader({ workflowId, receipt }: { workflowId: string; receipt?: ImportContext }) {
  const [attempt, setAttempt] = useState(0);
  const [state, setState] = useState<{ report: StatementReport } | { error: string } | null>(null);
  const [search] = useSearchParams();
  const fundScope = useFundScopeNarrowingContext();
  useEffect(() => {
    const pending = new AbortController();
    getStatementReport(workflowId, pending.signal).then(
      report => { if (!pending.signal.aborted) setState({ report }); },
      error => { if (!pending.signal.aborted) setState({ error: readFailure(error) }); }
    );
    return () => pending.abort();
  }, [workflowId, attempt]);

  function content() {
    if (!state) return <p role="status" className="text-sm">Checking report status and retained evidence…</p>;
    if ("error" in state) return <StatusBanner role="alert" tone="danger" title="Report unavailable" detail={state.error} />;
    const { report } = state;
    const conflicts = (key: string, expected?: string | null) => search.getAll(key).some(id => id !== expected);
    if ((receipt && !matchesReceipt(report, receipt))
      || conflicts("fundAccountId", report.fundAccountId) || conflicts("accountId", report.fundAccountId)
      || conflicts("fundProfileId", report.accountingScope?.fundProfileId) || conflicts("asOfDate", report.accountingScope?.asOfDate)
      || conflicts("ledgerBookId", report.accountingScope?.ledgerBookId) || conflicts("periodId", report.accountingScope?.accountingPeriodId)
      || conflicts("statementRunId", report.statementRunId) || conflicts("runId", report.statementRunId)
      || conflicts("operationsWorkflowId", report.operationsWorkflowId)) {
      return <StatusBanner role="alert" tone="warning" title="Report scope mismatch" detail="Check the selected account and the original import receipt. Evidence from another scope is hidden." />;
    }
    const selection = narrowRowsWithFundScopeContext(fundScope, [report], row => row.fundAccountId, "statement reports");
    if (selection.status === "loading") return <p role="status" className="text-sm">Checking the selected fund…</p>;
    if (selection.status === "unavailable" || !selection.rows.length) {
      return <StatusBanner role="alert" tone="warning" title="Report outside the verified fund selection" detail="Check the selected entity or fund. The account must belong to that selection." />;
    }
    return <ReportDetails report={report} inline={Boolean(receipt)} />;
  }

  return (
    <PanelSurface className="flex w-full min-w-0 flex-col gap-3 p-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 className="text-base font-semibold">Statement reconciliation report</h2>
        <PanelReload what="statement report" failed={Boolean(state && "error" in state)}
          reload={() => { setState(null); setAttempt(current => current + 1); }} />
      </div>
      {content()}
    </PanelSurface>
  );
}

function ReportStatus({ report }: { report: StatementReport }) {
  switch (report.status) {
    case "Completed":
      return <StatusBanner role="status" tone="success" title={`Report retained · generation ${formatCount(report.artifactGeneration)}`}
        detail="Period approval and close are separate decisions." />;
    case "AwaitingReconciliation":
      return <StatusBanner role="status" tone="warning" title={report.artifactGeneration ? "Reconciliation reopened" : "Awaiting reconciliation"}
        detail={report.recoveryAction || "Check the reconciliation queue and resolve outstanding casework before report generation."} />;
    case "Failed":
      return <StatusBanner role="alert" tone="danger" title="Report workflow failed"
        detail={report.recoveryAction || "Ask an authorized operator to inspect the retained workflow before retrying."} />;
    default:
      return <StatusBanner role="status" title={report.status === "RenderingReconciliationReport" ? "Generating report"
        : report.status === "InputRetained" ? "Input retained · import pending" : "Import in progress"}
        detail="Use Refresh to check progress. No current report is available yet." />;
  }
}

function ReportDetails({ report, inline }: { report: StatementReport; inline: boolean }) {
  const { accountingScope: scope, operationsWorkflowId, statementRunId } = report;
  const showCounts = report.status === "Completed" || report.status === "AwaitingReconciliation";
  return (
    <>
      <ReportStatus report={report} />
      <dl className="grid gap-3 text-sm sm:grid-cols-2 lg:grid-cols-3">
        <div className="min-w-0"><dt className="text-muted-foreground">Institution · fund account</dt>
          <dd className="break-words">{report.sourceInstitution} · ID ending {report.fundAccountId.slice(-6)}</dd></div>
        <div><dt className="text-muted-foreground">Statement period</dt><dd className="tabular-nums">{report.periodStart} to {report.periodEnd}</dd></div>
        <div><dt className="text-muted-foreground">Workflow last saved</dt><dd>{formatTimestamp(report.updatedAtUtc)}</dd></div>
        {showCounts ? <>
          <div><dt className="text-muted-foreground">Reported breaks</dt><dd className="tabular-nums">{formatCount(report.breakCount)}</dd></div>
          <div><dt className="text-muted-foreground">Reported cases</dt><dd className="tabular-nums">{formatCount(report.caseCount)}</dd></div>
        </> : null}
        {report.completedAtUtc ? <div><dt className="text-muted-foreground">Report completed</dt><dd>{formatTimestamp(report.completedAtUtc)}</dd></div> : null}
      </dl>
      {report.status !== "Completed" && report.artifactGeneration > 0 ? (
        <p className="text-sm">Generation {formatCount(report.artifactGeneration)} is historical. No current report is available.</p>
      ) : null}
      {statementRunId && (!scope || !operationsWorkflowId) ? <p className="text-sm">Close scope unavailable. This report cannot support period close or certification.</p> : null}
      <TechnicalDetails label="Audit details" contentClassName="space-y-2 break-all font-mono text-xs">
        <p>Workflow {report.workflowId} · version {formatCount(report.version)}</p>
        {report.statementRunId ? <p>Statement run {report.statementRunId}</p> : null}
        <p>Fund account {report.fundAccountId}</p>
        {scope ? <><p>Fund profile {scope.fundProfileId} · as of {scope.asOfDate}</p>
          <p>Ledger book {scope.ledgerBookId}</p><p>Accounting period {scope.accountingPeriodId}</p></> : null}
        {report.operationsWorkflowId ? <p>Operations workflow {report.operationsWorkflowId}</p> : null}
        {report.retainedArtifacts.map(file => (
          <div className="border-t border-border pt-2" key={file.artifactId}>
            <p>{file.fileName} · {formatCount(file.byteLength)} bytes · retained {formatTimestamp(file.retainedAtUtc)}</p>
            <p>SHA-256 {file.contentHashSha256}</p>
          </div>
        ))}
        {report.artifactHistory.map(item => (
          <div className="border-t border-border pt-2" key={item.generation}>
            <p>Historical generation {formatCount(item.generation)} · archived {formatTimestamp(item.archivedAtUtc)}</p>
            <p>Manifest SHA-256 {item.manifestContentHashSha256}</p>
          </div>
        ))}
      </TechnicalDetails>
      <div className="flex flex-wrap gap-2">
        {inline ? (
          <Link className="text-sm text-primary underline" target="_blank" rel="noopener noreferrer"
            to={workstationRouteWithQuery("accountingStatementImport", { statementReport: report.workflowId })}>Open report in a new tab</Link>
        ) : scope && operationsWorkflowId && statementRunId ? <>
          <Button asChild variant="outline" size="sm">
            <Link to={workstationRouteWithQuery("accountingReconciliationMatch", { runId: statementRunId, fundAccountId: report.fundAccountId, recordScope: "1" })}>Review reconciliation cases</Link>
          </Button>
          <Button asChild variant="outline" size="sm">
            <Link to={statementCloseRoute(operationsWorkflowId, scope, report.fundAccountId)}>Review close workflow</Link>
          </Button>
        </> : null}
      </div>
    </>
  );
}
