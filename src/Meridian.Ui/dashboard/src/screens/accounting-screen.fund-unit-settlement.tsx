import { useId, useState } from "react";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { FormGrid, FormRow } from "@/components/ui/form";
import { StatusBanner } from "@/components/ui/status-banner";
import { TextArea } from "@/components/ui/text-area";
import { parseDecimalInput } from "@/lib/api/fund-capital.api";
import {
  unitRegisterPath, type CapitalLiquidityFromRecords, type UnitJournalIntakeResult, type UnitLedgerTieOut, type UnitLedgerTieRow, type UnitRegisterView
} from "@/lib/api/fund-unit-register.api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { LedgerPeriod } from "@/types";
import { CurrencyLadder } from "./accounting-screen.capital-liquidity";
import { MutationFeedback, OperationError, useEntityData, useEntityMutation } from "./accounting-screen.entity-operations.shared";
import { Field, show } from "./accounting-screen.fund-unit-register.forms";

const TIE_LABELS = { Matched: "Matched", NotPosted: "Not posted", Differs: "Differs", NotInRegister: "Not in register" } as const;
type Selection = { row: UnitLedgerTieRow; action: "journal" | "payment" };
const isOwed = (row: UnitLedgerTieRow) => row.outstanding !== null && Number(row.outstanding) > 0;

/** Approved capital beside the ledger: what is posted, what is still owed, and the drafts that close either gap. */
export function LedgerTieOut({ view }: { view: UnitRegisterView }) {
  const [requested, setRequested] = useState(false);
  const [selection, setSelection] = useState<Selection | null>(null);
  const currency = view.scope.currency;
  const load = useEntityData<UnitLedgerTieOut>(requested ? unitRegisterPath("LedgerPrivateCapitalUnitRegisterLedgerTieOut", view.scope.ledgerBookId, { shareClassId: view.shareClassId }) : null);
  const tie = load.data;
  const select = (row: UnitLedgerTieRow, action: Selection["action"]) => setSelection({ row, action });
  return <section className="space-y-3" aria-label="Ledger tie-out">
    <Button type="button" variant="outline" onClick={() => { setSelection(null); if (requested) load.refresh(); else setRequested(true); }}>{requested ? "Compare with the ledger again" : "Compare with posted journals"}</Button>
    <OperationError error={load.error} />
    {load.loading ? <p role="status">Comparing with posted journals…</p> : null}
    {tie ? <>
      <StatusBanner tone={tie.isTied ? "success" : "warning"} title={tie.isTied ? "Every approved order and distribution matches its posted capital" : "Approved and posted capital do not agree yet"}
        detail={`Register ${show(tie.registerNetCapital, currency)} · ledger ${show(tie.ledgerNetCapital, currency)} · difference ${show(tie.difference, currency)} · unpaid to investors ${show(tie.outstandingPayables, currency)}`} />
      <TableWorkbench workbenchId="fund-unit-register-ledger-tie" sourceKey={`${view.shareClassId}:${view.revision}`} rows={tie.rows}
        getRowId={row => `${row.status}:${row.fundEventId}:${row.investorId}`} getSearchText={row => `${row.fundEventId} ${row.investorId} ${row.kind} ${row.status}`} ariaLabel="Order to journal comparison"
        emptyText="No capital has been approved or posted." completePopulation
        sourceDescription="Orders and distribution entitlements are matched to journals that carry their fund event. Neither side is adjusted. Unpaid follows the register, whether or not the payable is posted."
        columns={[
          { id: "order", label: "Order / fund event", rowHeader: true, exportValue: row => row.fundEventId, render: row => row.fundEventId || "Unidentified" },
          { id: "kind", label: "Kind", exportValue: row => row.kind ?? "", render: row => row.kind ?? "Unknown" },
          { id: "investor", label: "Investor", exportValue: row => row.investorId ?? "", render: row => row.investorId ?? "Unidentified" },
          { id: "register", label: "Approved", exportType: "decimal", exportValue: row => row.registerAmount ?? "", render: row => row.registerAmount === null ? "Not approved" : show(row.registerAmount, currency) },
          { id: "ledger", label: "Posted", exportType: "decimal", exportValue: row => row.ledgerAmount ?? "", render: row => row.ledgerAmount === null ? "None" : show(row.ledgerAmount, currency) },
          { id: "outstanding", label: "Unpaid", exportType: "decimal", exportValue: row => row.outstanding ?? "",
            render: row => row.kind === "Redemption" || row.kind === "Distribution" ? show(row.outstanding, currency) : "Not applicable" },
          { id: "status", label: "Result", exportValue: row => row.status, render: row => TIE_LABELS[row.status] },
          { id: "issue", label: "Detail", exportValue: row => row.issue ?? "", render: row => row.issue ?? "None" },
          { id: "next", label: "Next step", exportValue: () => "", render: row => row.status === "NotPosted"
            ? <Button size="sm" variant="outline" aria-label={`Prepare journals for ${row.fundEventId} of ${row.investorId}`} onClick={() => select(row, "journal")}>Prepare journals</Button>
            : row.status === "Matched" && isOwed(row)
              ? <Button size="sm" variant="outline" aria-label={`Record payment for ${row.fundEventId} of ${row.investorId}`} onClick={() => select(row, "payment")}>Record payment</Button> : null }
        ]} />
      {selection ? <DraftForm key={`${selection.action}:${selection.row.activityId}:${selection.row.fundEventId}:${selection.row.investorId}`} view={view} tie={tie} {...selection} onClose={() => setSelection(null)} /> : null}
    </> : null}
  </section>;
}

