import { useId, useState } from "react";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { TimeText } from "@/components/ui/time-text";
import {
  unitRegisterPath, type UnitLedgerTieOut, type UnitRegisterActivity, type UnitRegisterStatementComparison,
  type UnitRegisterSummary, type UnitRegisterView
} from "@/lib/api/fund-unit-register.api";
import { parseDecimalInput } from "@/lib/api/fund-capital.api";
import { formatRatioAsPercent } from "@/lib/format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { LedgerBook } from "@/types";
import { MutationFeedback, OperationError, useEntityData, useEntityMutation } from "./accounting-screen.entity-operations.shared";
import { DealingForm, DistributionForm, Field, StatementForm, StrikeResult, show } from "./accounting-screen.fund-unit-register.forms";
import { DistributionResult, StatementResult } from "./accounting-screen.investor-unit-statement";

/** The retained unit register of a share class: who holds what, at which price, and what changed since. */
export function FundUnitRegisterPanel() {
  const [open, setOpen] = useState(false);
  const sectionId = useId();
  return <section className="panel-surface space-y-4 p-4" aria-label="Investor unit register">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h3 className="workspace-section-title">Investor unit register</h3>
        <p className="text-sm text-muted-foreground">Retained dealings, distributions and statements for a share class. It posts no journal and moves no cash.</p>
      </div>
      <Button variant="outline" aria-expanded={open} aria-controls={sectionId} onClick={() => setOpen(value => !value)}>{open ? "Hide register" : "Open unit register"}</Button>
    </div>
    <div id={sectionId} hidden={!open}>{open ? <RegisterPicker /> : null}</div>
  </section>;
}

function RegisterPicker() {
  const id = useId();
  const books = useEntityData<LedgerBook[]>(UI_API_ROUTES.LedgerBooks);
  const eligible = (books.data ?? []).filter(book => book.fundStructureNodeKind === "Entity");
  const [bookId, setBookId] = useState("");
  const book = eligible.find(item => item.ledgerBookId === bookId) ?? (eligible.length === 1 ? eligible[0] : null);
  const classes = useEntityData<UnitRegisterSummary[]>(book ? unitRegisterPath("LedgerPrivateCapitalUnitRegisters", book.ledgerBookId) : null);
  const [classId, setClassId] = useState("");
  const selected = classes.data?.find(item => item.shareClassId === classId) ?? (classes.data?.length === 1 ? classes.data[0] : null);
  return <div className="space-y-4">
    <FormGrid columns={2}>
      <FormRow label="Register ledger book" labelFor={id + "-book"}>
        <Select id={id + "-book"} placeholder="Select a ledger book" value={book?.ledgerBookId ?? ""} onChange={event => { setBookId(event.currentTarget.value); setClassId(""); }}>
          {eligible.map(item => <option key={item.ledgerBookId} value={item.ledgerBookId}>{item.displayName} · {item.baseCurrency}</option>)}
        </Select>
      </FormRow>
      {classes.data?.length ? <FormRow label="Share class register" labelFor={id + "-class"}>
        <Select id={id + "-class"} placeholder="Select a share class" value={selected?.shareClassId ?? ""} onChange={event => setClassId(event.currentTarget.value)}>
          {classes.data.map(item => <option key={item.shareClassId} value={item.shareClassId}>{item.displayName}{item.isReadable ? "" : " · cannot be read"}{item.activitiesNeedingReview ? ` · ${item.activitiesNeedingReview} to review` : ""}</option>)}
        </Select>
      </FormRow> : null}
    </FormGrid>
    <OperationError error={books.error ?? classes.error} />
    {books.loading || classes.loading ? <p role="status">Loading unit registers…</p> : null}
    {books.data && !eligible.length ? <p role="status">No ledger book owned by a legal entity is available.</p> : null}
    {book && classes.data ? <TechnicalDetails label={classes.data.length ? "Open a register for another class" : "Open the first class register for this book"} open={!classes.data.length || undefined}>
      <OpenClassForm bookId={book.ledgerBookId} currency={book.baseCurrency} onOpened={shareClassId => { setClassId(shareClassId); classes.refresh(); }} />
    </TechnicalDetails> : null}
    {book && selected ? <Register key={`${book.ledgerBookId}:${selected.shareClassId}`} bookId={book.ledgerBookId} classId={selected.shareClassId} /> : null}
  </div>;
}

