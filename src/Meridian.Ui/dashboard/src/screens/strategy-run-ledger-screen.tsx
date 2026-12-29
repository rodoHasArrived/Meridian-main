import { clearRunSelection, investigationPath } from "@/lib/run-context";
import { usePageRefreshPhase } from "@/lib/page-trust-context";
import { useLayoutEffect, useMemo, useRef, useState } from "react";
import { Search } from "lucide-react";
import { Link, useSearchParams } from "react-router-dom";
import { FinancialRecordExplorerShell } from "@/components/meridian/financial-record-explorer";
import { AccountingTrialBalanceSelectedDetailPanel, trialBalanceColumns } from "@/components/accounting/TrialBalanceRowDetail";
import { TrialBalanceTable } from "@/components/accounting";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { Combobox } from "@/components/ui/combobox";
import { getFinancialRecordExplorer, getRunLedgerJournal, getRunTrialBalance } from "@/lib/api";
import { describeApiError, type ApiErrorDisplay } from "@/lib/api-errors";
import { DENSE_VIRTUALIZATION_THRESHOLD } from "@/lib/dense-table-virtualization";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { utcDayOfInstant } from "@/lib/local-date";
import { isIsoDate } from "@/lib/reporting-periods";
import { cn } from "@/lib/utils";
import { workstationRunLedgerExportEndpoint } from "@/lib/workstation-endpoints";
import { STRATEGY_RUN_LEDGER_RUN_SELECT_ID } from "@/app-shell.operating-scope";
import {
  buildAccountingLedgerJournalEvidenceViewState,
  buildAccountingTrialBalanceViewState,
  type AccountingBasisBridgeViewState
} from "@/screens/accounting-screen.view-model";
import {
  DEFAULT_ACCOUNTING_BASIS,
  resolveAvailableAccountingBasis
} from "@/screens/accounting-screen.view-model.shared";
import type {
  AccountingBasisKind,
  FinancialRecordExplorerDto,
  LedgerJournalLine,
  LedgerTrialBalanceLine
} from "@/types";

// Only the server's scope and row ownership attest to this proof. Saved views
// deliberately cover other accessible runs and must remain available for navigation.
function matchesRun(explorer: FinancialRecordExplorerDto, runId: string): boolean {
  const scopes = explorer.scopeItems.filter((item) => /^run( id)?$/i.test(item.label.trim()));
  return explorer.explorerId === "ledger" && scopes.length === 1 && scopes[0].value === runId
    && explorer.rows.every((row) => row.sourceRunId === runId);
}

function isTrialLine(line: LedgerTrialBalanceLine): boolean {
  return typeof line?.accountName === "string" && typeof line.accountType === "string"
    && Number.isFinite(line.balance) && Number.isSafeInteger(line.entryCount) && line.entryCount >= 0;
}

function isJournalLine(line: LedgerJournalLine, asOfDate: string): boolean {
  if (typeof line?.journalEntryId !== "string" || !line.journalEntryId.trim()
    || !Number.isFinite(line.totalDebits) || !Number.isFinite(line.totalCredits)
    || !Number.isSafeInteger(line.lineCount) || line.lineCount < 0) return false;
  // A DateTimeOffset without its offset cannot prove the UTC posting day.
  if (typeof line.timestamp !== "string" || !/^\d{4}-\d{2}-\d{2}T.+(?:Z|[+-]\d{2}:\d{2})$/.test(line.timestamp)) return false;
  const day = utcDayOfInstant(line.timestamp);
  return day !== null && (!asOfDate || day <= asOfDate);
}

/**
 * The strategy run's ledger — a simulation artifact, not the fund's book.
 *
 * This lives under Strategy on purpose. It used to render inside the Accounting workspace, where
 * a run's simulated trial balance sat under the name an operator reads as the book of record
 * (adversarial-program-review-2026-08-25 §1). The fund's posted journal now owns the Accounting
 * ledger surface; run evidence belongs next to the runs that produced it.
 */