/** Prepares drafts only. The journal workbench submits, approves and posts them, and checks each against the register again. */
function DraftForm({ view, tie, row, action, onClose }: Selection & { view: UnitRegisterView; tie: UnitLedgerTieOut; onClose: () => void }) {
  const id = useId();
  const { ledgerBookId, currency } = view.scope;
  const payment = action === "payment";
  const affected = payment ? [row] : tie.rows.filter(item => item.activityId === row.activityId);
  const known = (investor: string | null) => tie.rows.find(item => item.investorId === investor && item.capitalAccountId)?.capitalAccountId;
  const unknown = [...new Set(affected.map(item => item.investorId))].filter((investor): investor is string => investor !== null && !known(investor));
  const [accounts, setAccounts] = useState<Record<string, string>>({});
  const [amount, setAmount] = useState(row.outstanding ?? "");
  const [paidOn, setPaidOn] = useState("");
  const [reference, setReference] = useState("");
  const [evidence, setEvidence] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [result, setResult] = useState<UnitJournalIntakeResult | null>(null);
  const mutation = useEntityMutation();
  const periods = useEntityData<LedgerPeriod[]>(`${UI_API_ROUTES.LedgerPeriods}?${new URLSearchParams({ ledgerBookId })}`);
  const date = payment ? paidOn : row.dealingDate ?? "";
  const period = periods.data?.find(item => item.status === "Open" && item.startDate <= date && date <= item.endDate);
  const evidenceLinks = evidence.split(/\r?\n/).map(line => line.trim()).filter(Boolean);
  const ready = !!period && unknown.every(investor => accounts[investor]?.trim()) && (!payment || (!!amount.trim() && !!reference.trim() && evidenceLinks.length > 0));
  const change = <T,>(set: (value: T) => void) => (value: T) => { setResult(null); set(value); };

  const submit = async () => {
    if (!period) return;
    let body: unknown;
    try {
      setError(null);
      body = payment
        ? { activityId: row.activityId, fundEventId: row.fundEventId, investorId: row.investorId, amount: parseDecimalInput(amount, "Amount paid"), paymentDate: paidOn, paymentReference: reference.trim(), periodId: period.periodId, evidenceLinks }
        : { periodId: period.periodId, capitalAccounts: unknown.map(investorId => ({ investorId, capitalAccountId: accounts[investorId].trim() })), evidenceLinks };
    } catch (failure) { setError((failure as Error).message); return; }
    const path = payment ? unitRegisterPath("LedgerPrivateCapitalUnitRegisterPaymentDrafts", ledgerBookId, { shareClassId: view.shareClassId })
      : unitRegisterPath("LedgerPrivateCapitalUnitRegisterJournalDrafts", ledgerBookId, { shareClassId: view.shareClassId, activityId: row.activityId! });
    const prepared = await mutation.run<UnitJournalIntakeResult>(path, body, "Prepared for review in Journal entries. Nothing is posted yet.");
    if (prepared) setResult(prepared);
  };

  return <section className="space-y-3 rounded border border-border p-3" aria-label={payment ? "Payment draft" : "Journal drafts"}>
    <p className="text-sm"><strong>{payment ? `Payment to ${row.investorId} for ${row.fundEventId}` : `Journals for the ${row.kind === "Distribution" ? "distribution" : "dealing"} of ${row.dealingDate}`}</strong>{" "}
      {payment ? `Record a payment the bank has already made. ${show(row.outstanding, currency)} is unpaid.` : `${affected.length} investor line(s). Each becomes one draft.`}</p>
    <fieldset className="space-y-3" disabled={mutation.busy}>
      <FormGrid columns={3}>
        {payment ? <>
          <Field label={`Amount paid (${currency})`} value={amount} onChange={change(setAmount)} />
          <Field label="Date paid" type="date" value={paidOn} onChange={change(setPaidOn)} />
          <Field label="Bank payment reference" value={reference} onChange={change(setReference)} />
        </> : null}
        {unknown.map(investor => <Field key={investor} label={`Capital account of ${investor}`} value={accounts[investor] ?? ""}
          onChange={change((value: string) => setAccounts(current => ({ ...current, [investor]: value })))} />)}
      </FormGrid>
      <FormRow label={payment ? "Accepted bank evidence (one Evidence Vault reference per line)" : "Source evidence (one Evidence Vault reference per line)"} labelFor={id}
        hint={payment ? undefined : "Optional when the activity was recorded with evidence"}>
        <TextArea id={id} rows={2} className="font-mono text-xs" placeholder="evidence://evidence-vault/ev-…" value={evidence} onChange={event => change(setEvidence)(event.currentTarget.value)} />
      </FormRow>
      <OperationError error={error ?? periods.error} />
      {date && periods.data && !period ? <p role="status" className="text-sm">No open accounting period of this book covers {date}. Open one, or correct the date.</p> : null}
      <div className="flex flex-wrap gap-2">
        <Button type="button" disabled={!ready} onClick={() => void submit()}>{payment ? "Prepare payment draft" : "Prepare journal drafts"}</Button>
        <Button type="button" variant="outline" onClick={onClose}>Close</Button>
      </div>
      <MutationFeedback state={mutation} />
    </fieldset>
    {result ? <ul className="list-disc space-y-1 pl-5 text-sm">{result.drafts.map(draft => <li key={draft.journalEntryId}>
      {draft.investorId}: {show(draft.amount, currency)} · {draft.status}{draft.alreadyPrepared ? ", prepared earlier and left unchanged" : ""}
      {draft.issues.length ? <strong> · {draft.issues.join(" ")}</strong> : null}
    </li>)}</ul> : null}
  </section>;
}

