/**
 * Direct-lending loan book for Portfolio → Loan book.
 *
 * Portfolio totals, a status census and one row per facility, plus the servicing record of the
 * selected facility: set-up, activation, drawdowns, accruals, payments, servicing journals and
 * reconciliation (loan-facility-setup.tsx, loan-servicing-panel.tsx). Fees, collateral, PIK,
 * write-offs, restructures and servicer statements have no client here and are named as absent in
 * the operator guide rather than stubbed.
 */

import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { ContractualCashFlowWorkbench } from "@/components/meridian/contractual-cash-flow-workbench";
import { FacilityEditor } from "./facility-editor";
import { FinancialArrangementBuilder } from "@/components/meridian/financial-arrangement-builder";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { Landmark } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { StatusBanner } from "@/components/ui/status-banner";
import { PanelReload } from "@/components/ui/panel-reload";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { cn } from "@/lib/utils";
import { getLoanPortfolioSummary } from "@/lib/api/direct-lending.api";
import {
  buildLoanBookViewModel,
  type LoanBookRowViewModel,
  type LoanBookTone
} from "@/screens/loan-book-screen.view-model";
import type { LoanPortfolioSummary } from "@/types/direct-lending.types";
import { LoanMaturityView, maturityBucketId } from "@/screens/loan-maturity-view";
import { LoanIndexFixingSection } from "@/screens/loan-index-fixings";
import { LoanFacilitySetup } from "@/screens/loan-facility-setup";
import { LoanServicingPanel } from "@/screens/loan-servicing-panel";
import { LoanObligationsPanel } from "@/screens/loan-obligations-panel";
import { LoanObligationAgendaPanel } from "@/screens/loan-obligation-agenda-panel";

const toneClassName: Record<LoanBookTone, string> = {
  default: "text-foreground",
  success: "text-success",
  warning: "text-warning",
  danger: "text-danger"
};

const badgeVariant: Record<LoanBookTone, "default" | "success" | "warning" | "danger"> = {
  default: "default",
  success: "success",
  warning: "warning",
  danger: "danger"
};

const loanColumns: DenseDataTableColumn<LoanBookRowViewModel>[] = [
  {
    id: "facility",
    label: "Facility",
    render: (row) => (
      <span className="block min-w-0">
        <span className="block font-semibold text-foreground">{row.facilityName}</span>
        <span className="block text-xs text-muted-foreground">{row.borrowerName}</span>
      </span>
    )
  },
  {
    id: "status",
    label: "Status",
    render: (row) => (
      <Badge variant={badgeVariant[row.statusTone]} dot>
        {row.statusLabel}
      </Badge>
    )
  },
  {
    id: "commitment",
    label: "Commitment",
    align: "right",
    render: (row) => <span className="font-mono tabular-nums text-foreground">{row.commitmentLabel}</span>
  },
  {
    id: "principal",
    label: "Principal outstanding",
    align: "right",
    render: (row) => (
      <span className="font-mono tabular-nums text-foreground">{row.principalOutstandingLabel}</span>
    )
  },
  {
    id: "interest",
    label: "Interest accrued",
    align: "right",
    render: (row) => <span className="font-mono tabular-nums text-foreground">{row.interestAccruedLabel}</span>
  },
  {
    id: "prepaid-interest",
    label: "Prepaid interest",
    align: "right",
    render: (row) => <span className="font-mono tabular-nums text-foreground">{row.prepaidInterestLabel}</span>
  },
  {
    id: "unapplied-cash",
    label: "Unapplied cash",
    align: "right",
    render: (row) => <span className="font-mono tabular-nums text-foreground">{row.unappliedCashLabel}</span>
  },
  {
    id: "available",
    label: "Available to draw",
    align: "right",
    render: (row) => <span className="font-mono tabular-nums text-foreground">{row.availableToDrawLabel}</span>
  },
  {
    id: "maturity",
    label: "Maturity",
    render: (row) => <span className="font-mono text-muted-foreground">{row.maturityLabel}</span>
  },
  {
    id: "last-payment",
    label: "Last payment",
    render: (row) => <span className="font-mono text-muted-foreground">{row.lastPaymentLabel}</span>
  }
];

function errorMessage(reason: unknown): string {
  return reason instanceof Error ? reason.message : "Request failed.";
}