export function StrategyRunLedgerScreen({ onLedgerRead }: {
  onLedgerRead?: (read: { runId: string; asOf: string } | null) => void;
} = {}) {
  const [searchParams, setSearchParams] = useSearchParams();
  const runId = searchParams.get("runId")?.trim() || null;
  const requestedDates = searchParams.getAll("asOf");
  const requestedDate = requestedDates[0] ?? "";
  // Only an absent parameter means run end. Never widen a broken saved link.
  const invalidDate = requestedDates.length > 0
    && (requestedDates.length !== 1 || !isIsoDate(requestedDate) || requestedDate.startsWith("0000-"));
  const asOfDate = invalidDate ? "" : requestedDate;
  const dateInput = useRef<HTMLInputElement>(null);
  const [retry, setRetry] = useState(0);
  // The selected date is inclusive in UTC, independent of the operator's browser timezone.
  const asOf = asOfDate ? `${asOfDate}T23:59:59.9999999Z` : undefined;

  const [explorer, setExplorer] = useState<FinancialRecordExplorerDto | null>(null);
  const [explorerRunId, setExplorerRunId] = useState<string | null | undefined>(undefined);
  const [explorerLoading, setExplorerLoading] = useState(true);
  const [explorerError, setExplorerError] = useState<ApiErrorDisplay | null>(null);
  const [trialBalanceRows, setTrialBalanceRows] = useState<LedgerTrialBalanceLine[]>([]);
  const [trialBalanceLoading, setTrialBalanceLoading] = useState(false);
  const [trialBalanceError, setTrialBalanceError] = useState<ApiErrorDisplay | null>(null);
  const [selectedRowId, setSelectedRowId] = useState<string | null>(null);
  // A run's ledger runs to hundreds of accounts, and the view state has always computed the
  // filtered count -- the control that drives it was simply never rendered on this screen.
  const [accountFilter, setAccountFilter] = useState("");
  const [exportFormat, setExportFormat] = useState("Csv");
  const [journalLines, setJournalLines] = useState<LedgerJournalLine[]>([]);
  const [journalLoading, setJournalLoading] = useState(false);
  const [journalErrorText, setJournalErrorText] = useState<string | null>(null);
  // Resolved from each run's own rows once they arrive; see resolveAvailableAccountingBasis. The
  // builder filters to exactly one basis, so this cannot be left on the outgoing run's choice
  // and cannot be pinned to Primary either.
  const [selectedBasis, setSelectedBasis] = useState<AccountingBasisKind>(DEFAULT_ACCOUNTING_BASIS);

  useLayoutEffect(() => {
    const controller = new AbortController();
    setExplorerError(null);
    setExplorerLoading(true);

    // Scoped to the run on screen. Unscoped, the explorer answered for whichever run was newest,
    // so an operator reading an older run saw that run's rows under the newest run's header,
    // proof links and scope.
    getFinancialRecordExplorer("ledger", { signal: controller.signal, allowDevelopmentFallback: false }, runId ? [{ filterId: "run", value: runId }] : [])
      .then((dto) => {
        if (!controller.signal.aborted) {
          if (!dto || dto.isBlocked || !Array.isArray(dto.rows) || !Array.isArray(dto.savedViews)) {
            throw new Error("Run ledger explorer is unavailable.");
          }
          const mismatch = runId && !matchesRun(dto, runId);
          setExplorer(dto);
          if (mismatch) {
            setExplorerRunId(null);
            setExplorerError({
              summary: "Ledger proof does not match the selected run. Proof links are hidden.",
              details: []
            });
          } else {
            setExplorerRunId(runId);
          }
          setExplorerLoading(false);
        }
      })
      .catch((err) => {
        if (!controller.signal.aborted) {
          setExplorer(null);
          setExplorerLoading(false);
          setExplorerError(describeApiError(err, "The run ledger explorer failed to load."));
        }
      });

    return () => {
      controller.abort();
    };
  }, [runId, retry]);

  useLayoutEffect(() => {
    setSelectedRowId(null);
    if (!runId || invalidDate) {
      setTrialBalanceRows([]);
      setTrialBalanceError(null);
      setTrialBalanceLoading(false);
      setJournalLines([]);
      setJournalErrorText(null);
      setJournalLoading(false);
      return;
    }

    const controller = new AbortController();
    // Drop the outgoing run's evidence first. The labels below recompute from runId
    // immediately and the trial-balance builder counts retained rows as "ready" even while
    // loading, so keeping them would show run A's ledger and journal as run B's.
    setTrialBalanceRows([]);
    setJournalLines([]);
    setTrialBalanceLoading(true);
    setTrialBalanceError(null);
    setJournalErrorText(null);
    setJournalLoading(true);

    // Only these two run-scoped reads establish that the ledger filters applied.
    // The workspace summary may omit older, accessible runs.
    let successfulReads = 0;
    const recordRead = () => {
      if (++successfulReads === 2) onLedgerRead?.({ runId, asOf: asOfDate });
    };
    const cutoff = asOf ? { asOf } : undefined;
    const request = { signal: controller.signal, allowDevelopmentFallback: false };
    getRunTrialBalance(runId, cutoff, request)
      .then((rows) => {
        if (!controller.signal.aborted) {
          if (!Array.isArray(rows) || !rows.every(isTrialLine)) throw new Error("Invalid trial balance response.");
          setTrialBalanceRows(rows);
          // Resolved from the rows themselves rather than reset to a fixed basis: see
          // resolveAvailableAccountingBasis for why neither keeping nor pinning the selection works.
          setSelectedBasis(resolveAvailableAccountingBasis(rows));
          recordRead();
        }
      })
      .catch((err) => {
        if (!controller.signal.aborted) {
          setTrialBalanceRows([]);
          setSelectedBasis(DEFAULT_ACCOUNTING_BASIS);
          setTrialBalanceError(describeApiError(err, "The run trial balance failed to load."));
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) {
          setTrialBalanceLoading(false);
        }
      });

    getRunLedgerJournal(runId, cutoff, request)
      .then((lines) => {
        if (!controller.signal.aborted) {
          if (!Array.isArray(lines) || !lines.every((line) => isJournalLine(line, asOfDate))) {
            setJournalErrorText("Journal entries could not be verified for the selected scope.");
            return;
          }
          setJournalLines(lines);
          recordRead();
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setJournalLines([]);
          setJournalErrorText("Journal lineage could not be loaded for this run.");
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) {
          setJournalLoading(false);
        }
      });

    return () => {
      controller.abort();
      onLedgerRead?.(null);
    };
  }, [asOf, asOfDate, invalidDate, runId, onLedgerRead, retry]);

  usePageRefreshPhase(
    invalidDate ? "failed" : explorerLoading || trialBalanceLoading || journalLoading ? "refreshing"
      : runId && trialBalanceError && journalErrorText ? "failed"
        : explorerError || trialBalanceError || journalErrorText ? "partial" : null
  );

  const trialBalanceView = useMemo(
    () => buildAccountingTrialBalanceViewState({
      runId,
      rows: trialBalanceRows,
      selectedRowId,
      selectedBasis,
      accountFilter,
      loading: trialBalanceLoading,
      error: trialBalanceError
    }),
    [accountFilter, runId, selectedBasis, selectedRowId, trialBalanceError, trialBalanceLoading, trialBalanceRows]
  );

  const journalEvidence = useMemo(
    () => buildAccountingLedgerJournalEvidenceViewState({ runId, rows: journalLines }),
    [journalLines, runId]
  );

  // The Strategy nav opens this screen with no ?runId=, and the screen deliberately requests
  // nothing without one, so it needs a way to choose a run in-screen.
  //
  // Read from the explorer's system views, one per run the caller may read. Deriving them from
  // the rows instead — as this did — could only ever surface the single run those rows came from,
  // so the picker offered exactly one option and older runs were unreachable. The rows remain the
  // fallback for an explorer that publishes no run views; never split a record id to recover a
  // run, which would send "ledger:<runId>:<index>" to an API expecting a bare run id.
  const runOptions = useMemo(() => {
    const seen = new Map<string, string>();
    for (const view of explorer?.savedViews ?? []) {
      const runFilter = view.filters?.find((filter) => filter.filterId === "run");
      const id = runFilter?.value?.trim();
      if (!id || seen.has(id)) continue;
      seen.set(id, view.label?.trim() || id);
    }

    if (seen.size === 0 && explorerRunId === runId) {
      for (const row of explorer?.rows ?? []) {
        const id = row.sourceRunId?.trim();
        if (!id || seen.has(id)) continue;
        seen.set(id, row.source?.trim() || id);
      }
    }

    // Deep links may name a run outside the published choices. Keep its exact scope visible.
    if (runId && !seen.has(runId)) seen.set(runId, runId);
    return [...seen].map(([value, label]) => ({ value, label }));
  }, [explorer, explorerRunId, runId]);

  function focusScope() {
    if (runId) dateInput.current?.focus();
    else document.getElementById(STRATEGY_RUN_LEDGER_RUN_SELECT_ID)?.focus();
  }

  function selectRun(nextRunId: string) {
    const next = new URLSearchParams(searchParams);
    clearRunSelection(next);
    if (nextRunId) {
      next.set("runId", nextRunId);
    } else {
      next.delete("runId");
    }

    setSearchParams(next, { replace: true });
  }

  const scopeHint = invalidDate ? "Check date" : !runId ? "Choose a run" : null;
  const rowsLabel = scopeHint ?? (trialBalanceLoading ? "Loading…" : trialBalanceError ? VALUE_STATE_LABELS.unavailable : trialBalanceView.filteredRowCountLabel);
  const journalLabel = scopeHint ?? (journalLoading ? "Loading…" : journalErrorText ? VALUE_STATE_LABELS.unavailable : String(journalEvidence.rows.length));
  const ledgerReady = !invalidDate && !trialBalanceLoading && !journalLoading && !trialBalanceError && !journalErrorText;

  return (
    <>
      {runId && <Link className="underline" to={investigationPath(runId, searchParams)}>Return to investigation</Link>}
    <FinancialRecordExplorerShell
      explorerLabel="Financial Record Explorer"
      title="Strategy Run Ledger Explorer"
      titleId="strategy-run-ledger-explorer-title"
      description="Simulation artifact: this explorer reads a strategy run's ledger, not the fund's posted book. The posted journal lives in Accounting."
      scopeItems={[
        { id: "workspace", label: "Workspace", value: "Strategy" },
        { id: "source", label: "Ledger source", value: "Strategy run (simulation) — not the posted journal" },
        { id: "run-id", label: "Run ID", value: runId ?? "No run selected" },
        { id: "as-of", label: "As of (UTC)", value: invalidDate ? "Invalid date" : asOfDate || "Run end" }
      ]}
      savedViews={[]}
      summaryItems={[
        { id: "rows", label: "Rows", value: rowsLabel },
        { id: "journal", label: "Journal entries", value: journalLabel }
      ]}
      appliedFilters={[]}
      explorer={runId && ledgerReady && explorerRunId === runId && !asOf && !explorerLoading ? explorer : null}
      scopeControls={
        <div className="flex flex-wrap items-start gap-4" role="group" aria-label="Run ledger scope">
          <FormRow
            label="Strategy run"
            labelFor={STRATEGY_RUN_LEDGER_RUN_SELECT_ID}
            className="w-full max-w-sm"
            hint={<span id="run-ledger-run-help">{explorerError && !explorer
              ? invalidDate ? "Run choices could not be loaded. Resolve the date first." : "Run choices could not be loaded. Select Retry ledger to try again."
              : explorerLoading
                ? "Loading available strategy runs…"
                : runOptions.length === 0
                  ? "No retained strategy runs are available. Create a run in Strategy to inspect its ledger."
                  : "Choose a run to load its simulated ledger and trial balance."}</span>}
          >
            <Combobox
              id={STRATEGY_RUN_LEDGER_RUN_SELECT_ID}
              value={runId ?? ""}
              onChange={selectRun}
              options={runId ? [{ value: "", label: "Select a run…" }, ...runOptions] : runOptions}
              placeholder="Select a run…"
              aria-describedby="run-ledger-run-help"
              required
              emptyText={explorerLoading ? "Loading strategy runs…" : "No matching strategy runs"}
            />
          </FormRow>
          <FormRow label="As of date (UTC)" labelFor="run-ledger-as-of" className="w-full max-w-sm">
            <div className="flex items-center gap-2">
              <Input
                ref={dateInput}
                id="run-ledger-as-of"
                aria-invalid={invalidDate}
                type="date"
                value={asOfDate}
                disabled={!runId}
                onChange={(event) => {
                  const next = new URLSearchParams(searchParams);
                  if (event.target.value) next.set("asOf", event.target.value);
                  else next.delete("asOf");
                  setSearchParams(next, { replace: true });
                  setSelectedRowId(null);
                }}
                aria-describedby="run-ledger-as-of-help"
              />
              <Button
                type="button"
                variant="outline"
                disabled={!asOfDate && !invalidDate}
                onClick={() => {
                  const next = new URLSearchParams(searchParams);
                  next.delete("asOf");
                  focusScope();
                  setSearchParams(next, { replace: true });
                  setSelectedRowId(null);
                }}
              >Run end</Button>
            </div>
            {invalidDate ? (
              <p id="run-ledger-as-of-help" role="alert" className="mt-1 text-sm text-danger">
                Choose a valid UTC date or select Run end to view and download this ledger.
              </p>
            ) : (
              <p id="run-ledger-as-of-help" className="mt-1 text-xs text-muted-foreground">
                Balances and journal include postings through the selected UTC date.
              </p>
            )}
          </FormRow>
          {!invalidDate && (trialBalanceError || journalErrorText || explorerError) ? (
            <Button type="button" variant="outline" className="self-center" onClick={() => {
              focusScope();
              setRetry((attempt) => attempt + 1);
            }}>Retry ledger</Button>
          ) : null}
        </div>
      }
    >
      {runId && ledgerReady ? (
        <div className="mb-4 flex flex-wrap items-end gap-2">
          <FormRow label="Accounting export format" labelFor="run-ledger-export-format">
            <Select id="run-ledger-export-format" value={exportFormat} onChange={(event) => setExportFormat(event.target.value)}>
              <option value="Csv">CSV</option>
              <option value="Xlsx">Excel</option>
              <option value="Parquet">Parquet</option>
              <option value="Arrow">Arrow</option>
            </Select>
          </FormRow>
          <Button asChild variant="outline">
            <a href={workstationRunLedgerExportEndpoint(runId, exportFormat, asOf)}>
              Download accounting package
            </a>
          </Button>
          <p className="w-full text-xs text-muted-foreground">
            Includes journal, trial balance and cash flows. Lot reports require a complete retained valuation snapshot; package availability identifies missing evidence.
          </p>
        </div>
      ) : null}
      {!invalidDate ? <div className="grid gap-4 xl:grid-cols-[1.15fr_0.85fr]">
        <Card aria-labelledby="run-trial-balance-title" className="panel-surface">
          <CardHeader>
            <div className="flex flex-wrap items-start justify-between gap-2">
              <CardTitle id="run-trial-balance-title">{trialBalanceView.title}</CardTitle>
              <Badge variant="outline">Source: strategy run</Badge>
            </div>
            <CardDescription>{trialBalanceView.description}</CardDescription>
          </CardHeader>
          <CardContent>
            <span className="sr-only" aria-live="polite">{runId ? trialBalanceView.statusAnnouncement : null}</span>
            {trialBalanceView.basisOptions.length > 0 ? (
              <div className="mb-4 flex flex-wrap gap-2" role="group" aria-label="Accounting basis">
                {trialBalanceView.basisOptions.map((option) => (
                  <Button
                    key={option.id}
                    type="button"
                    size="sm"
                    variant={option.isSelected ? "default" : "outline"}
                    aria-pressed={option.isSelected}
                    aria-label={`${option.label} basis, ${option.rowCountLabel}. ${option.description}`}
                    onClick={() => setSelectedBasis(option.id)}
                  >
                    <span>{option.label}</span>
                    <span className="ml-2 font-mono text-xs opacity-75">{option.rowCount}</span>
                  </Button>
                ))}
              </div>
            ) : null}
            <div className="mb-4 rounded-md border border-border/70 bg-secondary/15 p-3">
              <FormRow label={trialBalanceView.accountFilterLabel} labelFor="run-ledger-account-filter">
                <div className="flex flex-col gap-2 lg:flex-row lg:items-center">
                  <div className="relative min-w-0 flex-1">
                    <Search className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground" aria-hidden="true" />
                    <Input
                      id="run-ledger-account-filter"
                      type="search"
                      value={trialBalanceView.accountFilterValue}
                      onChange={(event) => setAccountFilter(event.target.value)}
                      placeholder={trialBalanceView.accountFilterPlaceholder}
                      className="pl-9"
                    />
                  </div>
                  <span className="font-mono text-xs text-muted-foreground">{rowsLabel}</span>
                </div>
              </FormRow>
            </div>
            {trialBalanceView.hasRows ? (
              <div className="grid gap-3 xl:grid-cols-[minmax(0,1.25fr)_minmax(260px,0.75fr)]">
                {trialBalanceView.rows.length > DENSE_VIRTUALIZATION_THRESHOLD ? (
                  <DenseDataTable
                    columns={trialBalanceColumns}
                    rows={trialBalanceView.rows}
                    getRowId={(line) => line.rowId}
                    getRowAriaLabel={(line) => line.ariaLabel}
                    getRowSelectAriaLabel={(line) => line.selectAriaLabel}
                    getRowAriaControls={(line) => line.detailPanelId}
                    getRowAriaExpanded={(line) => line.isExpanded}
                    selectedRowId={trialBalanceView.selectedRowId}
                    onRowSelect={(line) => setSelectedRowId(line.rowId)}
                    emptyText={trialBalanceView.emptyDetail}
                    ariaLabel={trialBalanceView.tableLabel}
                  />
                ) : (
                  <TrialBalanceTable
                    rows={trialBalanceView.rows}
                    selectedRowId={trialBalanceView.selectedRowId}
                    caption={trialBalanceView.tableLabel}
                    onRowSelect={(line) => setSelectedRowId(line.rowId)}
                  />
                )}
                {trialBalanceView.selectedDetail ? (
                  <AccountingTrialBalanceSelectedDetailPanel
                    panelId={trialBalanceView.detailPanelId}
                    detail={trialBalanceView.selectedDetail}
                  />
                ) : null}
              </div>
            ) : (
              <div
                role={trialBalanceView.state === "error" ? "alert" : "status"}
                className={cn(
                  "rounded-lg border px-4 py-4",
                  trialBalanceView.state === "error"
                    ? "border-danger/35 bg-danger/10 text-danger"
                    : "border-border/70 bg-secondary/25 text-muted-foreground"
                )}
              >
                <div className="text-sm font-semibold text-foreground">
                  {!runId ? "Choose a strategy run" : trialBalanceError ? "Trial balance unavailable"
                    : trialBalanceLoading ? "Loading trial balance" : trialBalanceView.emptyTitle}
                </div>
                <p className="mt-2 text-sm leading-6">
                  {trialBalanceView.errorText
                    ?? trialBalanceView.loadingText
                    ?? (runId ? trialBalanceView.emptyDetail : "Select a run to load its simulated trial balance.")}
                </p>
              </div>
            )}
          </CardContent>
        </Card>
        {/*
          Moved with the run ledger rather than dropped. The trial balance above renders one basis
          at a time, so without this the per-account difference between Primary and the run's other
          projection has nowhere to be read — and the move out of Accounting removed its only
          renderer while leaving the view state building it.
        */}
        <Card className="panel-surface">
          <CardHeader>
            <CardTitle>{trialBalanceView.basisBridge.title}</CardTitle>
            <CardDescription>{trialBalanceView.basisBridge.description}</CardDescription>
          </CardHeader>
          <CardContent>
            {!runId || trialBalanceLoading || trialBalanceError ? (
              <p className="text-sm text-muted-foreground">{rowsLabel}</p>
            ) : <BasisBridgeRows bridge={trialBalanceView.basisBridge} />}
          </CardContent>
        </Card>
        <Card className="panel-surface">
          <CardHeader>
            <CardTitle>{journalEvidence.title}</CardTitle>
            <CardDescription>{journalEvidence.description}</CardDescription>
          </CardHeader>
          <CardContent>
            {!runId ? (
              <p className="text-sm text-muted-foreground">Select a run to view its journal.</p>
            ) : journalLoading ? (
              <p role="status" aria-busy="true" aria-live="polite" className="rounded-md border border-border/70 bg-secondary/25 px-3 py-2 text-sm text-muted-foreground">
                Loading journal lineage for this run.
              </p>
            ) : journalErrorText ? (
              <p role="alert" className="rounded-md border border-danger/35 bg-danger/10 px-3 py-2 text-sm text-danger">
                {journalErrorText}
              </p>
            ) : journalEvidence.hasRows ? (
              <ul className="space-y-2" aria-label="Run journal entries">
                {journalEvidence.rows.map((row) => (
                  <li key={row.rowId} className="rounded-md border border-border/70 bg-secondary/20 px-3 py-2">
                    <div className="flex flex-wrap items-center justify-between gap-2">
                      <span className="min-w-0 truncate text-sm font-semibold text-foreground">
                        {row.description || row.journalEntryId}
                      </span>
                      <Badge variant="outline">{row.amountLabel}</Badge>
                    </div>
                    <p className="mt-1 text-xs text-muted-foreground">{row.timestampLabel} - {row.lineCountLabel}</p>
                  </li>
                ))}
              </ul>
            ) : (
              <p role="status" className="rounded-md border border-border/70 bg-secondary/25 px-3 py-2 text-sm text-muted-foreground">
                {journalEvidence.emptyText}
              </p>
            )}
            {explorerError ? (
              <p role="alert" className="mt-3 rounded-md border border-danger/35 bg-danger/10 px-3 py-2 text-sm text-danger">
                {explorerError.summary}
              </p>
            ) : null}
          </CardContent>
        </Card>
      </div> : null}
    </FinancialRecordExplorerShell>
    </>
  );
}

