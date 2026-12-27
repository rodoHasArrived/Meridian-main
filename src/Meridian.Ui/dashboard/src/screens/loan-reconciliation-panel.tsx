/**
 * Reconciles one facility's projected cash against the cash retained for it, and records why each
 * difference is accepted. A resolution explains a difference; it changes no balance or receipt.
 */
import { useCallback, useEffect, useRef, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { PanelReload } from "@/components/ui/panel-reload";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { useCommandIdentity } from "@/hooks/use-command-identity";
import { formatTimestamp } from "@/lib/format";
import {
  getLoanProjections,
  getLoanReconciliationExceptions,
  getLoanReconciliationResults,
  getLoanReconciliationRuns,
  reconcileLoan,
  resolveLoanReconciliationException,
  updateLoanProjection
} from "@/lib/api/loan-servicing.api";
import { buildReconciliationRows, isOpenException, type LoanReconciliationRow } from "@/screens/loan-servicing.view-model";
import type { LoanCurrency } from "@/types/direct-lending.types";
import type { LoanProjectionRun, LoanReconciliationRun } from "@/types/loan-servicing.types";

const message = (reason: unknown) => (reason instanceof Error ? reason.message : "Request failed.");

export function LoanReconciliationPanel({ loanId, currency, servicingRevision, canManage, onChanged }: { loanId: string; currency: LoanCurrency; servicingRevision: number; canManage: boolean; onChanged: () => void }) {
  const [runs, setRuns] = useState<LoanReconciliationRun[] | null>(null);
  const [projections, setProjections] = useState<LoanProjectionRun[]>([]);
  const [runId, setRunId] = useState("");
  const [rows, setRows] = useState<LoanReconciliationRow[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [commandError, setCommandError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const pending = useRef<AbortController | null>(null);
  const { identify, settle } = useCommandIdentity();

  /** Reads the runs and one run's results; without a choice, the most recent run. */
  const load = useCallback(async (chosen?: string) => {
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    const options = { signal: controller.signal };
    setError(null);
    try {
      const [allRuns, nextProjections] = await Promise.all([getLoanReconciliationRuns(loanId, options), getLoanProjections(loanId, options)]);
      const nextRuns = [...allRuns].sort((left, right) => right.requestedAt.localeCompare(left.requestedAt));
      const selected = nextRuns.find((run) => run.reconciliationRunId === chosen) ?? nextRuns[0];
      const nextRows = selected
        ? buildReconciliationRows(...await Promise.all([getLoanReconciliationResults(selected.reconciliationRunId, options), getLoanReconciliationExceptions(options)]), currency)
        : [];
      if (controller.signal.aborted) return;
      setRuns(nextRuns);
      setProjections([...nextProjections].sort((left, right) => right.generatedAt.localeCompare(left.generatedAt)));
      setRunId(selected?.reconciliationRunId ?? "");
      setRows(nextRows);
    } catch (reason) {
      if (controller.signal.aborted) return;
      setRows(null);
      setError(message(reason));
    }
  }, [currency, loanId]);

  useEffect(() => {
    void load();
    return () => pending.current?.abort();
  }, [load]);

  async function run(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const data = new FormData(event.currentTarget);
    const request = { amountTolerance: Number(data.get("amount")), dateToleranceDays: Number(data.get("days")) };
    setBusy(true);
    setCommandError(null);
    try {
      const created = await reconcileLoan(loanId, request, identify("reconcile", request));
      settle();
      await load(created.reconciliationRunId);
      onChanged();
    } catch (reason) {
      setCommandError(message(reason));
    } finally {
      setBusy(false);
    }
  }

  async function project() {
    setBusy(true);
    setCommandError(null);
    try {
      await updateLoanProjection(loanId, identify("project", servicingRevision));
      settle();
      await load(runId || undefined);
      onChanged();
    } catch (reason) {
      setCommandError(message(reason));
    } finally {
      setBusy(false);
    }
  }

  async function resolve(exceptionId: string, note: string) {
    setBusy(true);
    setCommandError(null);
    try {
      await resolveLoanReconciliationException(exceptionId, note);
      await load(runId);
      onChanged();
    } catch (reason) {
      setCommandError(message(reason));
    } finally {
      setBusy(false);
    }
  }

  const latest = projections[0];
  const outdated = latest !== undefined && latest.servicingRevision < servicingRevision;
  const selected = runs?.find((candidate) => candidate.reconciliationRunId === runId);
  const open = rows?.filter((row) => isOpenException(row.exception)).length ?? 0;
  return (
    <section aria-label="Loan reconciliation" className="grid gap-2">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h4 className="text-sm font-semibold text-foreground">Reconciliation</h4>
          <p className="text-xs text-muted-foreground">Compares projected cash due to date with recorded cash. If no projection exists, running it creates one.</p>
        </div>
        <PanelReload reload={() => load(runId || undefined)} failed={error !== null} busy={busy} what="loan reconciliation" />
      </div>
      {outdated ? (
        <div className="grid gap-2">
          <StatusBanner tone="warning" role="note" title="Projected cash is out of date"
            detail={`The projection from ${formatTimestamp(latest.generatedAt)} was made before later servicing, so differences may only reflect old balances. Update it before explaining them. With a loan database, a new projection starts today and no longer lists amounts already due.`} />
          {canManage ? <Button type="button" size="sm" variant="outline" className="justify-self-start" disabled={busy} onClick={() => void project()}>Update projected cash</Button> : null}
        </div>
      ) : null}
      {canManage ? (
        <form aria-label="Run loan reconciliation" className="flex flex-wrap items-end gap-2" onSubmit={(event) => void run(event)}>
          <label className="grid gap-1 text-xs font-medium text-muted-foreground">Amount tolerance<Input name="amount" type="number" min="0" step="any" defaultValue="0" required /></label>
          <label className="grid gap-1 text-xs font-medium text-muted-foreground">Date tolerance (days)<Input name="days" type="number" min="0" step="1" defaultValue="0" required /></label>
          <Button type="submit" size="sm" variant="outline" busy={busy} busyLabel="Working…">Run reconciliation</Button>
        </form>
      ) : null}
      {error ? <StatusBanner tone="danger" role="alert" title="Reconciliation could not be loaded" detail={error} /> : null}
      {commandError ? <StatusBanner tone="danger" role="alert" title="The reconciliation action did not complete" detail={commandError} /> : null}
      {runs?.length === 0 && !error ? <p className="text-sm text-muted-foreground">This facility has not been reconciled.</p> : null}
      {runs && runs.length > 1 ? (
        <label className="grid max-w-md gap-1 text-xs font-medium text-muted-foreground">Reconciliation run
          <Select value={runId} disabled={busy} onChange={(event) => void load(event.target.value)}>
            {runs.map((item) => <option key={item.reconciliationRunId} value={item.reconciliationRunId}>{formatTimestamp(item.requestedAt)}</option>)}
          </Select>
        </label>
      ) : null}
      {rows && selected ? (
        <>
          <p role="status" className="text-xs text-muted-foreground">
            {selected.asOfDate ? `As of ${selected.asOfDate}: ` : ""}{rows.filter((row) => row.matched).length} matched, {rows.filter((row) => !row.matched).length} different, {open} awaiting an explanation.
          </p>
          <ul className="grid gap-2" aria-label="Reconciliation results">
            {rows.map((row) => <ResultRow key={row.id} row={row} canResolve={canManage} busy={busy} onResolve={resolve} />)}
          </ul>
        </>
      ) : null}
    </section>
  );
}

function ResultRow({ row, canResolve, busy, onResolve }: { row: LoanReconciliationRow; canResolve: boolean; busy: boolean; onResolve: (exceptionId: string, note: string) => Promise<void> }) {
  const exception = row.exception;
  return (
    <li className="grid gap-1 rounded-md border border-border/60 p-2 text-xs">
      <p className={row.matched ? "font-semibold text-foreground" : "font-semibold text-warning"}>{row.label}{row.dates ? <span className="font-normal text-muted-foreground"> · {row.dates}</span> : null}</p>
      <p className="text-muted-foreground">Expected <span className="font-mono text-foreground">{row.expected}</span> · recorded <span className="font-mono text-foreground">{row.actual}</span> · difference <span className="font-mono text-foreground">{row.variance}</span></p>
      {row.notes ? <p className="text-muted-foreground">{row.notes}</p> : null}
      {exception && !isOpenException(exception) ? <p className="text-foreground">Explained{exception.assignedTo ? ` by ${exception.assignedTo}` : ""}: {exception.resolutionNote}</p> : null}
      {exception && isOpenException(exception) && canResolve ? (
        <form aria-label={`Explain ${row.label}`} className="flex flex-wrap items-end gap-2" onSubmit={(event) => {
          event.preventDefault();
          void onResolve(exception.exceptionId, String(new FormData(event.currentTarget).get("note") ?? "").trim());
        }}>
          <label className="grid min-w-64 flex-1 gap-1 font-medium text-muted-foreground">Why this difference is accepted<Input name="note" required pattern=".*\S.*" /></label>
          <Button type="submit" size="sm" variant="outline" disabled={busy}>Record explanation</Button>
        </form>
      ) : null}
    </li>
  );
}
