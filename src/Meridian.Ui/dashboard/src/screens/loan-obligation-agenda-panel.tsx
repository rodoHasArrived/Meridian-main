/**
 * Debt-service agenda for Portfolio → Loan book: every facility's obligations on one dated list,
 * past-due and soon-due first, with per-currency totals. Selecting a row opens that facility's own
 * obligation view below the loan table. Read-only: nothing here requests a projection, runs a
 * reconciliation, records a payment or posts.
 */

import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { CalendarRange } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { PanelReload } from "@/components/ui/panel-reload";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { getLoanObligationAgenda } from "@/lib/api/direct-lending.api";
import {
  AGENDA_FILTERS,
  buildLoanObligationAgendaViewModel,
  type LoanObligationAgendaFilter,
  type LoanObligationAgendaRowViewModel,
  type LoanObligationAgendaTone
} from "@/screens/loan-obligation-agenda.view-model";
import type { LoanObligationAgenda } from "@/types/direct-lending.types";

const badgeVariant: Record<LoanObligationAgendaTone, "default" | "success" | "warning" | "danger"> = {
  default: "default",
  success: "success",
  warning: "warning",
  danger: "danger"
};

const HORIZONS = [30, 90, 180, 365] as const;

const columns: DenseDataTableColumn<LoanObligationAgendaRowViewModel>[] = [
  { id: "due", label: "Due", render: (row) => <span className="font-mono text-foreground">{row.dueDate}</span> },
  { id: "facility", label: "Facility", render: (row) => <span className="font-semibold text-foreground">{row.facilityLabel}</span> },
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
    id: "attention",
    label: "Status",
    render: (row) => (
      <span className="block">
        <Badge variant={badgeVariant[row.attentionTone]} dot>{row.attentionLabel}</Badge>
        <span className="block text-xs text-muted-foreground">{row.detailLabel}</span>
      </span>
    )
  }
];

function todayIso(): string {
  const now = new Date();
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
}