/** The liquidity ladder read from the book's registers and commitments. Only the bank balance and payment terms are typed. */
export function RegisterLiquidity({ bookId, currency }: { bookId: string; currency: string }) {
  const [asOf, setAsOf] = useState("");
  const [horizonEnd, setHorizonEnd] = useState("");
  const [cash, setCash] = useState("");
  const [source, setSource] = useState("");
  const [days, setDays] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [result, setResult] = useState<CapitalLiquidityFromRecords | null>(null);
  const mutation = useEntityMutation();
  const change = (set: (value: string) => void) => (value: string) => { setResult(null); set(value); };
  const build = async () => {
    let body: unknown;
    try {
      setError(null);
      if (days.trim() && !/^\d+$/.test(days.trim())) throw new Error("Days to pay a redemption must be a whole number.");
      const overdrawn = cash.trim().startsWith("-");
      const settled = cash.trim() ? parseDecimalInput(cash.trim().replace(/^-/, ""), "Bank cash") : null;
      body = { asOf, horizonEnd, settledCash: settled !== null && overdrawn ? -settled : settled, settledCashSource: source.trim() || null, redemptionPaymentDays: days.trim() ? Number(days) : null };
    } catch (failure) { setError((failure as Error).message); return; }
    const built = await mutation.run<CapitalLiquidityFromRecords>(unitRegisterPath("LedgerPrivateCapitalUnitRegisterLiquidity", bookId), body, "Ladder built. Nothing was retained.");
    if (built) setResult(built);
  };
  return <div className="space-y-3">
    <p className="text-sm text-muted-foreground">Unpaid redemptions and distributions, subscriptions waiting for cash, and posted capital calls are read from every class and commitment in this book.</p>
    <fieldset className="space-y-3" disabled={mutation.busy}>
      <FormGrid columns={3}>
        <Field label="Cash position at the close of" type="date" value={asOf} onChange={change(setAsOf)} />
        <Field label="Plan until" type="date" value={horizonEnd} onChange={change(setHorizonEnd)} />
        <Field label={`Bank cash (${currency})`} value={cash} onChange={change(setCash)} hint="Leave empty when unavailable; no balance is then stated" />
        <Field label="Bank cash source" value={source} onChange={change(setSource)} />
        <Field label="Days to pay a redemption" value={days} onChange={change(setDays)} hint="Your assumption: the register holds no payment terms" />
      </FormGrid>
      <OperationError error={error} />
      <Button type="button" disabled={!asOf || !horizonEnd || (!!cash.trim() && !source.trim())} onClick={() => void build()}>Build cash plan</Button>
      <MutationFeedback state={mutation} />
    </fieldset>
    {result ? <>
      {result.notes.length ? <StatusBanner tone={result.commitmentsIncluded ? "info" : "warning"} title="Read this plan with these points in mind"
        detail={<ul className="list-disc pl-5">{result.notes.map(note => <li key={note}>{note}</li>)}</ul>} /> : null}
      <p className="text-sm">Cash posted in this book by that date: {result.postedLedgerCash === null ? "none posted" : show(result.postedLedgerCash, currency)}. This is a book figure, not a bank balance.</p>
      {result.ladder.currencies.map(item => <CurrencyLadder key={item.currency} ladder={result.ladder} currency={item} />)}
    </> : null}
  </div>;
}