/**
 * Bridge rows plus a totals footer. One-sided accounts (posted on one basis only) are shown as
 * "not compared" rather than as a variance, are left out of the variance total, and are counted
 * in the footer; selecting the count filters the list to them.
 */
function BasisBridgeRows({ bridge }: { bridge: AccountingBasisBridgeViewState }) {
  const [oneSidedOnly, setOneSidedOnly] = useState(false);
  const summary = bridge.summary;
  const filtering = oneSidedOnly && (summary?.oneSidedCount ?? 0) > 0;
  const rows = filtering ? bridge.rows.filter((row) => row.comparison !== "compared") : bridge.rows;
  return (
    <div role="region" aria-label={bridge.tableLabel}>
      {bridge.hasRows ? (
        <div className="space-y-2">
          {rows.map((row) => (
            <div key={row.rowId} className="rounded-md border border-border/70 bg-secondary/20 px-3 py-2" aria-label={row.ariaLabel}>
              <div className="flex items-start justify-between gap-3">
                <span className="min-w-0">
                  <span className="block truncate text-sm font-semibold text-foreground">{row.accountLabel}</span>
                  <span className="mt-1 block text-xs text-muted-foreground">{row.sourceLabel}</span>
                </span>
                {row.comparison === "compared"
                  ? <Badge variant={row.varianceTone}>{row.varianceLabel}</Badge>
                  : <span className="rounded-sm border border-dashed border-border px-1.5 py-0.5 text-xs text-muted-foreground">{row.varianceLabel}</span>}
              </div>
              <div className="mt-2 grid grid-cols-2 gap-2 text-xs text-muted-foreground">
                <span className="font-mono tabular-nums">Primary {row.primaryBalanceLabel}</span>
                <span className="font-mono tabular-nums">{row.comparisonBalanceLabel}</span>
              </div>
            </div>
          ))}
          {summary ? (
            <div className="flex flex-wrap items-center justify-between gap-2 border-t border-border/70 pt-2 text-xs text-muted-foreground">
              <span>
                {summary.countsLabel}
                {summary.oneSidedCount > 0 ? (
                  <>
                    {" "}
                    <button type="button" className="underline decoration-dotted underline-offset-4" aria-pressed={filtering}
                      onClick={() => setOneSidedOnly((value) => !value)}>
                      {filtering ? "Show all accounts" : `Show ${summary.oneSidedLabel}`}
                    </button>
                  </>
                ) : null}
              </span>
              <span className="font-mono tabular-nums">Variance (compared accounts) {summary.varianceTotalLabel}</span>
            </div>
          ) : null}
        </div>
      ) : (
        <p role="status" className="rounded-md border border-border/70 bg-secondary/25 px-3 py-2 text-sm leading-6 text-muted-foreground">
          {bridge.emptyText}
        </p>
      )}
    </div>
  );
}
