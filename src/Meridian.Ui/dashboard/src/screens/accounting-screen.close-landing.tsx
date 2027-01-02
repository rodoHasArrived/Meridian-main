import type { ComponentProps, ReactNode } from "react";
import { Link, useLocation } from "react-router-dom";
import { parseCloseWorkflowQuery } from "./accounting-screen.route-context";
import type { OperationsContinuityWorkflow } from "@/types";
import { CloseBoard } from "@/components/meridian/close-board";
import { CloseChecklistProgressChart } from "@/components/meridian/workstation-evidence-charts";
import { CloseChecklistHistoryChart } from "@/components/meridian/close-checklist-history-chart";
import { MonthClosePanel } from "./accounting-screen.month-close";
import { PrepareNextPeriodPanel } from "./accounting-screen.prepare-next-period";
import { FiscalYearClosePanel } from "./accounting-screen.fiscal-year-close";
import { AccountOpeningPanel } from "./accounting-screen.account-opening";
import { StatementTradesPanel } from "./accounting-screen.statement-trades";
import { BookApprovalPanel } from "./accounting-screen.book-approval";
import { TaxRecordPanel } from "./accounting-screen.tax-record";
import { BookFxSettlementPanel } from "./accounting-screen.book-fx-settlement";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";

/** Accounting Today retains casework; governed close review has one destination. */
export function AccountingCloseLanding({ caseWorkbench, closeWorkflow, search }: {
  caseWorkbench: ReactNode; closeWorkflow: OperationsContinuityWorkflow | null; search: string;
}) {
  return <>
    {caseWorkbench}
    <PrepareNextPeriodPanel initialWorkflowId={closeWorkflow?.workflowId} />
    <Card className="panel-surface"><CardHeader><CardTitle>Period close</CardTitle><CardDescription>Review the complete blocker list, checklist, approvals and evidence in the Close hub.</CardDescription></CardHeader>
      <CardContent className="flex flex-wrap gap-2"><Button asChild><Link to={{ pathname: "/accounting/close", search }}>Open Close hub</Link></Button>
        <Button asChild variant="outline"><Link to={{ pathname: "/accounting/workflow", search, hash: "#close-command-center" }}>Valuation and period operations</Link></Button></CardContent>
    </Card>
  </>;
}

function useMonthLocation() {
  const location = useLocation();
  return location.pathname.replace(/\/$/, "") === "/accounting/workflow"
    && (location.hash === "#month-lock" || location.hash === "#month-close") ? location : null;
}

/**
 * A ledger report does not depend on strategy or break-queue access. Keep the month mounted
 * as the broader overview loads or fails, without granting new preparation commands.
 */
export function AccountingMonthRoute({ overviewAvailable, children }: { overviewAvailable: boolean; children: ReactNode }) {
  const route = useMonthLocation();
  if (!route) return <>{children}</>;
  const { ledgerBookId } = parseCloseWorkflowQuery(route.search);
  const checklist = route.hash === "#month-close";
  return <div className="space-y-3">
    <MonthClosePanel initialBookId={ledgerBookId} readOnly={!overviewAvailable} />
    {checklist && overviewAvailable ? children : null}
  </div>;
}

/** Preserve the newer period-preparation capabilities on the dedicated operating route. */
export function AccountingPeriodPreparation({ closeWorkflow, ledgerBookId, closeBoard }: {
  closeWorkflow: OperationsContinuityWorkflow | null; ledgerBookId?: string;
  closeBoard?: ComponentProps<typeof CloseBoard>["board"] | null;
}) {
  const monthRoute = useMonthLocation();
  return <>
    {closeWorkflow?.closeChecklist ? <section aria-label="Close task progress" className="space-y-2"><h3 className="text-sm font-semibold">Close task progress</h3><CloseChecklistProgressChart tasks={closeWorkflow.closeChecklist} /></section> : null}
    {closeBoard ? <CloseBoard board={closeBoard} /> : null}
    {!monthRoute ? <MonthClosePanel initialBookId={ledgerBookId} /> : null}
    <PrepareNextPeriodPanel initialWorkflowId={closeWorkflow?.workflowId} />
    <FiscalYearClosePanel initialBookId={ledgerBookId} />
    <AccountOpeningPanel initialBookId={ledgerBookId} />
    <StatementTradesPanel initialBookId={ledgerBookId} />
    <BookApprovalPanel initialBookId={ledgerBookId} />
    <TaxRecordPanel initialBookId={ledgerBookId} />
    <BookFxSettlementPanel />
    {closeWorkflow ? <CloseChecklistHistoryChart workflowId={closeWorkflow.workflowId} workflowVersion={closeWorkflow.version} /> : null}
  </>;
}
