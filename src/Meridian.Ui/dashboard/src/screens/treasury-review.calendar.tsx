import { useState } from "react";
import { SalePreview } from "./treasury-sale-preview";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { recordFundingDate, recordPledge } from "@/lib/api/treasury-review.api";
import { parseExactDecimal } from "@/lib/exact-decimal";
import type { FundingDate, Pledge, TreasuryAccount, TreasuryHolding } from "@/types/treasury-review";
import { calendarDay, Actions, box, current, field, Field, fields, money, secondary, when, type ReviewProps } from "./treasury-review.shared";

type Position = { account: TreasuryAccount; holding: TreasuryHolding };
type Choice = { position: Position } | { release: Pledge };
export function PledgeReview({ data, save }: ReviewProps) {
  const [choice, setChoice] = useState<Choice | null>(null);
  const positions = data.accounts.flatMap(account => account.holdings.map(holding => ({ account, holding })));
  const allocations = current(data.register.pledges).map(e => e.observation);
  const active = allocations.filter(p => parseExactDecimal(p.quantity)?.units !== 0n);
  const facility = (id: string) => data.liabilities.facilities.find(f => f.facilityId === id)?.current.lenderName ?? id;
  const name = (id: string) => data.accounts.find(a => a.accountId === id)?.name ?? id;
  return <>
    <h3 className="text-sm font-semibold">Pledged holdings</h3>
    <p>Manual quantities are for review only. They do not establish legal rights or restrict orders. Verify availability with the custodian.</p>
    {choice ? <PledgeEditor choice={choice} data={data} save={save} cancel={() => setChoice(null)} /> : <>
      <div className="overflow-x-auto">
        <DenseDataTable ariaLabel="Current broker holdings" rows={positions} getRowId={r => r.holding.holdingId}
          maxVisibleRows={null} emptyText="No eligible holdings. Check read access and refresh the linked live broker account." columns={[
            { id: "holding", label: "Holding", rowHeader: true, render: r => <>{r.holding.symbol} · {r.holding.currency ?? "Currency unknown"}
              <p className={secondary}>{r.account.name} · {r.holding.holdingId.slice(0, 8)}</p></> },
            { id: "held", label: "Held", numeric: true, render: r => r.holding.quantity },
            { id: "pledged", label: "Pledged", numeric: true, render: r => r.holding.pledged },
            { id: "remainder", label: "Unpledged", numeric: true, render: r => r.holding.unpledged ?? "Withheld" },
            { id: "read", label: "Broker read", render: r => <>{when(r.holding.readAt)}
              {r.holding.warning && <p className="text-danger">{r.holding.warning}</p>}</> },
            { id: "action", label: "Allocation", render: r => data.liabilities.facilities.length ?
              <Button size="sm" variant="outline" aria-label={"Record pledge for " + r.holding.symbol + " in " + r.account.name}
                onClick={() => setChoice({ position: r })}>Record pledge</Button> : "Add a facility first" }
          ]} />
      </div>
      {positions.length > 0 && <SalePreview key={JSON.stringify([data.fundProfileId, data.generatedAt])} data={data} />}
      {data.accounts.some(a => a.holdingsNote) && <details><summary className="cursor-pointer">Holding coverage by account</summary>
        {data.accounts.filter(a => a.holdingsNote).map(a => <p key={a.accountId}>{a.name} · {a.holdingsNote}</p>)}
      </details>}
      <div className="overflow-x-auto">
        <DenseDataTable ariaLabel="Active pledge records" rows={active} getRowId={r => r.observationId} maxVisibleRows={null}
          emptyText="No active pledge records in this view." columns={[
            { id: "symbol", label: "Pledge", rowHeader: true, render: r => <>{r.symbol} · {name(r.accountId)}
              <p className={secondary}>Link {r.linkId.slice(0, 8)} · Holding {r.holdingId.slice(0, 8)}</p></> },
            { id: "facility", label: "Facility", render: r => facility(r.facilityId) + " · " + r.facilityId.slice(0, 8) },
            { id: "quantity", label: "Quantity", numeric: true, render: r => r.quantity },
            { id: "date", label: "As of", render: r => calendarDay(r.asOf) },
            { id: "evidence", label: "Evidence", render: r => r.reference },
            { id: "off", label: "Release", render: r => <Button size="sm" variant="outline" onClick={() => setChoice({ release: r })}>
              Review release</Button> }
          ]} />
      </div>
    </>}
    <details><summary className="cursor-pointer">Pledge history</summary>
      {data.register.pledges.map(({ observation: p, recordedBy, recordedAt }) =>
        <p key={p.observationId} className="py-1">{calendarDay(p.asOf)} · {name(p.accountId)} · {p.symbol} · {p.quantity} · {facility(p.facilityId)}
          {" · "}{p.reference} · {recordedBy} · {when(recordedAt)}</p>)}
    </details>
  </>;
}