export function LoanObligationAgendaPanel({
  selectedLoanId,
  onSelectLoan,
  initial
}: {
  selectedLoanId?: string;
  onSelectLoan: (loanId: string, window: { asOf: string; horizonDays: number }) => void;
  initial?: LoanObligationAgenda | null;
}) {
  const [asOf, setAsOf] = useState<string>(() => initial?.asOf ?? todayIso());
  const [horizonDays, setHorizonDays] = useState<number>(() => initial?.horizonDays ?? 90);
  const [filter, setFilter] = useState<LoanObligationAgendaFilter>("attention");
  const [loaded, setLoaded] = useState<LoanObligationAgenda | null>(initial ?? null);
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
      const next = await getLoanObligationAgenda({ asOf, horizonDays }, { signal: controller.signal });
      if (controller.signal.aborted) return;
      if (!next || typeof next !== "object" || !Array.isArray(next.items) || !Array.isArray(next.loans)) throw new Error("The host returned no agenda.");
      if (next.asOf !== asOf || next.horizonDays !== horizonDays) throw new Error("The host returned a different agenda window.");
      setLoaded(next);
    } catch (reason) {
      // A failed read is not "nothing due": drop the previous figures and say so.
      if (!controller.signal.aborted) {
        setLoaded(null);
        setError(reason instanceof Error ? reason.message : "Request failed.");
      }
    } finally {
      if (!controller.signal.aborted) setLoading(false);
    }
  }, [asOf, horizonDays]);

  useEffect(() => {
    if (initial !== undefined) return;
    void refresh();
    return () => pending.current?.abort();
  }, [initial, refresh]);

  const current = loaded?.asOf === asOf && loaded.horizonDays === horizonDays ? loaded : null;
  const view = useMemo(() => buildLoanObligationAgendaViewModel(current, filter), [current, filter]);
  const selectLoan = (loanId: string) => {
    if (current) onSelectLoan(loanId, { asOf: current.asOf, horizonDays: current.horizonDays });
  };
  const selectedRowId = view.rows.find((row) => row.loanId === selectedLoanId)?.id ?? null;

  return (
    <section className="grid gap-3 rounded-md border border-border/60 p-3" aria-labelledby="loan-obligation-agenda-heading">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h3 id="loan-obligation-agenda-heading" className="flex items-center gap-2 text-sm font-semibold text-foreground">
            <CalendarRange className="h-4 w-4 text-primary" aria-hidden="true" />
            Debt-service agenda
          </h3>
          <p className="text-xs text-muted-foreground">Every facility&apos;s projected obligations beside the retained receipts that cover them. Select a row to open that facility.</p>
        </div>
        <div className="flex flex-wrap items-end gap-2">
          <label className="grid gap-1 text-xs font-medium text-muted-foreground">As of
            <input
              type="date"
              value={asOf}
              aria-label="Agenda as of"
              onChange={(event) => event.target.value && setAsOf(event.target.value)}
              className="h-8 rounded-md border border-border bg-background px-2 text-sm text-foreground"
            />
          </label>
          <label className="grid gap-1 text-xs font-medium text-muted-foreground">Look ahead
            <Select value={String(horizonDays)} aria-label="Agenda look-ahead" onChange={(event) => setHorizonDays(Number(event.target.value))}>
              {HORIZONS.map((days) => <option key={days} value={days}>{days} days</option>)}
            </Select>
          </label>
          <PanelReload reload={() => (initial === undefined ? refresh() : undefined)} failed={error !== null} busy={loading} what="the debt-service agenda" />
        </div>
      </div>

      <span className="sr-only" aria-live="polite">{loading ? "Loading the debt-service agenda." : view.announcement}</span>

      {error ? (
        <StatusBanner tone="danger" role="alert" title="Debt-service agenda could not be loaded" detail={`${error} Retry, or confirm the direct-lending service is reachable.`} />
      ) : null}
      {loading && !current ? <p role="status" className="text-sm text-muted-foreground">Loading the debt-service agenda.</p> : null}

      {view.loaded ? (
        <>
          <StatusBanner tone={view.statusTone === "default" ? "info" : view.statusTone} title={view.statusTitle} detail={view.statusDetail} />
          {view.warnings.map((warning) => <p key={warning} role="note" className="text-xs text-warning">{warning}</p>)}
          <p className="text-xs text-muted-foreground">{view.methodLabel}</p>
          {view.totals.length > 0 ? (
            <dl className="grid gap-2 sm:grid-cols-2 lg:grid-cols-4" aria-label="Agenda totals by component and currency">
              {view.totals.map((total) => (
                <div key={total.id} className="rounded-md border border-border/60 bg-secondary/25 px-3 py-2 text-xs">
                  <dt className="font-semibold text-foreground">{total.label}</dt>
                  <dd className="text-muted-foreground">{total.loansLabel}</dd>
                  <dd className="text-muted-foreground">Expected {total.expectedLabel} · covered {total.coveredLabel}</dd>
                  <dd className="text-muted-foreground">Outstanding {total.outstandingLabel} · past due {total.pastDueLabel}</dd>
                  {total.excessLabel ? <dd className="text-warning">Received beyond expected {total.excessLabel}</dd> : null}
                </div>
              ))}
            </dl>
          ) : null}
          <div role="group" aria-label="Agenda filter" className="flex flex-wrap gap-2">
            {AGENDA_FILTERS.map((option) => (
              <Button
                key={option.id}
                type="button"
                size="sm"
                variant={filter === option.id ? "default" : "outline"}
                aria-pressed={filter === option.id}
                onClick={() => setFilter(option.id)}
              >
                {option.label} ({view.counts[option.id]})
              </Button>
            ))}
          </div>
          <DenseDataTable
            columns={columns}
            rows={view.rows}
            getRowId={(row) => row.id}
            getRowAriaLabel={(row) => row.ariaLabel}
            emptyText={view.emptyText}
            ariaLabel="Debt-service agenda"
            selectedRowId={selectedRowId}
            onRowSelect={(row) => selectLoan(row.loanId)}
          />
          {view.loanNotices.length > 0 ? (
            <div className="grid gap-1">
              <h4 className="text-xs font-semibold text-foreground">Facilities to review</h4>
              <ul className="grid gap-1 text-xs" aria-label="Facilities whose obligations are incomplete on this agenda">
                {view.loanNotices.map((notice) => (
                  <li key={notice.id} className={notice.tone === "danger" ? "text-danger" : "text-warning"}>
                    <button type="button" className="underline underline-offset-2" onClick={() => selectLoan(notice.loanId)}>{notice.label}</button>
                    {notice.detail ? <span className="text-muted-foreground"> — {notice.detail}</span> : null}
                  </li>
                ))}
              </ul>
            </div>
          ) : null}
        </>
      ) : null}
    </section>
  );
}