function OpenClassForm({ bookId, currency, onOpened }: { bookId: string; currency: string; onOpened: (shareClassId: string) => void }) {
  const [shareClassId, setShareClassId] = useState("");
  const [displayName, setDisplayName] = useState("");
  const [price, setPrice] = useState("");
  const [date, setDate] = useState("");
  const [rationale, setRationale] = useState("");
  const [error, setError] = useState<string | null>(null);
  const mutation = useEntityMutation();
  const submit = async () => {
    let inceptionNavPerUnit: number;
    try { inceptionNavPerUnit = parseDecimalInput(price, "Inception price"); setError(null); } catch (failure) { setError((failure as Error).message); return; }
    const command = { shareClassId: shareClassId.trim(), terms: { displayName: displayName.trim(), inceptionNavPerUnit, inceptionDate: date }, rationale: rationale.trim() };
    const view = await mutation.run<UnitRegisterView>(unitRegisterPath("LedgerPrivateCapitalUnitRegisters", bookId), { commandId: mutation.identity(command), ...command }, "Register opened.");
    if (view) onOpened(view.shareClassId);
  };
  return <fieldset className="space-y-3" disabled={mutation.busy}>
    <FormGrid columns={3}>
      <Field label="New class identifier" value={shareClassId} onChange={setShareClassId} />
      <Field label="New class name" value={displayName} onChange={setDisplayName} />
      <Field label={`Inception price per unit (${currency})`} value={price} onChange={setPrice} />
      <Field label="Inception date" type="date" value={date} onChange={setDate} />
      <Field label="Reason for opening" value={rationale} onChange={setRationale} />
    </FormGrid>
    <OperationError error={error} />
    <Button type="button" disabled={mutation.busy || ![shareClassId, displayName, price, date, rationale].every(value => value.trim())} onClick={() => void submit()}>Open register</Button>
    <MutationFeedback state={mutation} />
  </fieldset>;
}

function Register({ bookId, classId }: { bookId: string; classId: string }) {
  const [asOf, setAsOf] = useState("");
  const [knownAt, setKnownAt] = useState("");
  const [correcting, setCorrecting] = useState<UnitRegisterActivity | null>(null);
  const [withdrawing, setWithdrawing] = useState(false);
  const historical = !!asOf || !!knownAt;
  const load = useEntityData<UnitRegisterView>(unitRegisterPath("LedgerPrivateCapitalUnitRegister", bookId, { shareClassId: classId },
    // The field is labelled UTC, so its value is sent as UTC and not as the browser's local time.
    { asOf, knownAt: knownAt ? `${knownAt}:00Z` : "" }));
  const view = load.data;
  const changed = () => { setCorrecting(null); load.refresh(); };
  return <div className="space-y-4">
    <FormGrid columns={2}>
      <Field label="Holdings at the close of" type="date" value={asOf} onChange={setAsOf} hint="Leave empty for today" />
      <Field label="As it was known at (UTC)" type="datetime-local" value={knownAt} onChange={setKnownAt} hint="Leave empty for everything recorded since" />
    </FormGrid>
    <OperationError error={load.error} />
    {load.loading ? <p role="status">Loading the register…</p> : null}
    {view ? <>
      <Holdings view={view} />
      <Activities view={view} readOnly={historical} onChanged={changed} onCorrect={activity => { setCorrecting(activity); setWithdrawing(false); }} />
      {historical ? <p className="text-sm text-muted-foreground">This is a historical reading. Clear both fields to record activity.</p> : <>
        {correcting ? <section className="space-y-3 rounded border border-border p-3" aria-label="Correction">
          <Button type="button" variant="outline" aria-pressed={withdrawing} onClick={() => setWithdrawing(value => !value)}>
            {withdrawing ? "Correct it instead" : "Withdraw it instead"}</Button>
          {withdrawing ? <WithdrawalForm key={correcting.activityId} view={view} activity={correcting} onChanged={changed} />
            : correcting.dealing ? <DealingForm key={correcting.activityId} view={view} correcting={correcting} onChanged={changed} />
            : <DistributionForm key={correcting.activityId} view={view} correcting={correcting} onChanged={changed} />}
          <Button type="button" variant="outline" onClick={() => setCorrecting(null)}>Cancel correction</Button>
        </section> : <>
          <TechnicalDetails label="Record a dealing"><DealingForm key={view.revision} view={view} correcting={null} onChanged={changed} /></TechnicalDetails>
          <TechnicalDetails label="Record a distribution"><DistributionForm key={view.revision} view={view} correcting={null} onChanged={changed} /></TechnicalDetails>
          <TechnicalDetails label="Build an investor statement"><StatementForm key={view.revision} view={view} onChanged={changed} /></TechnicalDetails>
        </>}
        <LedgerTieOut view={view} />
      </>}
      <Statements view={view} />
    </> : null}
  </div>;
}