function PledgeEditor({ choice, data, save, cancel }: ReviewProps & { choice: Choice; cancel: () => void }) {
  const [id] = useState(() => crypto.randomUUID());
  const release = "release" in choice ? choice.release : null;
  const position = "position" in choice ? choice.position : null;
  const account = position?.account ?? data.accounts.find(a => a.accountId === release?.accountId);
  const holding = position?.holding ?? release;
  const [facilityId, setFacility] = useState(release?.facilityId ?? "");
  const [message, setMessage] = useState("");
  if (!account || !holding) return <p role="alert">Refresh the account selection.</p>;
  const prior = current(data.register.pledges).map(e => e.observation).find(p =>
    p.facilityId === facilityId && p.accountId === account.accountId && p.holdingId === holding.holdingId && p.linkId === holding.linkId);
  return <form className={box} onSubmit={event => {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    const quantity = release ? "0" : field(form, "quantity");
    if (!release && parseExactDecimal(quantity)?.units === 0n) {
      setMessage("To release an allocation, open Review release on its current record.");
      return;
    }
    const input: Pledge = {
      observationId: id, accountId: account.accountId, linkId: holding.linkId, holdingId: holding.holdingId,
      symbol: holding.symbol, quantity, facilityId, asOf: field(form, "asOf"), reference: field(form, "reference"),
      supersedes: prior?.observationId
    };
    save(id, async () => {
      const receipt = await recordPledge(data.fundProfileId, input);
      return { id: receipt.saved.observation.observationId, warning: receipt.warning };
    }, release ? "Pledge release recorded." : "Pledge recorded.");
  }}>
    <h4 className="font-semibold">{account.name} · {holding.symbol} · {holding.holdingId.slice(0, 8)}</h4>
    {position && <p>Reported quantity {position.holding.quantity} · {when(position.holding.readAt)}. Supply the total allocation for the selected facility.</p>}
    {prior && <p>Prior quantity {prior.quantity} · {calendarDay(prior.asOf)} · {prior.reference}</p>}
    {release && <p>This records zero pledged units for this facility. It does not release collateral with the lender.</p>}
    <div className={fields}>
      <label className="grid gap-1">Facility
        <Select required placeholder="Choose a facility" disabled={!!release} value={facilityId} onChange={e => setFacility(e.target.value)}>
          {data.liabilities.facilities.map(f => <option key={f.facilityId} value={f.facilityId}>
            {f.current.lenderName} · {f.current.currency} · {f.facilityId.slice(0, 8)}</option>)}
        </Select>
      </label>
      {!release && <Field key={facilityId} name="quantity" label="Pledged quantity" kind="amount" required />}
      <Field name="asOf" label="As of" kind="date" required />
      <Field name="reference" label="Evidence reference" required />
    </div>
    {message && <p role="alert">{message}</p>}
    <Actions submit={release ? "Confirm release record" : "Save pledged quantity"} cancel={cancel} />
  </form>;
}

type DateAction = { kind: "add" } | { kind: "replace" | "close"; flow: FundingDate };

