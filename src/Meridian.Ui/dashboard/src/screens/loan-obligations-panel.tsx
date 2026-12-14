/**
 * Due obligations for one facility in Portfolio → Loan book: each projected obligation beside the
 * retained receipts that cover it, what remains outstanding, and the latest reconciliation run.
 * Read-only. Nothing here requests a projection, runs a reconciliation, records a payment or posts.
 */

import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { CalendarClock } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { PanelReload } from "@/components/ui/panel-reload";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { getLoanObligations } from "@/lib/api/direct-lending.api";
import {
  buildLoanObligationsViewModel,
  type LoanObligationRowViewModel,
  type LoanObligationTone
} from "@/screens/loan-obligations.view-model";
import type { LoanObligationFulfillment } from "@/types/direct-lending.types";

const badgeVariant: Record<LoanObligationTone, "default" | "success" | "warning" | "danger"> = {
  default: "default",
  success: "success",
  warning: "warning",
  danger: "danger"
};

const HORIZONS = [30, 90, 180, 365] as const;

const columns: DenseDataTableColumn<LoanObligationRowViewModel>[] = [
  { id: "due", label: "Due", render: (row) => <span className="font-mono text-foreground">{row.dueDate}</span> },
  { id: "component", label: "Component", render: (row) => <span className="text-foreground">{row.component}</span> },
  {
    id: "expected",
    label: "Expected",
    align: "right",
    render: (row) => (
      <span className="block font-mono tabular-nums text-foreground">
        {row.expectedLabel}
        {row.amendmentLabel ? <span className="block text-xs text-warning">{row.amendmentLabel}</span> : null}
      </span>
    )
  },
  { id: "covered", label: "Covered by receipts", align: "right", render: (row) => <span className="font-mono tabular-nums text-foreground">{row.coveredLabel}</span> },
  { id: "outstanding", label: "Outstanding", align: "right", render: (row) => <span className="font-mono tabular-nums text-foreground">{row.outstandingLabel}</span> },
  {
    id: "status",
    label: "Status",
    render: (row) => (
      <span className="block">
        <Badge variant={badgeVariant[row.statusTone]} dot>{row.statusLabel}</Badge>
        <span className="block text-xs text-muted-foreground">{row.timingLabel}</span>
      </span>
    )
  },
  { id: "receipts", label: "Receipts", render: (row) => <span className="text-xs text-muted-foreground">{row.receiptsLabel}</span> }
];

function todayIso(): string {
  const now = new Date();
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
}

