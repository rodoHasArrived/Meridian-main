import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { getManualJournalEntryWorkbench } from "@/lib/api/accounting-workspace.api";
import { prepareReconciliationAdjustment } from "@/lib/api/reconciliation-adjustment.api";
import { describeApiError } from "@/lib/api-errors";
import { parseExactDecimal } from "@/lib/exact-financial-value";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { formatAccountingDate } from "./accounting-screen.formatting";
import type { ReconciliationBreakQueueItem } from "@/types";
import { ReconciliationMatchCheck } from "./reconciliation-match-check";
import { caseMeasure, caseVarianceLabel, formatReconciliationValue, retainedMeasureResidual } from "./reconciliation-case-values";

function residualSummary(item: ReconciliationBreakQueueItem) {
  if (item.statementEvidence) return item.statementEvidence.match.residuals.map(({ measure, residual, unit }) =>
    `${measure} ${formatReconciliationValue(residual, unit, true)} ${unit}`).join(" · ") || VALUE_STATE_LABELS.unavailable;
  if ((item.measures?.length ?? 0) <= 1) return caseVarianceLabel(item);
  return item.measures!.map((measure) => `${measure.kind} ${caseVarianceLabel({ ...item, measures: [measure] })}`).join(" · ");
}

function JournalReview({ item }: { item: ReconciliationBreakQueueItem }) {
  const review = item.adjustmentReview;
  if (!review || review.status === "Unavailable")
    return <p>{review?.blockedReason ?? "The linked journal is unavailable. Reload the case to review its status."}</p>;
  const query = new URLSearchParams({ journalEntryId: review.journalEntryId, fundProfileId: item.fundProfileId ?? "",
    ledgerBookId: item.ledgerBookId ?? "", periodId: review.periodId ?? "" });
  return <div className="space-y-1 text-sm">
    <Link className="underline underline-offset-4" to={`/accounting/journal-entries?${query}`}>Open adjusting journal · {review.status}</Link>
    <ul className="tabular-nums">{review.lines.map((line, index) => <li key={index}>
      {line.side === "Debit" ? "Dr" : "Cr"} {line.accountPath} {formatReconciliationValue(line.amount, line.currency)} {line.currency}
    </li>)}</ul>
    <p>{review.projectedCashResidual == null ? "Cash residual after adjustment unavailable." :
      `Projected cash residual ${formatReconciliationValue(review.projectedCashResidual, review.currency, true)} ${review.currency}`}</p>
    {review.transferBreakId ? <p>This journal records both sides of the transfer. It also corrects <Link className="underline underline-offset-4"
      to={`/accounting/reconciliation?${new URLSearchParams({ reconciliationBreak: review.transferBreakId,
        ledgerBookId: item.ledgerBookId ?? "", fundProfileId: item.fundProfileId ?? "" })}`}>case {review.transferBreakId}</Link>.</p> : null}
    {review.blockedReason ? <p>{review.blockedReason}</p> : null}
  </div>;
}