export function FundingReview({ data, save }: ReviewProps) {
  const [action, setAction] = useState<DateAction | null>(null);
  const flows = new Map(current(data.register.funding).filter(e => !e.observation.closed)
    .map(e => [e.observation.observationId, e.observation]));
  return <>
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className="text-sm font-semibold">Funding calendar</h3>
      {!action && data.accounts.length > 0 && <Button size="sm" onClick={() => setAction({ kind: "add" })}>Add expected flow</Button>}
    </div>
    <p>Positive amounts are expected receipts. Negative amounts are expected payments. These dates do not affect cash.
      Rate changes and maturities appear only when reported. Their amounts are left open.</p>
    {action ? <FundingEditor action={action} data={data} save={save} cancel={() => setAction(null)} /> :
      <div className="overflow-x-auto">
        <DenseDataTable ariaLabel="Expected funding and dated facility terms" rows={data.calendar} getRowId={r => r.entryId}
          maxVisibleRows={null} emptyText="No reported maturities, resets or open funding dates." columns={[
            { id: "date", label: "Date", rowHeader: true, render: r => calendarDay(r.due) },
            { id: "event", label: "Event", render: r => r.event },
            { id: "subject", label: "Account or lender", render: r => <>{r.subject}<p className={secondary}>{r.confirmedInstitution ?? "Institution unconfirmed"}</p></> },
            { id: "amount", label: "Expected amount", numeric: true, render: r => r.signedAmount == null ? "No amount scheduled" : money(r.signedAmount, r.currency) },
            { id: "source", label: "Reference", render: r => r.reference ?? "No reference" },
            { id: "action", label: "Review", render: r => {
              const flow = flows.get(r.entryId);
              return flow ? <div className="flex flex-wrap gap-1">
                <Button size="sm" variant="outline" onClick={() => setAction({ kind: "replace", flow })}>Revise</Button>
                <Button size="sm" variant="outline" onClick={() => setAction({ kind: "close", flow })}>Close flow</Button>
              </div> : "Facility terms";
            } }
          ]} />
      </div>}
    <details><summary className="cursor-pointer">Funding date history</summary>
      {data.register.funding.map(({ observation: row, recordedBy, recordedAt }) =>
        <p key={row.observationId} className="py-1">{calendarDay(row.due)} · {row.description} · {money(row.amount, row.currency)}
          {" · "}{row.closed ? "Closed" : flows.has(row.observationId) ? "Open" : "Revised"} · {row.reference} · {recordedBy} · {when(recordedAt)}</p>)}
    </details>
  </>;
}

function FundingEditor({ data, save, action, cancel }: ReviewProps & { action: DateAction; cancel: () => void }) {
  const [id] = useState(() => crypto.randomUUID());
  const previous = "flow" in action ? action.flow : null;
  const close = action.kind === "close";
  const [accountId, setAccount] = useState(previous?.accountId ?? "");
  const account = data.accounts.find(a => a.accountId === accountId);
  return <form className={box} onSubmit={event => {
    event.preventDefault();
    if (!account) return;
    const form = new FormData(event.currentTarget);
    const input: FundingDate = {
      observationId: id, accountId, accountVersion: close && previous ? previous.accountVersion : account.subjectVersion,
      due: field(form, "due"), amount: field(form, "amount"), currency: field(form, "currency"),
      description: field(form, "description"), reference: field(form, "reference"),
      supersedes: previous?.observationId, closed: close
    };
    save(id, async () => ({ id: (await recordFundingDate(data.fundProfileId, input)).observation.observationId }),
      close ? "Expected flow closed. The original date remains in history." : "Expected flow recorded.");
  }}>
    {previous && previous.accountVersion !== account?.subjectVersion &&
      <p role="alert">The account changed. Check the evidence before assigning this flow to its current link or closing it.</p>}
    {close && <p>Closing removes this expected amount from the calendar. It does not mark a payment as settled.</p>}
    <div className={fields}>
      <label className="grid gap-1">Funding account
        <Select required placeholder="Select an account" value={accountId} disabled={!!previous} onChange={e => setAccount(e.target.value)}>
          {data.accounts.map(a => <option key={a.accountId} value={a.accountId}>{a.name} · {a.accountCode}</option>)}
        </Select>
      </label>
      <Field name="due" label="Expected date" kind="date" value={previous?.due} required readOnly={close} />
      <Field name="description" label="Description" value={previous?.description} required readOnly={close} />
      <Field name="currency" label="Currency" value={previous?.currency} required readOnly={!!previous} />
      <Field name="amount" label="Signed amount" kind="amount" value={previous?.amount} required readOnly={close} />
      <Field name="reference" label="Evidence reference" required />
    </div>
    <Actions submit={close ? "Confirm closing this flow" : "Record expected flow"} cancel={cancel} />
  </form>;
}