function WithdrawalForm({ view, activity, onChanged }: { view: UnitRegisterView; activity: UnitRegisterActivity; onChanged: () => void }) {
  const [rationale, setRationale] = useState("");
  const mutation = useEntityMutation();
  const propose = async () => {
    const command = { expectedRevision: view.revision, rationale: rationale.trim() };
    if (await mutation.run(unitRegisterPath("LedgerPrivateCapitalUnitRegisterWithdrawal", view.scope.ledgerBookId, { shareClassId: view.shareClassId, activityId: activity.activityId }),
      { commandId: mutation.identity({ ...command, activityId: activity.activityId }), ...command }, "Withdrawal proposed.")) onChanged();
  };
  return <fieldset className="space-y-3" disabled={mutation.busy}>
    <p className="text-sm">Withdrawing the {activity.dealing ? "dealing" : "distribution"} of {activity.effectiveDate} takes it out of effect once another operator approves. It stays on record.</p>
    <Field label="Reason to withdraw" value={rationale} onChange={setRationale} />
    <Button type="button" disabled={!rationale.trim()} onClick={() => void propose()}>Propose withdrawal</Button>
    <MutationFeedback state={mutation} />
  </fieldset>;
}

const activityKind = (activity: UnitRegisterActivity) => activity.dealing ? "Dealing" : activity.distribution ? "Distribution" : "Withdrawal";

function Holdings({ view }: { view: UnitRegisterView }) {
  const currency = view.scope.currency;
  return <div className="space-y-3">
    <dl className="grid gap-2 sm:grid-cols-3">{([
      ["Units outstanding", show(view.unitsOutstanding)],
      ["Last dealing price", show(view.lastStrikeNavPerUnit, view.lastStrikeNavPerUnit ? currency : "")],
      ["Last dealing date", view.lastStrikeDate ?? "None yet"]
    ] as const).map(([label, value]) => <div key={label} className="rounded border border-border p-2">
      <dt className="text-sm text-muted-foreground">{label}</dt><dd className="font-mono text-sm tabular-nums">{value}</dd>
    </div>)}</dl>
    <TableWorkbench workbenchId="fund-unit-register-holdings" sourceKey={`${view.shareClassId}:${view.revision}:${view.asOf}`} rows={view.holdings}
      getRowId={row => row.investorId} getSearchText={row => row.investorId} ariaLabel="Unit holdings" emptyText="No investor holds units at this date." completePopulation
      sourceDescription={`Approved dealings to the close of ${view.asOf}. Values use the last dealing price, not a current valuation.`}
      columns={[
        { id: "investor", label: "Investor", rowHeader: true, exportValue: row => row.investorId, render: row => row.investorId },
        { id: "units", label: "Units", exportType: "decimal", exportValue: row => row.units, render: row => show(row.units) },
        { id: "ownership", label: "Ownership", exportType: "decimal", exportValue: row => row.ownership, render: row => formatRatioAsPercent(Number(row.ownership), { minimumFractionDigits: 4, maximumFractionDigits: 4 }) },
        { id: "value", label: "Value at last dealing", exportType: "decimal", exportValue: row => row.valueAtLastStrike ?? "", render: row => show(row.valueAtLastStrike, currency) }
      ]} />
    {view.pendingSubscriptions.length ? <StatusBanner tone="info" title="Subscriptions waiting for cash; no units exist for them"
      detail={view.pendingSubscriptions.map(item => `${item.orderId} · ${item.investorId} · ${show(item.cashAmount, currency)}`).join("; ")} /> : null}
  </div>;
}

