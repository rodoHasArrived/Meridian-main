/**
 * Portfolio → Obligations: dated expectations and deadlines from loans, bond income, capital calls, cash
 * dividends, intercompany agreements and (where Meridian has a record) trade settlement, on one
 * list. Each source is reported with its own availability; a source that cannot be read is shown
 * as such, never as nothing due. Read-only: nothing here records a payment, runs a receipt queue
 * or reconciliation, opens a case or posts.
 */

import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { CalendarRange } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { PanelReload } from "@/components/ui/panel-reload";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { getObligationAgenda } from "@/lib/api/obligation-agenda.api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import {
  OBLIGATION_AGENDA_FILTERS,
  buildObligationAgendaViewModel,
  type ObligationAgendaFilter,
  type ObligationAgendaRowViewModel,
  type ObligationAgendaTone
} from "@/screens/obligation-agenda.view-model";
import type { LedgerBook } from "@/types";
import type { ObligationAgenda } from "@/types/obligation-agenda.types";

const badgeVariant: Record<ObligationAgendaTone, "default" | "success" | "warning" | "danger"> = {
  default: "default",
  success: "success",
  warning: "warning",
  danger: "danger"
};

const HORIZONS = [30, 90, 180, 365] as const;

const columns: DenseDataTableColumn<ObligationAgendaRowViewModel>[] = [
  { id: "due", label: "Date", render: (row) => <span className="font-mono text-foreground">{row.dueDate}</span> },
  {
    id: "subject",
    label: "Subject",
    render: (row) => (
      <span className="block min-w-0">
        <span className="block font-semibold text-foreground">{row.subject}</span>
        <span className="block text-xs text-muted-foreground">{row.sourceLabel} · {row.eventLabel}</span>
      </span>
    )
  },
  { id: "expected", label: "Expected", align: "right", render: (row) => <span className="font-mono tabular-nums text-foreground" title={row.amountBasis}>{row.expectedLabel}</span> },
  { id: "settled", label: "Received or covered", align: "right", render: (row) => <span className="font-mono tabular-nums text-foreground">{row.settledLabel}</span> },
  { id: "outstanding", label: "Outstanding", align: "right", render: (row) => <span className="font-mono tabular-nums text-foreground">{row.outstandingLabel}</span> },
  {
    id: "attention",
    label: "Status",
    render: (row) => (
      <span className="block">
        <Badge variant={badgeVariant[row.attentionTone]} dot>{row.attentionLabel}</Badge>
        <span className="block text-xs text-muted-foreground">{row.detail}</span>
      </span>
    )
  },
  {
    id: "open",
    label: "Source",
    render: (row) => row.drillThrough
      ? <Link className="text-xs text-primary underline underline-offset-2" to={row.drillThrough} aria-label={`Open ${row.subject} in its owning screen`}>Open</Link>
      : <span className="text-xs text-muted-foreground">{VALUE_STATE_LABELS.notApplicable}</span>
  }
];

function todayIso(): string {
  const now = new Date();
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
}