export function LoanBookScreen({ summary }: { summary?: LoanPortfolioSummary | null } = {}) {
  const [loaded, setLoaded] = useState<LoanPortfolioSummary | null>(null);
  const [loading, setLoading] = useState(summary === undefined);
  const [error, setError] = useState<string | null>(null);
  const [setupOpen, setSetupOpen] = useState(false);
  /** Bumped after a servicing change so the obligation views are read again. */
  const [servicingVersion, setServicingVersion] = useState(0);
  const pendingRead = useRef<AbortController | null>(null);
  const [maturityFilter, setMaturityFilter] = useState<string | null>(() => new URLSearchParams(window.location.search).get("loanMaturity"));
  const [selectedLoanId, setSelectedLoanId] = useState<string>(() => new URLSearchParams(window.location.search).get("loanFacility") ?? "");
  const [agendaWindow, setAgendaWindow] = useState<{ asOf: string; horizonDays: number }>();
  const updateSelection = (filter: string | null, loanId = selectedLoanId, selectedWindow?: typeof agendaWindow) => {
    if (selectedWindow || loanId !== selectedLoanId) setAgendaWindow(selectedWindow);
    setMaturityFilter(filter);
    setSelectedLoanId(loanId);
    const url = new URL(window.location.href);
    if (filter) url.searchParams.set("loanMaturity", filter); else url.searchParams.delete("loanMaturity");
    if (loanId) url.searchParams.set("loanFacility", loanId); else url.searchParams.delete("loanFacility");
    window.history.pushState(window.history.state, "", url);
  };
  useEffect(() => {
    const restore = () => {
      const query = new URLSearchParams(window.location.search);
      setMaturityFilter(query.get("loanMaturity"));
      setAgendaWindow(undefined);
      setSelectedLoanId(query.get("loanFacility") ?? "");
    };
    window.addEventListener("popstate", restore);
    return () => window.removeEventListener("popstate", restore);
  }, []);

  const refresh = useCallback(async () => {
    pendingRead.current?.abort();
    const controller = new AbortController();
    pendingRead.current = controller;
    setLoading(true);
    setError(null);
    try {
      const next = await getLoanPortfolioSummary({ signal: controller.signal });
      if (!controller.signal.aborted) setLoaded(next);
    } catch (reason) {
      // A failed read is not an empty loan book, so say what went wrong. A book loaded earlier stays,
      // labelled as such: removing it would close an open servicing form and lose its retry identity.
      if (!controller.signal.aborted) {
        setError(errorMessage(reason));
      }
    } finally {
      if (!controller.signal.aborted) setLoading(false);
    }
  }, []);

  useEffect(() => {
    if (summary !== undefined) {
      return;
    }

    void refresh();
    return () => pendingRead.current?.abort();
  }, [refresh, summary]);

  const resolved = summary !== undefined ? summary : loaded;
  const view = useMemo(() => buildLoanBookViewModel(resolved), [resolved]);
  const selectedBucket = resolved?.maturityBuckets?.find((bucket) => maturityBucketId(bucket) === maturityFilter);
  const filteredRows = maturityFilter ? view.rows.filter((row) => selectedBucket?.loanIds.includes(row.loanId)) : view.rows;

  return (
    <Card className="panel-surface">
      <CardHeader className="gap-3 sm:flex-row sm:items-start sm:justify-between">
        <div>
          <CardTitle className="flex items-center gap-2 text-base">
            <Landmark className="h-4 w-4 text-primary" aria-hidden="true" />
            {view.title}
          </CardTitle>
          <CardDescription>{view.description}</CardDescription>
        </div>
        <PanelReload reload={() => (summary === undefined ? refresh() : undefined)} failed={error !== null} busy={loading} what="the loan book" className="shrink-0" />
      </CardHeader>
      <CardContent className="space-y-4">
        <span className="sr-only" aria-live="polite">
          {view.statusAnnouncement}
        </span>

        {error ? (
          <StatusBanner
            tone="danger"
            role="alert"
            title="Loan book could not be loaded"
            detail={`${error} Retry, or confirm the direct-lending service is reachable.${view.loaded ? " The figures below were loaded earlier." : ""}`}
          />
        ) : null}

        {loading && !view.loaded ? (
          <p role="status" className="text-sm text-muted-foreground">
            Loading the direct-lending loan book.
          </p>
        ) : null}

        {view.loaded && summary === undefined ? (
          <div className="grid gap-3">
            <Button type="button" size="sm" variant="outline" className="justify-self-start" aria-expanded={setupOpen} onClick={() => setSetupOpen((value) => !value)}>
              {setupOpen ? "Close facility setup" : "Set up a facility"}
            </Button>
            {setupOpen ? <LoanFacilitySetup onCreated={(loan) => {
              setSetupOpen(false);
              // Clear any maturity filter so the new facility is visible as well as selected.
              updateSelection(null, loan.loanId);
              void refresh();
            }} /> : null}
          </div>
        ) : null}

        {view.loaded ? (
          <>
            <div className="grid grid-cols-2 gap-3 sm:grid-cols-4 lg:grid-cols-8">
              {view.metrics.map((metric) => (
                <div
                  key={metric.id}
                  role="group"
                  aria-label={metric.ariaLabel}
                  className="rounded-md border border-border/60 bg-secondary/25 px-3 py-2 text-center"
                >
                  <div className="text-xs text-muted-foreground">{metric.label}</div>
                  <div className={cn("mt-1 font-mono text-lg font-semibold tabular-nums", toneClassName[metric.tone])}>
                    {metric.value}
                  </div>
                </div>
              ))}
            </div>

            {view.currencyNotice ? <p className="text-sm text-muted-foreground">{view.currencyNotice}</p> : null}

            {resolved ? <LoanMaturityView summary={resolved} selectedId={maturityFilter} onSelect={(id) => updateSelection(id)} /> : null}

            {/* Dated obligations across the book; choosing one opens that facility's own obligation view below. */}
            {summary === undefined ? <LoanObligationAgendaPanel key={servicingVersion} selectedLoanId={selectedLoanId} onSelectLoan={(id, dates) => updateSelection(maturityFilter, id, dates)} /> : null}

            <DenseDataTable
              columns={loanColumns}
              rows={filteredRows}
              getRowId={(row) => row.loanId}
              getRowAriaLabel={(row) => row.ariaLabel}
              emptyText={view.emptyText}
              ariaLabel={view.tableAriaLabel}
              selectedRowId={selectedLoanId}
              onRowSelect={(row) => updateSelection(maturityFilter, row.loanId)}
            />
            {maturityFilter ? <p className="text-xs text-muted-foreground">Showing {filteredRows.length} of {view.rows.length} loaded facilities.</p> : null}
            {selectedLoanId && !filteredRows.some((row) => row.loanId === selectedLoanId) ? <p className="text-xs text-warning" role="status">The selected facility is outside the maturity filter or unavailable; its selection is retained.</p> : null}
            <LoanScenarioSection servicingVersion={servicingVersion} onServiced={summary === undefined ? () => { setServicingVersion((value) => value + 1); void refresh(); } : undefined} agendaWindow={agendaWindow} loanId={selectedLoanId} onSelect={(id) => updateSelection(maturityFilter, id)} loans={view.rows.map((row) => ({ loanId: row.loanId, facilityName: row.facilityName, currency: row.currency }))} />
            {summary === undefined ? <LoanIndexFixingSection /> : null}
          </>
        ) : null}
        <HypotheticalArrangementSection />
      </CardContent>
    </Card>
  );
}