function Activities({ view, readOnly, onChanged, onCorrect }: {
  view: UnitRegisterView; readOnly: boolean; onChanged: () => void; onCorrect: (activity: UnitRegisterActivity) => void;
}) {
  const currency = view.scope.currency;
  const open = view.activities.find(item => item.status === "Proposed");
  return <div className="space-y-3">
    {open ? <Decision key={open.activityId} view={view} activity={open} readOnly={readOnly} onChanged={onChanged} /> : null}
    <TableWorkbench workbenchId="fund-unit-register-activity" sourceKey={`${view.shareClassId}:${view.revision}`} rows={view.activities}
      getRowId={row => row.activityId} getSearchText={row => [row.effectiveDate, row.status, row.proposedBy, row.distribution?.input.distributionId].join(" ")}
      ariaLabel="Register activity" emptyText="Nothing has been recorded for this class." completePopulation
      sourceDescription="Every proposal and decision retained for this class, including corrected ones. Investment movement excludes money paid in or out."
      columns={[
        { id: "date", label: "Date", rowHeader: true, exportValue: row => row.effectiveDate, render: row => row.effectiveDate },
        { id: "kind", label: "Activity", exportValue: activityKind,
          render: row => row.dealing ? `Dealing, ${row.dealing.strike.orders.length} order(s)` : row.distribution ? `Distribution ${row.distribution.input.distributionId}` : "Withdrawal" },
        { id: "status", label: "Status", exportValue: row => row.status, render: row => row.status },
        { id: "price", label: "Price per unit", exportType: "decimal", exportValue: row => row.dealing?.strike.navPerUnit ?? "", render: row => row.dealing ? show(row.dealing.strike.navPerUnit) : "Not applicable" },
        { id: "movement", label: "Investment movement", exportType: "decimal", exportValue: row => row.investmentMovementSincePrior ?? "",
          render: row => row.investmentMovementSincePrior === null ? "Not applicable" : show(row.investmentMovementSincePrior, currency) },
        { id: "review", label: "Review", exportValue: row => row.review?.reason ?? "", render: row => row.review ? <strong>{row.review.reason}</strong> : "None" },
        { id: "by", label: "Proposed / decided by", exportValue: row => `${row.proposedBy} / ${row.decidedBy ?? ""}`, render: row => `${row.proposedBy} / ${row.decidedBy ?? "undecided"}` },
        { id: "correct", label: "Correct", exportValue: () => "", render: row => row.status === "Approved" && (row.dealing || row.distribution) && !readOnly && !open
          ? <Button size="sm" variant="outline" aria-label={`Correct ${row.dealing ? "dealing" : "distribution"} of ${row.effectiveDate}`} onClick={() => onCorrect(row)}>Correct</Button> : null }
      ]} />
  </div>;
}

function Decision({ view, activity, readOnly, onChanged }: { view: UnitRegisterView; activity: UnitRegisterActivity; readOnly: boolean; onChanged: () => void }) {
  const [rationale, setRationale] = useState("");
  const mutation = useEntityMutation();
  const decide = async (approve: boolean) => {
    const command = { expectedRevision: view.revision, approve, rationale: rationale.trim() };
    if (await mutation.run(unitRegisterPath("LedgerPrivateCapitalUnitRegisterDecision", view.scope.ledgerBookId, { shareClassId: view.shareClassId, activityId: activity.activityId }),
      { commandId: mutation.identity({ ...command, activityId: activity.activityId }), ...command }, approve ? "Approved." : "Rejected.")) onChanged();
  };
  return <section className="space-y-3 rounded border border-border p-3" aria-label="Proposal awaiting a decision">
    <p className="text-sm"><strong>{activityKind(activity)} of {activity.effectiveDate} awaits a decision.</strong> Proposed by {activity.proposedBy}: {activity.proposalRationale}</p>
    {activity.dealing ? <StrikeResult strike={activity.dealing.strike} currency={view.scope.currency} /> : null}
    {activity.distribution ? <DistributionResult allocation={activity.distribution.allocation} /> : null}
    {readOnly ? null : <fieldset className="space-y-2" disabled={mutation.busy}>
      {activity.callerMayApprove ? null : <p className="text-sm">You proposed this, so another operator must approve it. You can reject it to withdraw it.</p>}
      <Field label="Decision rationale" value={rationale} onChange={setRationale} />
      <div className="flex flex-wrap gap-2">
        <Button type="button" disabled={!activity.callerMayApprove || !rationale.trim()} onClick={() => void decide(true)}>Approve</Button>
        <Button type="button" variant="outline" disabled={!rationale.trim()} onClick={() => void decide(false)}>Reject</Button>
      </div>
      <MutationFeedback state={mutation} />
    </fieldset>}
  </section>;
}

const TIE_LABELS = { Matched: "Matched", NotPosted: "Not posted", Differs: "Differs", NotInRegister: "Not in register" } as const;