export function ObligationAgendaScreen({ initial }: { initial?: ObligationAgenda | null } = {}) {
  const [params, setParams] = useSearchParams();
  const ledgerBookId = params.get("ledgerBookId") ?? "";
  const [asOf, setAsOf] = useState<string>(() => initial?.asOf ?? todayIso());
  const [horizonDays, setHorizonDays] = useState<number>(() => initial?.horizonDays ?? 90);
  const [filter, setFilter] = useState<ObligationAgendaFilter>("attention");
  const [sourceFilter, setSourceFilter] = useState("all");
  const [books, setBooks] = useState<LedgerBook[] | null>(null);
  const [booksError, setBooksError] = useState(false);
  const [loaded, setLoaded] = useState<ObligationAgenda | null>(initial ?? null);
  const [loading, setLoading] = useState(initial === undefined);
  const [error, setError] = useState<string | null>(null);
  const pending = useRef<AbortController | null>(null);

  useEffect(() => {
    if (initial !== undefined) return;
    const controller = new AbortController();
    getLedgerBooks({ signal: controller.signal, allowDevelopmentFallback: false })
      .then((result) => { if (!controller.signal.aborted) setBooks(Array.isArray(result) ? result : []); })
      .catch(() => { if (!controller.signal.aborted) { setBooks([]); setBooksError(true); } });
    return () => controller.abort();
  }, [initial]);

  const refresh = useCallback(async () => {
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    setLoading(true);
    setLoaded(null);
    setError(null);
    try {
      const next = await getObligationAgenda({ asOf, horizonDays, ledgerBookId: ledgerBookId || null }, { signal: controller.signal });
      if (controller.signal.aborted) return;
      if (!next || typeof next !== "object" || !Array.isArray(next.items) || !Array.isArray(next.sources)) throw new Error("The host returned no agenda.");
      setLoaded(next);
      setSourceFilter((current) =>
        current === "all" || next.sources.some((source) =>
          source.source === current && (source.status === "Included" || source.status === "Partial"))
          ? current
          : "all");
    } catch (reason) {
      // A failed read is not "nothing due": drop the previous figures and say so.
      if (!controller.signal.aborted) {
        setLoaded(null);
        setError(reason instanceof Error ? reason.message : "Request failed.");
      }
    } finally {
      if (!controller.signal.aborted) setLoading(false);
    }
  }, [asOf, horizonDays, ledgerBookId]);

  useEffect(() => {
    if (initial !== undefined) return;
    void refresh();
    return () => pending.current?.abort();
  }, [initial, refresh]);

  const view = useMemo(() => buildObligationAgendaViewModel(loaded, filter, sourceFilter), [loaded, filter, sourceFilter]);
  const selectBook = (value: string) => setParams((current) => {
    const next = new URLSearchParams(current);
    if (value) next.set("ledgerBookId", value); else next.delete("ledgerBookId");
    return next;
  });

  return (
    <Card className="panel-surface">
      <CardHeader className="gap-3 sm:flex-row sm:items-start sm:justify-between">
        <div>
          <CardTitle className="flex items-center gap-2 text-base">
            <CalendarRange className="h-4 w-4 text-primary" aria-hidden="true" />
            Obligations
          </CardTitle>
          <CardDescription>What is expected, when, and whether the owning record shows it received or resolved: loan debt service, bond income, investor capital-call funding, cash dividends and intercompany deadlines.</CardDescription>
        </div>
        <PanelReload reload={() => (initial === undefined ? refresh() : undefined)} failed={error !== null} busy={loading} what="the obligation agenda" className="shrink-0" />
      </CardHeader>
      <CardContent className="space-y-4">
        <div className="flex flex-wrap items-end gap-2">
          <label className="grid gap-1 text-xs font-medium text-muted-foreground">As of
            <input type="date" value={asOf} aria-label="Agenda as of" onChange={(event) => event.target.value && setAsOf(event.target.value)}
              className="h-8 rounded-md border border-border bg-background px-2 text-sm text-foreground" />
          </label>
          <label className="grid gap-1 text-xs font-medium text-muted-foreground">Look ahead
            <Select value={String(horizonDays)} aria-label="Agenda look-ahead" onChange={(event) => setHorizonDays(Number(event.target.value))}>
              {HORIZONS.map((days) => <option key={days} value={days}>{days} days</option>)}
            </Select>
          </label>
          <label className="grid min-w-56 gap-1 text-xs font-medium text-muted-foreground">Ledger book
            <Select value={ledgerBookId} aria-label="Agenda ledger book" onChange={(event) => selectBook(event.target.value)}>
              <option value="">None (loans and dividends only)</option>
              {ledgerBookId && !books?.some((book) => book.ledgerBookId === ledgerBookId) ? <option value={ledgerBookId}>{ledgerBookId}</option> : null}
              {books?.map((book) => <option key={book.ledgerBookId} value={book.ledgerBookId}>{book.displayName} · {book.baseCurrency}</option>)}
            </Select>
          </label>
          {view.sourceOptions.length > 2 ? (
            <label className="grid gap-1 text-xs font-medium text-muted-foreground">Source
              <Select value={sourceFilter} aria-label="Agenda source" onChange={(event) => setSourceFilter(event.target.value)}>
                {view.sourceOptions.map((option) => <option key={option.id} value={option.id}>{option.label}</option>)}
              </Select>
            </label>
          ) : null}
        </div>
        {booksError ? <p role="note" className="text-xs text-warning">Ledger books could not be listed; bond income, capital calls and intercompany deadlines need one.</p> : null}

        <span className="sr-only" aria-live="polite">{loading ? "Loading the obligation agenda." : view.announcement}</span>
        {error ? <StatusBanner tone="danger" role="alert" title="Obligation agenda could not be loaded" detail={`${error} Retry, or confirm the workstation host is reachable.`} /> : null}
        {loading && !loaded ? <p role="status" className="text-sm text-muted-foreground">Loading the obligation agenda.</p> : null}

        {view.loaded ? (
          <>
            <StatusBanner tone={view.statusTone === "default" ? "info" : view.statusTone} title={view.statusTitle} detail={view.statusDetail} />
            <ul className="grid gap-2 sm:grid-cols-2 lg:grid-cols-3" aria-label="Agenda sources">
              {view.sources.map((source) => (
                <li key={source.id} className="rounded-md border border-border/60 bg-secondary/25 px-3 py-2 text-xs">
                  <span className="flex items-center justify-between gap-2">
                    <span className="font-semibold text-foreground">{source.label}</span>
                    <Badge variant={badgeVariant[source.tone]}>{source.statusLabel}</Badge>
                  </span>
                  <span className="block text-muted-foreground">{source.countLabel}</span>
                  <span className="block text-muted-foreground">{source.detail}</span>
                </li>
              ))}
            </ul>
            <p className="text-xs text-muted-foreground">{view.methodLabel}</p>
            {view.totals.length > 0 ? (
              <dl className="grid gap-2 sm:grid-cols-2 lg:grid-cols-4" aria-label="Agenda totals by category and currency">
                {view.totals.map((total) => (
                  <div key={total.id} className="rounded-md border border-border/60 bg-secondary/25 px-3 py-2 text-xs">
                    <dt className="font-semibold text-foreground">{total.label}</dt>
                    <dd className="text-muted-foreground">Expected {total.expectedLabel} · received {total.settledLabel}</dd>
                    <dd className="text-muted-foreground">Outstanding {total.outstandingLabel} · past due {total.pastDueLabel}</dd>
                  </div>
                ))}
              </dl>
            ) : null}
            <div role="group" aria-label="Agenda filter" className="flex flex-wrap gap-2">
              {OBLIGATION_AGENDA_FILTERS.map((option) => (
                <Button key={option.id} type="button" size="sm" variant={filter === option.id ? "default" : "outline"}
                  aria-pressed={filter === option.id} onClick={() => setFilter(option.id)}>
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
              ariaLabel="Obligation agenda"
            />
            {view.warnings.map((warning) => <p key={warning} role="note" className="text-xs text-warning">{warning}</p>)}
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}