export function LoanObligationsPanel({ loanId, facilityName, initial, agendaWindow }: { agendaWindow?: { asOf: string; horizonDays: number }; loanId: string; facilityName: string; initial?: LoanObligationFulfillment | null }) {
  const [asOf, setAsOf] = useState<string>(() => initial?.asOf ?? agendaWindow?.asOf ?? todayIso());
  const [horizonDays, setHorizonDays] = useState<number>(() => initial?.horizonDays ?? agendaWindow?.horizonDays ?? 90);
  const [loaded, setLoaded] = useState<LoanObligationFulfillment | null>(initial ?? null);
  const [loading, setLoading] = useState(initial === undefined);
  const [error, setError] = useState<string | null>(null);
  const pending = useRef<AbortController | null>(null);

  const refresh = useCallback(async () => {
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    setLoading(true);
    setError(null);
    try {
      const next = await getLoanObligations(loanId, { asOf, horizonDays }, { signal: controller.signal });
      if (controller.signal.aborted) return;
      if (!next || typeof next !== "object" || !Array.isArray(next.obligations)) throw new Error("The host returned no obligation view.");
      setLoaded(next);
    } catch (reason) {
      // A failed read is not "nothing due": drop the previous facility's figures and say so.
      if (!controller.signal.aborted) {
        setLoaded(null);
        setError(reason instanceof Error ? reason.message : "Request failed.");
      }
    } finally {
      if (!controller.signal.aborted) setLoading(false);
    }
  }, [asOf, horizonDays, loanId]);

  useEffect(() => {
    if (initial !== undefined) return;
    void refresh();
    return () => pending.current?.abort();
  }, [initial, refresh]);

  const view = useMemo(() => buildLoanObligationsViewModel(loaded), [loaded]);
  const headingId = `loan-obligations-${loanId}`;

  return (
    <section className="grid gap-3 rounded-md border border-border/60 p-3" aria-labelledby={headingId}>
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h3 id={headingId} className="flex items-center gap-2 text-sm font-semibold text-foreground">
            <CalendarClock className="h-4 w-4 text-primary" aria-hidden="true" />
            Due obligations · {facilityName}
          </h3>
          <p className="text-xs text-muted-foreground">Expected amounts come from the retained projection run; covered amounts come only from retained receipts.</p>
        </div>
        <div className="flex flex-wrap items-end gap-2">
          <label className="grid gap-1 text-xs font-medium text-muted-foreground">As of
            <input
              type="date"
              value={asOf}
              aria-label="Obligations as of"
              onChange={(event) => event.target.value && setAsOf(event.target.value)}
              className="h-8 rounded-md border border-border bg-background px-2 text-sm text-foreground"
            />
          </label>
          <label className="grid gap-1 text-xs font-medium text-muted-foreground">Look ahead
            <Select value={String(horizonDays)} aria-label="Obligation look-ahead" onChange={(event) => setHorizonDays(Number(event.target.value))}>
              {HORIZONS.map((days) => <option key={days} value={days}>{days} days</option>)}
            </Select>
          </label>
          <PanelReload reload={() => (initial === undefined ? refresh() : undefined)} failed={error !== null} busy={loading} what="the due obligations" />
        </div>
      </div>

      <span className="sr-only" aria-live="polite">{loading ? "Loading due obligations." : view.announcement}</span>

      {error ? (
        <StatusBanner tone="danger" role="alert" title="Due obligations could not be loaded" detail={`${error} Retry, or confirm the direct-lending service is reachable.`} />
      ) : null}
      {loading && !loaded ? <p role="status" className="text-sm text-muted-foreground">Loading due obligations.</p> : null}

      {loaded ? (
        <>
          <StatusBanner tone={view.statusTone === "default" ? "info" : view.statusTone} title={view.statusTitle} detail={view.statusDetail} />
          {view.warnings.map((warning) => <p key={warning} role="note" className="text-xs text-warning">{warning}</p>)}
          {view.available ? (
            <>
              {view.basisLabel ? <p className="text-xs text-muted-foreground">Basis: {view.basisLabel}{view.priorBasisLabel ? ` · compared with ${view.priorBasisLabel}` : ""}</p> : null}
              <p className="text-xs text-muted-foreground">{view.methodLabel}</p>
              {view.totals.length > 0 ? (
                <dl className="grid gap-2 sm:grid-cols-2 lg:grid-cols-4" aria-label="Obligation totals by component and currency">
                  {view.totals.map((total) => (
                    <div key={total.id} className="rounded-md border border-border/60 bg-secondary/25 px-3 py-2 text-xs">
                      <dt className="font-semibold text-foreground">{total.label}</dt>
                      <dd className="text-muted-foreground">Expected {total.expectedLabel} · covered {total.coveredLabel}</dd>
                      <dd className="text-muted-foreground">Outstanding {total.outstandingLabel} · past due {total.pastDueLabel}</dd>
                      {total.excessLabel ? <dd className="text-warning">Received beyond expected {total.excessLabel}</dd> : null}
                    </div>
                  ))}
                </dl>
              ) : null}
              <DenseDataTable
                columns={columns}
                rows={view.rows}
                getRowId={(row) => row.id}
                getRowAriaLabel={(row) => row.ariaLabel}
                emptyText="No obligation in the current projection run falls in this window."
                ariaLabel={`Due obligations for ${facilityName}`}
              />
              {view.unattributed.length > 0 ? (
                <div className="grid gap-1">
                  <h4 className="text-xs font-semibold text-foreground">Receipts not counted toward an obligation</h4>
                  <ul className="grid gap-1 text-xs" aria-label="Receipts not counted toward an obligation">
                    {view.unattributed.map((item) => (
                      <li key={item.id} className="text-muted-foreground">
                        <span className="font-mono text-foreground">{item.settlementDate} {item.amountLabel}</span> · {item.reasonLabel} · {item.reference} — {item.detail}
                      </li>
                    ))}
                  </ul>
                </div>
              ) : null}
              {view.retired.length > 0 ? (
                <div className="grid gap-1">
                  <h4 className="text-xs font-semibold text-foreground">No longer expected under the current terms</h4>
                  <ul className="grid gap-1 text-xs text-muted-foreground" aria-label="Obligations no longer expected under the current terms">
                    {view.retired.map((item) => <li key={item.id}>{item.label}</li>)}
                  </ul>
                </div>
              ) : null}
              {view.reconciliationLabel ? <p className={view.reconciliationTone === "warning" ? "text-xs text-warning" : "text-xs text-muted-foreground"}>{view.reconciliationLabel}</p> : null}
            </>
          ) : null}
        </>
      ) : null}
    </section>
  );
}
