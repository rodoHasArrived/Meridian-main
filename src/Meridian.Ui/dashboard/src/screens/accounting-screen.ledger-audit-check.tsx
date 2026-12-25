/**
 * Full ledger check for Accounting → Configuration.
 *
 * Postings check only the newest audit event and rely on these checks to cover the rest, so the
 * panel shows the latest result on load: a failed check blocks posting, and an overdue one means
 * recent changes are not covered yet.
 */

import { useCallback, useEffect, useRef, useState } from "react";
import { ShieldCheck } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { StatusBanner } from "@/components/ui/status-banner";
import { getLedgerAuditCheckStatus, runLedgerAuditCheck } from "@/lib/api/audit-integrity.api";
import { isAbortError, isApiError } from "@/lib/api-errors";
import { formatCount } from "@/lib/format";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import type { LedgerAuditCheckStatusDto } from "@/types";

const TRIGGER_LABELS: Record<string, string> = {
  Scheduled: "on schedule",
  NewJournals: "after new journals",
  OnDemand: "on request",
  PeriodChange: "with a period change"
};

export function LedgerAuditCheckPanel() {
  const [status, setStatus] = useState<LedgerAuditCheckStatusDto | null>(null);
  const [hidden, setHidden] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const inFlight = useRef<AbortController | null>(null);

  const request = useCallback(async (run: boolean) => {
    inFlight.current?.abort();
    const controller = new AbortController();
    inFlight.current = controller;
    setBusy(run);
    setError(null);
    setNotice(null);
    try {
      const next = await (run ? runLedgerAuditCheck : getLedgerAuditCheckStatus)({ signal: controller.signal });
      if (!controller.signal.aborted) {
        setStatus(next);
      }
    } catch (reason) {
      if (isAbortError(reason) || controller.signal.aborted) {
        return;
      }
      if (!run && isApiError(reason) && (reason.status === 403 || reason.status === 501)) {
        // Not this operator's task, or no PostgreSQL ledger to check.
        setHidden(true);
      } else if (isApiError(reason) && reason.status === 409) {
        setNotice("Another check is running. Try again when it finishes.");
      } else {
        setError(reason instanceof Error ? reason.message : "The request failed.");
      }
    } finally {
      if (inFlight.current === controller) {
        inFlight.current = null;
        setBusy(false);
      }
    }
  }, []);

  useEffect(() => {
    void request(false);
    return () => inFlight.current?.abort();
  }, [request]);

  if (hidden) {
    return null;
  }

  return (
    <Card className="panel-surface">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <div className="eyebrow-label">Governance</div>
            <CardTitle className="flex items-center gap-2">
              <ShieldCheck className="h-5 w-5 text-primary" />
              Full ledger check
            </CardTitle>
            <CardDescription>
              Compares every journal and period change with the audit chain and keeps the result. Posting continues while it runs.
            </CardDescription>
          </div>
          <Button type="button" size="sm" variant="outline" onClick={() => void request(true)} disabled={busy}>
            {busy ? "Checking…" : "Run full check"}
          </Button>
        </div>
      </CardHeader>
      <CardContent className="space-y-3">
        {error ? <StatusBanner role="alert" tone="danger" title="Full ledger check unavailable" detail={error} /> : null}
        {notice ? <StatusBanner role="status" tone="info" title="Check already running" detail={notice} /> : null}
        {status ? <LedgerAuditCheckSummary status={status} /> : null}
      </CardContent>
    </Card>
  );
}

function LedgerAuditCheckSummary({ status }: { status: LedgerAuditCheckStatusDto }) {
  const { latest } = status;
  return (
    <>
      {status.postingBlocked && latest ? (
        <StatusBanner
          role="alert"
          tone="danger"
          title="The latest check failed, so new postings are blocked"
          detail={`${latest.detail ?? latest.failureKind ?? "The ledger does not match its audit chain."} Investigate and restore the affected records, then run a check that passes.`}
        />
      ) : null}
      {status.isOverdue ? (
        <StatusBanner
          role="status"
          tone="warning"
          title={latest ? "The full ledger check is overdue" : "No full ledger check has run yet"}
          detail="A record changed directly in the database would not be noticed until a check runs."
        />
      ) : null}
      {latest ? (
        <p className="text-sm">
          {latest.succeeded ? "Passed" : "Failed"} {formatDateTimeLabel(latest.completedAtUtc)}, run{" "}
          {TRIGGER_LABELS[latest.trigger] ?? latest.trigger}
          {latest.requestedBy ? ` by ${latest.requestedBy}` : ""}. {formatCount(latest.chainedEvents)} audit events checked;{" "}
          {formatCount(status.newJournals)} journals posted since.
        </p>
      ) : null}
      <p className="text-xs text-muted-foreground">
        Runs at least every {formatCount(status.intervalHours)} hours
        {status.newJournalsLimit > 0 ? `, or after ${formatCount(status.newJournalsLimit)} new journals` : ""}, and with every period change.
      </p>
    </>
  );
}
