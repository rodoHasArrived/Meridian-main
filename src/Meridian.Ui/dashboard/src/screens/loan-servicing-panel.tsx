/**
 * Servicing record for one facility in Portfolio → Loan book: current balances, the commands an
 * operator may give, the cash those commands recorded with its allocation, the servicing journals the
 * host drafted, and reconciliation of expected against received cash.
 */
import { useCallback, useEffect, useRef, useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { PanelReload } from "@/components/ui/panel-reload";
import { StatusBanner } from "@/components/ui/status-banner";
import { TimeText } from "@/components/ui/time-text";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { getSignedInOperator } from "@/lib/api/auth.api";
import {
  getLoanCashTransactions,
  getLoanJournals,
  getLoanPaymentAllocations,
  getLoanServicingState,
  postLoanJournal
} from "@/lib/api/loan-servicing.api";
import { loanStatusLabel } from "@/screens/loan-book-screen.view-model";
import { LoanReconciliationPanel } from "@/screens/loan-reconciliation-panel";
import { LoanServicingAdjustments } from "@/screens/loan-servicing-adjustments";
import { LoanServicingActions } from "@/screens/loan-servicing-actions";
import { balanceFigures, buildReceiptRows, journalStatus, loanMoney, sortJournals, type LoanReceiptRow } from "@/screens/loan-servicing.view-model";
import type { LoanCurrency } from "@/types/direct-lending.types";
import type { LoanJournal, LoanJournalLine, LoanServicingState } from "@/types/loan-servicing.types";

const message = (reason: unknown) => (reason instanceof Error ? reason.message : "Request failed.");

const receiptColumns: DenseDataTableColumn<LoanReceiptRow>[] = [
  { id: "date", label: "Effective", render: (row) => <span className="font-mono">{row.date}</span> },
  { id: "type", label: "Type", render: (row) => <span>{row.type}{row.voided ? <span className="block text-xs text-warning">Voided</span> : null}</span> },
  { id: "amount", label: "Amount", numeric: true, render: (row) => row.amount },
  { id: "allocation", label: "Allocated to", render: (row) => row.allocation },
  { id: "reference", label: "Bank reference", render: (row) => row.reference }
];

const journalLineColumns: DenseDataTableColumn<LoanJournalLine>[] = [
  { id: "account", label: "Account", render: (line) => line.accountCode },
  { id: "debit", label: "Debit", numeric: true, render: (line) => line.debitAmount ? loanMoney(line.debitAmount, line.currency) : "" },
  { id: "credit", label: "Credit", numeric: true, render: (line) => line.creditAmount ? loanMoney(line.creditAmount, line.currency) : "" }
];

interface ServicingRecord {
  state: LoanServicingState;
  receipts: LoanReceiptRow[] | null;
  journals: LoanJournal[] | null;
  /** Records that could not be read. An unreadable list is never shown as an empty one. */
  unavailable: string[];
}

export function LoanServicingPanel({ loanId, facilityName, currency, onChanged }: {
  loanId: string;
  facilityName: string;
  currency: LoanCurrency;
  /** Called after any recorded change so the loan book and its obligations are read again. */
  onChanged: () => void;
}) {
  const [record, setRecord] = useState<ServicingRecord | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  // Null means permission could not be read; the server still decides every command.
  const [canManage, setCanManage] = useState<boolean | null>(null);
  const pending = useRef<AbortController | null>(null);

  const refresh = useCallback(async () => {
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    const options = { signal: controller.signal };
    setLoading(true);
    setError(null);
    const [state, cash, allocations, journals] = await Promise.allSettled([
      getLoanServicingState(loanId, options),
      getLoanCashTransactions(loanId, options),
      getLoanPaymentAllocations(loanId, options),
      getLoanJournals(loanId, options)
    ]);
    if (controller.signal.aborted) return;
    setLoading(false);
    if (state.status === "rejected") {
      // The last record stays on screen: closing the open form would lose its values and retry identity.
      setError(message(state.reason));
      return;
    }
    const receiptsRead = cash.status === "fulfilled" && allocations.status === "fulfilled";
    setRecord({
      state: state.value,
      receipts: receiptsRead ? buildReceiptRows(cash.value, allocations.value) : null,
      journals: journals.status === "fulfilled" ? sortJournals(journals.value) : null,
      unavailable: [...(receiptsRead ? [] : ["Cash and allocations"]), ...(journals.status === "fulfilled" ? [] : ["Servicing journals"])]
    });
  }, [loanId]);

  useEffect(() => {
    void refresh();
    const controller = new AbortController();
    getSignedInOperator({ signal: controller.signal })
      .then((operator) => { if (!controller.signal.aborted) setCanManage(operator?.canManageDirectLending ?? null); })
      .catch(() => { if (!controller.signal.aborted) setCanManage(null); });
    return () => {
      controller.abort();
      pending.current?.abort();
    };
  }, [refresh]);

  const recorded = (text: string) => {
    setNotice(text);
    void refresh();
    onChanged();
  };

  const headingId = `loan-servicing-${loanId}`;
  return (
    <section className="grid gap-4 rounded-md border border-border/60 p-3" aria-labelledby={headingId}>
      <div className="flex flex-wrap items-start justify-between gap-3">
        <h3 id={headingId} className="flex items-center gap-2 text-sm font-semibold text-foreground">
          Servicing · {facilityName}
          {record ? <Badge>{loanStatusLabel(record.state.status)}</Badge> : null}
        </h3>
        <PanelReload reload={refresh} failed={error !== null || (record?.unavailable.length ?? 0) > 0} busy={loading} what="the servicing record" />
      </div>
      {notice ? <StatusBanner tone="success" role="status" title={notice} /> : null}
      {error ? <StatusBanner tone="danger" role="alert" title="The servicing record could not be loaded" detail={record ? `${error} The figures below were loaded earlier.` : error} /> : null}
      {loading && !record ? <p role="status" className="text-sm text-muted-foreground">Loading the servicing record.</p> : null}
      {record ? (
        <>
          <dl aria-label="Current balances" className="grid grid-cols-2 gap-2 text-xs sm:grid-cols-4">
            {balanceFigures(record.state, currency).map((figure) => (
              <div key={figure.id}><dt className="text-muted-foreground">{figure.label}</dt><dd className="font-mono text-sm tabular-nums text-foreground">{figure.value}</dd></div>
            ))}
          </dl>
          {canManage === false
            ? <p className="text-xs text-muted-foreground">You can view this record. Recording servicing needs the Manage direct lending permission.</p>
            : (
              <>
                <LoanServicingActions loanId={loanId} currency={currency} state={record.state} onRecorded={recorded} />
                <LoanServicingAdjustments loanId={loanId} currency={currency} state={record.state} onRecorded={recorded} />
              </>
            )}
          {record.state.collateral?.length ? (
            <div className="grid gap-1 text-xs">
              <h4 className="text-sm font-semibold text-foreground">Collateral</h4>
              <ul aria-label="Collateral" className="grid gap-1">
                {record.state.collateral.map((item) => <li key={item.collateralId} className="text-muted-foreground"><span className="text-foreground">{item.description}</span> · <span className="font-mono">{loanMoney(item.estimatedValue, item.currency)}</span> · appraised {item.appraisalDate}</li>)}
              </ul>
            </div>
          ) : null}
          <div className="grid gap-2">
            <h4 className="text-sm font-semibold text-foreground">Cash and allocations</h4>
            {record.receipts ? (
              <DenseDataTable columns={receiptColumns} rows={record.receipts} getRowId={(row) => row.id}
                getRowAriaLabel={(row) => `${row.type} ${row.amount} on ${row.date}`}
                emptyText="No cash has been recorded on this facility." ariaLabel={`Cash recorded on ${facilityName}`} />
            ) : <p role="alert" className="text-xs text-danger">Cash and allocations could not be read. This does not mean there are none.</p>}
          </div>
          <LoanJournals journals={record.journals} currency={currency} canPost={canManage !== false} onPosted={recorded} />
          <LoanReconciliationPanel loanId={loanId} currency={currency} servicingRevision={record.state.servicingRevision} canManage={canManage !== false} onChanged={onChanged} />
        </>
      ) : null}
    </section>
  );
}

function LoanJournals({ journals, currency, canPost, onPosted }: { journals: LoanJournal[] | null; currency: LoanCurrency; canPost: boolean; onPosted: (message: string) => void }) {
  const [busyId, setBusyId] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  async function post(journal: LoanJournal) {
    setBusyId(journal.journalEntryId);
    setError(null);
    try {
      await postLoanJournal(journal.journalEntryId);
      onPosted(`${journal.description} journal for ${journal.accountingDate} marked posted.`);
    } catch (reason) {
      setError(message(reason));
    } finally {
      setBusyId(null);
    }
  }

  return (
    <div className="grid gap-2">
      <h4 className="text-sm font-semibold text-foreground">Servicing journals</h4>
      <p className="text-xs text-muted-foreground">A host with a loan database and its background worker drafts a journal after each servicing event. Marking one posted completes its review here; it does not add an entry to the general ledger.</p>
      {error ? <StatusBanner tone="danger" role="alert" title="The journal was not marked posted" detail={error} /> : null}
      {journals === null ? <p role="alert" className="text-xs text-danger">Servicing journals could not be read. This does not mean there are none.</p> : null}
      {journals?.length === 0 ? <p className="text-sm text-muted-foreground">No servicing journals. Not every host drafts them; see the loan servicing guide.</p> : null}
      {journals?.length ? (
        <ul className="grid gap-2" aria-label="Servicing journals">
          {journals.map((journal) => {
            const status = journalStatus(journal.status);
            return (
              <li key={journal.journalEntryId} className="rounded-md border border-border/60 p-2 text-xs">
                <details>
                  <summary className="text-foreground">
                    <span className="font-mono">{journal.accountingDate}</span> {journal.description} · {loanMoney(journal.lines.reduce((sum, line) => sum + line.debitAmount, 0), currency)} · {status}
                  </summary>
                  <div className="mt-2">
                    <DenseDataTable columns={journalLineColumns} rows={[...journal.lines].sort((left, right) => left.lineNumber - right.lineNumber)}
                      getRowId={(line) => line.journalLineId} getRowAriaLabel={(line) => line.accountCode}
                      emptyText="This journal has no lines." ariaLabel={`${journal.description} journal lines for ${journal.accountingDate}`} />
                  </div>
                  <p className="mt-1 text-muted-foreground">Basis {journal.ledgerBasis}{journal.postedAt ? <> · posted <TimeText value={journal.postedAt} /></> : null}</p>
                </details>
                {canPost && status === "Draft" ? (
                  <Button type="button" size="sm" variant="outline" className="mt-2" busy={busyId === journal.journalEntryId} busyLabel="Posting…" disabled={busyId !== null}
                    aria-label={`Mark ${journal.description} journal for ${journal.accountingDate} posted`} onClick={() => void post(journal)}>Mark posted</Button>
                ) : null}
              </li>
            );
          })}
        </ul>
      ) : null}
    </div>
  );
}