/** The builder is opened on demand: it calls its template route only when an operator asks for it. */
function HypotheticalArrangementSection() {
  const [open, setOpen] = useState(false);
  return (
    <div className="mt-4 grid gap-3">
      <Button type="button" size="sm" variant="outline" className="justify-self-start" aria-expanded={open} onClick={() => setOpen((value) => !value)}>
        {open ? "Close hypothetical arrangement builder" : "Model a hypothetical loan or bond"}
      </Button>
      {open ? <FinancialArrangementBuilder /> : null}
    </div>
  );
}

/**
 * Servicing record, due obligations and cash-flow scenarios for one facility. The loan is chosen
 * explicitly; the obligation view only reads retained records.
 */
function LoanScenarioSection({ loans, loanId, onSelect, agendaWindow, servicingVersion, onServiced }: { servicingVersion: number; onServiced?: () => void; agendaWindow?: { asOf: string; horizonDays: number }; loans: Array<{ loanId: string; facilityName: string; currency: string }>; loanId: string; onSelect: (id: string) => void }) {
  const selected = loans.find((loan) => loan.loanId === loanId) ?? null;
  if (loans.length === 0) return null;
  // A facility is chosen by name. The loan identifier is appended only when two facilities share
  // a name (or one has none), where the name alone could not tell them apart.
  const nameCounts = new Map<string, number>();
  for (const loan of loans) {
    const name = loan.facilityName.trim();
    nameCounts.set(name, (nameCounts.get(name) ?? 0) + 1);
  }
  const optionLabel = (loan: { loanId: string; facilityName: string }) => {
    const name = loan.facilityName.trim();
    if (!name) return loan.loanId;
    return (nameCounts.get(name) ?? 0) > 1 ? `${name} · ${loan.loanId}` : name;
  };
  return (
    <div className="mt-4 grid gap-3" aria-label="Selected facility">
      <label className="grid max-w-md gap-1 text-xs font-medium text-muted-foreground">Facility to service and review
        <Select value={loanId} aria-label="Scenario facility" onChange={(event) => onSelect(event.target.value)}>
          <option value="">Select a facility</option>
          {loans.map((loan) => <option key={loan.loanId} value={loan.loanId} title={loan.loanId}>{optionLabel(loan)}</option>)}
        </Select>
      </label>
      {selected && onServiced ? <LoanServicingPanel key={`servicing-${selected.loanId}`} loanId={selected.loanId} facilityName={selected.facilityName} currency={selected.currency} onChanged={onServiced} /> : null}
      {selected ? <FacilityEditor key={selected.loanId} loanId={selected.loanId} /> : null}
      {selected ? <LoanObligationsPanel key={`${selected.loanId}/${agendaWindow?.asOf}/${agendaWindow?.horizonDays}/${servicingVersion}`} agendaWindow={agendaWindow} loanId={selected.loanId} facilityName={selected.facilityName} /> : null}
      {selected ? <ContractualCashFlowWorkbench subjectKind="Loan" subjectId={selected.loanId} subjectLabel={selected.facilityName} /> : null}
    </div>
  );
}