function hasAdjustment(item: ReconciliationBreakQueueItem) {
  return !!item.adjustmentReview || item.evidenceLinks?.some((value) => /^manual-journal:\/\//i.test(value));
}

export function CaseFinancialImpact({ item }: { item: ReconciliationBreakQueueItem }) {
  return <section aria-label="Financial impact" className="space-y-1 rounded border border-border p-2 text-sm">
    <p>Fund account {item.fundAccountId ?? "unavailable"} · Ledger book {item.ledgerBookId ?? "unavailable"}</p>
    <p className="tabular-nums">Source residual {residualSummary(item)}</p>
    {hasAdjustment(item) ? <JournalReview item={item} /> : <p>No adjusting journal linked. The recorded residual stays unchanged.</p>}
    <p className="text-xs text-muted-foreground">This decision changes case status only. It does not post a journal or rerun matching.</p>
  </section>;
}

async function saveLinkedDraft(item: ReconciliationBreakQueueItem, request: Parameters<typeof prepareReconciliationAdjustment>[0]) {
  const result = await prepareReconciliationAdjustment(request);
  // A transfer journal belongs to the sending case and names the receiving case as its counterpart.
  const cases = [result.draft.reconciliationBreakId, result.draft.bankMovement?.counterpart?.reconciliationBreakId];
  if (result.break.breakId !== item.breakId || !cases.includes(item.breakId) ||
    result.draft.ledgerBookId !== item.ledgerBookId || result.draft.fundProfileId !== item.fundProfileId)
    throw new Error("Journal identity could not be confirmed. Reload the case before continuing.");
  return result.break;
}

const settlementTerms: Record<string, { label: string; prompt: string; empty: string; check: string }> = {
  "Capital call": { label: "Capital call", prompt: "Select the capital call this deposit funds.", empty: "Select a capital call",
    check: "Check the payer and reference on the statement against the call. Saving keeps this bank line as the evidence of receipt. This case stays open." },
  Payable: { label: "Accrued payable", prompt: "Select the accrual this payment settles.", empty: "Select an accrual",
    check: "Check the payee and reference on the statement against the accrual. This entry clears the liability and records no new expense. This case stays open." },
  Loan: { label: "Loan activity", prompt: "Select the loan activity this cash belongs to.", empty: "Select a loan activity",
    check: "Check the borrower and reference on the statement against the loan. This entry only moves recorded cash to this bank account. Loan balances do not change. This case stays open." },
  Mixed: { label: "What this cash was for", prompt: "Select what this cash was for.", empty: "Select one item",
    check: "Compare the statement with each item before you choose. This case stays open." }
};

function BankProposalForm({ item, proposal, disabled, onUpdated }: {
  item: ReconciliationBreakQueueItem;
  proposal: NonNullable<ReconciliationBreakQueueItem["bankProposal"]>;
  disabled: boolean;
  onUpdated: (item: ReconciliationBreakQueueItem) => void;
}) {
  const [account, setAccount] = useState(proposal.offsetAccountPaths.length === 1 ? proposal.offsetAccountPaths[0] : "");
  const [settlementId, setSettlementId] = useState("");
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const amount = formatReconciliationValue(proposal.amount, proposal.currency);
  const other = proposal.counterpart;
  // The open item decides the offset account. It is never preselected: an equal amount does not prove what it was for.
  const settlements = proposal.settlements;
  const kinds = [...new Set(settlements?.map((entry) => entry.kind))];
  const terms = settlementTerms[kinds.length === 1 ? kinds[0] : "Mixed"] ?? settlementTerms.Mixed;
  const settlement = settlements?.find((entry) => entry.id === settlementId);
  const offset = settlements ? settlement?.offsetAccountPath ?? "" : account;
  const ready = !disabled && !busy && item.version != null && !!item.accountingPeriodId && offset && reason.trim();
  async function save() {
    if (!ready || item.version == null || !item.accountingPeriodId) return;
    setBusy(true);
    setError(null);
    try {
      onUpdated(await saveLinkedDraft(item, { breakId: item.breakId, expectedVersion: item.version,
        accountingDate: proposal.accountingDate, periodId: item.accountingPeriodId, currency: proposal.currency,
        debitAccountPath: proposal.cashSide === "Debit" ? proposal.cashAccountPath : offset,
        creditAccountPath: proposal.cashSide === "Credit" ? proposal.cashAccountPath : offset,
        reason: reason.trim(), proposalFingerprint: proposal.fingerprint,
        ...(settlement ? { settlementId: settlement.id } : {}) }));
    } catch (err) {
      setError(describeApiError(err, "Draft outcome unconfirmed. Reload the case to check for a linked journal.").summary);
    } finally { setBusy(false); }
  }
  return <form aria-label="Suggested bank journal" className="space-y-2 rounded border border-border p-3 text-sm"
    onSubmit={(event) => { event.preventDefault(); void save(); }}>
    <h4 className="font-semibold">{proposal.category} · {formatAccountingDate(proposal.accountingDate)}</h4>
    <p>{other ? "Both banks confirm this transfer. The ledger has neither side." : "The statement and bank agree. The ledger has no matching cash entry."}</p>
    {other ? <p>{proposal.cashSide === "Credit" ? "To" : "From"} {other.accountName} · bank transaction {other.externalTransactionId}</p> : null}
    <fieldset disabled={busy || disabled} className="grid gap-2 sm:grid-cols-2">
      {(["Debit", "Credit"] as const).map(side => <div key={side}>
        <p className="font-medium tabular-nums">{side} {amount} {proposal.currency}</p>
        {side === proposal.cashSide ? <p>{proposal.cashAccountPath}{other ? " · this account" : ""}</p> :
          other ? <p>{offset} · {other.accountName}</p> :
          settlements ? <p>{offset ? `${offset}${settlement?.kind === "Loan" ? " · loan cash" : ""}` : terms.prompt}</p> :
          <label>Offset account<Select required value={account} onChange={(event) => setAccount(event.target.value)}>
            <option value="">Select an account</option>
            {proposal.offsetAccountPaths.map(path => <option key={path} value={path}>{path}</option>)}
          </Select></label>}
      </div>)}
      {settlements ? <label className="sm:col-span-2">{terms.label}<Select required value={settlementId} onChange={(event) => setSettlementId(event.target.value)}>
        <option value="">{terms.empty}</option>
        {settlements.map((entry) => <option key={entry.id} value={entry.id}>
          {entry.reference} · {entry.party} · {({ Payable: "accrued", Loan: "recorded" })[entry.kind] ?? "due"} {formatAccountingDate(entry.dueDate)} · {formatReconciliationValue(entry.openAmount, proposal.currency)} {proposal.currency} open
        </option>)}
      </Select></label> : null}
      <label className="sm:col-span-2">Adjustment rationale<Input required value={reason} onChange={(event) => setReason(event.target.value)} /></label>
    </fieldset>
    {error ? <p role="alert">{error}</p> : null}
    <p>{settlements ? (settlement ? settlementTerms[settlement.kind] ?? terms : terms).check : other ? "Check both accounts against their statements. One journal records both sides, and both cases stay open until it is posted." :
      "Compare the offset account with the source. This case stays open."} Approval and posting happen separately in Journal Entries.</p>
    <Button size="sm" type="submit" disabled={!ready}>{busy ? "Saving…" : "Save linked draft"}</Button>
  </form>;
}

export function CaseAdjustment({ item, onUpdated, disabled }: {
  item: ReconciliationBreakQueueItem;
  onUpdated: (item: ReconciliationBreakQueueItem) => void;
  disabled: boolean;
}) {
  const available = item.permittedCommands?.find((entry) => entry.action === "PrepareAdjustment");
  const [open, setOpen] = useState(false);
  if (hasAdjustment(item)) {
    const relink = item.adjustmentReview?.status === "Rejected" && available ? item.bankProposal : null;
    return <div className="space-y-3">
      <JournalReview item={item} />
      <ReconciliationMatchCheck item={item} disabled={disabled} onUpdated={onUpdated} />
      {relink?.settlements ? <><p className="text-sm">This journal was rejected. Choose again to prepare it with new terms.</p>
        <BankProposalForm key={relink.fingerprint} item={item} proposal={relink} disabled={disabled || !available?.enabled} onUpdated={onUpdated} /></> :
        item.adjustmentReview?.status === "Rejected" && available?.disabledReason ? <p className="text-sm">{available.disabledReason}</p> : null}
    </div>;
  }
  if (!available) return null;
  // A new fingerprint is a different proposal: remount so no earlier account choice carries over.
  if (item.bankProposal) return <BankProposalForm key={item.bankProposal.fingerprint} item={item} proposal={item.bankProposal}
    disabled={disabled || !available.enabled} onUpdated={onUpdated} />;
  if (item.statementEvidence?.match.bankActivity && available.disabledReason)
    return <p className="text-sm">{available.disabledReason}</p>;
  const reason = available.disabledReason ?? (!item.fundProfileId || !item.ledgerBookId || item.version == null
    ? "A fund, ledger book and case version are required."
    : !parseExactDecimal(item.varianceExact)?.coefficient ? "No exact nonzero journal amount is available." : null);
  return open ? <AdjustmentForm item={item} disabled={disabled || !!reason || !available.enabled} onUpdated={onUpdated} cancel={() => setOpen(false)} /> :
    <Button type="button" size="sm" variant="outline" disabled={disabled || !available.enabled || !!reason}
      disabledReason={reason} onClick={() => setOpen(true)}>Draft adjusting journal</Button>;
}

function AdjustmentForm({ item, disabled, onUpdated, cancel }: {
  item: ReconciliationBreakQueueItem;
  disabled: boolean;
  onUpdated: (item: ReconciliationBreakQueueItem) => void;
  cancel: () => void;
}) {
  const [date, setDate] = useState(item.asOfDate ?? "");
  const [period, setPeriod] = useState(item.accountingPeriodId ?? "");
  const value = caseMeasure(item);
  const retained = item.statementEvidence?.match.residuals.find((entry) => entry.measure === item.statementEvidence?.match.amountMeasure);
  const unit = retained?.unit ?? (value?.kind === "Value" ? value.unit : undefined);
  const sourceCurrency = unit && /^[A-Z]{3}$/.test(unit) ? unit : "";
  const [currency, setCurrency] = useState(sourceCurrency);
  const [accounts, setAccounts] = useState<string[]>([]);
  const [debit, setDebit] = useState("");
  const [credit, setCredit] = useState("");
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const cash = retained?.measure === "Cash balance" ? retained.residual :
    !item.statementEvidence && item.category === "CashMismatch" && item.sourceType === "statement" && value
      ? retainedMeasureResidual(value) : null;
  const signedCash = parseExactDecimal(cash)?.coefficient;
  const cashDirection = !retained && value?.comparisonBasis === "Ledger minus statement" && signedCash ? -signedCash : signedCash;
  useEffect(() => {
    const controller = new AbortController();
    void getManualJournalEntryWorkbench({ fundProfileId: item.fundProfileId, ledgerBookId: item.ledgerBookId },
      { signal: controller.signal, allowDevelopmentFallback: false }).then((workbench) => {
      if (controller.signal.aborted) return;
      if (workbench.fundProfileId !== item.fundProfileId || workbench.ledgerBookId !== item.ledgerBookId)
        throw new Error("The account list belongs to another fund or ledger book.");
      const paths = workbench.chartOfAccounts.filter((node) => !node.isArchived).map((node) => node.path);
      if (!paths.length) throw new Error("The chart has no active accounts.");
      setAccounts(paths);
      if (cashDirection) {
        const cashPaths = paths.filter((path) => /^Assets[:/]Cash$/.test(path));
        const offsets = paths.filter((path) => /(?:^|[:/])Suspense$/.test(path) && !cashPaths.includes(path));
        if (cashPaths.length === 1) (cashDirection > 0n ? setDebit : setCredit)(cashPaths[0]);
        if (offsets.length === 1) (cashDirection > 0n ? setCredit : setDebit)(offsets[0]);
      }
    }).catch((err) => { if (!controller.signal.aborted) setError(describeApiError(err, "The chart of accounts is unavailable.").summary); });
    return () => controller.abort();
  }, [item.fundProfileId, item.ledgerBookId, cashDirection]);

  const ready = !disabled && !busy && date && period.trim() && /^[A-Z]{3}$/.test(currency)
    && accounts.includes(debit) && accounts.includes(credit) && debit !== credit && reason.trim();
  async function save() {
    if (!ready || item.version == null) return;
    setBusy(true);
    setError(null);
    try {
      onUpdated(await saveLinkedDraft(item, { breakId: item.breakId, expectedVersion: item.version,
        accountingDate: date, periodId: period.trim(), currency, debitAccountPath: debit, creditAccountPath: credit, reason: reason.trim() }));
    } catch (err) {
      setError(describeApiError(err, "Draft outcome unconfirmed. Reload the case to check for a linked journal.").summary);
    } finally { setBusy(false); }
  }

  return <form aria-label="Draft adjusting journal" className="space-y-2 rounded border border-border p-3 text-sm"
    onSubmit={(event) => { event.preventDefault(); void save(); }}>
    <h4 className="font-semibold">Draft adjusting journal</h4>
    <p>Fund account {item.fundAccountId ?? "unavailable"} · Book {item.ledgerBookId} · Case version {item.version}</p>
    <fieldset disabled={busy || disabled} className="grid gap-2 sm:grid-cols-2">
      <label>Accounting date<Input type="date" required readOnly={!!item.asOfDate} value={date} onChange={(event) => setDate(event.target.value)} /></label>
      <label>Accounting period<Input required readOnly={!!item.accountingPeriodId} value={period} onChange={(event) => setPeriod(event.target.value)} /></label>
      <label>Currency<Input required readOnly={!!sourceCurrency} value={currency} maxLength={3} onChange={(event) => setCurrency(event.target.value.toUpperCase())} /></label>
      <p className="self-end tabular-nums">Amount {formatReconciliationValue(item.varianceExact?.replace(/^-/, ""), currency)} {currency}</p>
      {(["Debit", "Credit"] as const).map((side) => <label key={side}>{side} account
        <Select required value={side === "Debit" ? debit : credit} onChange={(event) => (side === "Debit" ? setDebit : setCredit)(event.target.value)}>
          <option value="">Select an account</option>{accounts.map((path) => <option key={path} value={path}>{path}</option>)}
        </Select></label>)}
      <label className="sm:col-span-2">Adjustment rationale<Input required value={reason} onChange={(event) => setReason(event.target.value)} /></label>
    </fieldset>
    {error ? <p role="alert">{error}</p> : !accounts.length ? <p role="status">Loading chart of accounts…</p> : null}
    {debit && debit === credit ? <p role="alert">Select different debit and credit accounts.</p> : null}
    <p>Review the accounts and amount. Approval and posting happen separately in Journal Entries. This case stays open.</p>
    <div className="flex flex-wrap gap-2"><Button size="sm" type="submit" disabled={!ready}>{busy ? "Saving…" : "Save linked draft"}</Button>
      <Button size="sm" type="button" variant="ghost" disabled={busy} onClick={cancel}>Cancel draft</Button></div>
  </form>;
}