function LedgerTieOut({ view }: { view: UnitRegisterView }) {
  const [requested, setRequested] = useState(false);
  const currency = view.scope.currency;
  const load = useEntityData<UnitLedgerTieOut>(requested ? unitRegisterPath("LedgerPrivateCapitalUnitRegisterLedgerTieOut", view.scope.ledgerBookId, { shareClassId: view.shareClassId }) : null);
  const tie = load.data;
  return <section className="space-y-3" aria-label="Ledger tie-out">
    <Button type="button" variant="outline" onClick={() => requested ? load.refresh() : setRequested(true)}>{requested ? "Compare with the ledger again" : "Compare with posted journals"}</Button>
    <OperationError error={load.error} />
    {load.loading ? <p role="status">Comparing with posted journals…</p> : null}
    {tie ? <>
      <StatusBanner tone={tie.isTied ? "success" : "warning"} title={tie.isTied ? "Every dealt order matches its posted capital" : "Dealt orders and posted capital do not agree yet"}
        detail={`Register ${show(tie.registerNetCapital, currency)} · ledger ${show(tie.ledgerNetCapital, currency)} · difference ${show(tie.difference, currency)}`} />
      <TableWorkbench workbenchId="fund-unit-register-ledger-tie" sourceKey={`${view.shareClassId}:${view.revision}`} rows={tie.rows}
        getRowId={row => `${row.status}:${row.fundEventId}`} getSearchText={row => `${row.fundEventId} ${row.investorId} ${row.status}`} ariaLabel="Order to journal comparison"
        emptyText="No orders have been dealt and no capital has been posted." completePopulation
        sourceDescription="Orders are matched to journals whose fund event is the order identifier. Neither side is adjusted."
        columns={[
          { id: "order", label: "Order / fund event", rowHeader: true, exportValue: row => row.fundEventId, render: row => row.fundEventId || "Unidentified" },
          { id: "investor", label: "Investor", exportValue: row => row.investorId ?? "", render: row => row.investorId ?? "Unidentified" },
          { id: "register", label: "Dealt", exportType: "decimal", exportValue: row => row.registerAmount ?? "", render: row => row.registerAmount === null ? "Not dealt" : show(row.registerAmount, currency) },
          { id: "ledger", label: "Posted", exportType: "decimal", exportValue: row => row.ledgerAmount ?? "", render: row => show(row.ledgerAmount, row.ledgerAmount ? currency : "") },
          { id: "status", label: "Result", exportValue: row => row.status, render: row => TIE_LABELS[row.status] },
          { id: "issue", label: "Detail", exportValue: row => row.issue ?? "", render: row => row.issue ?? "None" }
        ]} />
    </> : null}
  </section>;
}

function Statements({ view }: { view: UnitRegisterView }) {
  const [selected, setSelected] = useState("");
  const load = useEntityData<UnitRegisterStatementComparison>(selected
    ? unitRegisterPath("LedgerPrivateCapitalUnitRegisterStatement", view.scope.ledgerBookId, { shareClassId: view.shareClassId, statementId: selected }) : null);
  if (!view.statements.length) return null;
  const comparison = load.data;
  const changes = comparison?.restatement?.changes ?? [];
  const currency = view.scope.currency;
  return <section className="space-y-3" aria-label="Retained statements">
    <h4 className="workspace-section-title">Retained statements</h4>
    <ul className="divide-y divide-border text-sm">{view.statements.map(item => <li key={item.statementId} className="flex flex-wrap items-center justify-between gap-2 py-2">
      <span>{item.periodStart} to {item.periodEnd} · retained by {item.retainedBy} <TimeText value={item.retainedAt} /> · {item.matchesCurrentRegister
        ? "still agrees with the register" : <strong>{item.matchesCurrentRegister === null ? "the register can no longer state this period" : "the register has changed since"}</strong>}</span>
      <Button size="sm" variant="outline" aria-label={`Review statement ${item.periodStart} to ${item.periodEnd}`} onClick={() => setSelected(item.statementId)}>Review</Button>
    </li>)}</ul>
    <OperationError error={load.error} />
    {comparison ? <>
      {comparison.currentUnavailableReason ? <StatusBanner tone="warning" title="The register can no longer state this period" detail={comparison.currentUnavailableReason} /> : null}
      {changes.length ? <StatusBanner tone="warning" title={`${changes.length} investor(s) would read differently today`} detail={<ul className="list-disc pl-5">{changes.map(change =>
        <li key={change.investorId}>{change.investorId}: investment result {show(change.investmentResultChange, currency)}, closing value {show(change.closingValueChange, currency)}</li>)}</ul>} /> : null}
      <p className="text-sm text-muted-foreground">Figures below are the statement exactly as it was retained.</p>
      <StatementResult statement={comparison.retained.statement} />
    </> : null}
  </section>;
}
