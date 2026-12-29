import { useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { recordLiability } from "@/lib/api/treasury-review.api";
import type { FacilityInput, FacilityObservation, FacilityKind } from "@/types/treasury-review";
import { calendarDay, dateRange, box, secondary, money, when, fields, Field, Actions, field, type ReviewProps } from "./treasury-review.shared";
import { Select } from "@/components/ui/select";
import { LenderFile, CompareLedger } from "./treasury-review.lender";

import { FacilityEvidence, kinds, rate } from "./treasury-review.terms";

function minimum(value: string | null | undefined, missingCount: number, currency: string) {
  if (value == null) return "Total unavailable";
  return (missingCount > 0 ? "At least " : "") + money(value, currency);
}

type Selection = { kind: "file" | "create" } | { kind: "history" | "next" | "correct" | "compare"; item: FacilityObservation };
export function BorrowingReview({ data, save }: ReviewProps) {
  const [selection, setSelection] = useState<Selection | null>(null);
  const item = selection && "item" in selection ? selection.item : null;
  const cancel = () => setSelection(null);
  const profile = data.fundProfileId;
  const submit = (input: FacilityInput) => save(input.observationId, async () =>
    ({ id: (await recordLiability(profile, input)).observationId }), "Facility observation recorded. The earlier records remain in history.");
  return <>
    <div className="flex flex-wrap items-center gap-2">
      <h3 className="mr-auto text-sm font-semibold">Outside borrowing</h3>
      {!selection && <>
        <Button size="sm" onClick={() => setSelection({ kind: "create" })}>Add facility</Button>
        <Button size="sm" variant="outline" onClick={() => setSelection({ kind: "file" })}>Preview lender CSV</Button>
      </>}
    </div>
    {selection?.kind === "file" && <LenderFile profile={profile} submit={submit} cancel={cancel} />}
    {selection?.kind === "compare" && <CompareLedger profile={profile} item={selection.item} cancel={cancel} />}
    {selection?.kind === "create" || selection?.kind === "next" || selection?.kind === "correct" ?
      <FacilityForm mode={selection.kind} item={item} submit={submit} cancel={cancel} /> : null}
    {selection?.kind === "history" && <section aria-label="Facility history" className={box}>
      <div className="flex flex-wrap items-center gap-2">
        <h4 className="mr-auto font-semibold">{selection.item.lenderName} · Facility history</h4>
        <Button size="sm" onClick={() => setSelection({ kind: "next", item: selection.item })}>New observation</Button>
        <Button size="sm" variant="outline" onClick={() => setSelection({ kind: "compare", item: selection.item })}>Compare with ledger</Button>
        <Button size="sm" variant="outline" onClick={cancel}>Close history</Button>
      </div>
      {data.liabilities.facilities.find(f => f.facilityId === selection.item.facilityId)?.history.map(row =>
        <details key={row.observationId} open={row.observationId === selection.item.observationId}>
          <summary className="cursor-pointer py-1">{calendarDay(row.asOfDate)} · {money(row.principalOutstanding, row.currency)} · {row.source}
            {row.supersededByObservationId ? " · Corrected" : row.observationId === selection.item.observationId ? " · Current" : " · Earlier"}</summary>
          <div className={box}>
            <FacilityEvidence item={row} />
            <p>Recorded by {row.recordedBy} · {when(row.recordedAt)}</p>
            {row.supersededByObservationId ? <p>Corrected by {row.supersededByObservationId}</p> :
              <Button size="sm" className="justify-self-start" variant="outline"
                onClick={() => setSelection({ kind: "correct", item: row })}>Correct observation</Button>}
          </div>
        </details>)}
    </section>}
    {!selection && <>
      <p className={secondary}>Only known amounts enter each total. Credit limits and collateral are excluded. Interest is shown separately.</p>
      {data.outsideTotals.length > 0 && <div className="overflow-x-auto">
        <DenseDataTable ariaLabel="Outside borrowing by currency" emptyText="No currency totals." rows={data.outsideTotals} getRowId={r => r.currency}
          maxVisibleRows={null} columns={[
            { id: "currency", label: "Currency", rowHeader: true, render: r => r.currency },
            { id: "facilities", label: "Facilities", numeric: true, render: r => r.facilityCount },
            { id: "principal", label: "Principal", numeric: true, render: r => <>{minimum(r.principalOutstanding, r.facilitiesWithUnknownPrincipal, r.currency)}
              <p className={secondary}>{r.facilitiesWithUnknownPrincipal} unknown</p></> },
            { id: "accrued", label: "Accrued interest", numeric: true, render: r => <>{minimum(r.accruedInterest, r.facilitiesWithUnknownAccruedInterest, r.currency)}
              <p className={secondary}>{r.facilitiesWithUnknownAccruedInterest} unknown</p></> },
            { id: "observed", label: "Observation dates", render: r => dateRange(r.oldestAsOfDate, r.latestAsOfDate) }
          ]} />
      </div>}
      <div className="overflow-x-auto">
        <DenseDataTable ariaLabel="Current outside facilities" rows={data.liabilities.facilities.map(f => f.current)}
          maxVisibleRows={null} getRowId={r => r.facilityId} emptyText="No outside facilities recorded for this fund." columns={[
            { id: "lender", label: "Lender", rowHeader: true, render: r => <>{r.lenderName}<p className={secondary}>{kinds[r.facilityKind]} · {r.facilityId.slice(0, 8)}</p></> },
            { id: "asof", label: "As of", render: r => <>{calendarDay(r.asOfDate)}<p className={secondary}>{r.source}</p></> },
            { id: "principal", label: "Principal", numeric: true, render: r => money(r.principalOutstanding, r.currency) },
            { id: "limit", label: "Limit", numeric: true, render: r => money(r.committedLimit, r.currency) },
            { id: "terms", label: "Rate", render: rate },
            { id: "maturity", label: "Maturity", render: r => calendarDay(r.maturityDate) },
            { id: "history", label: "Evidence", render: r => <Button size="sm" variant="outline"
              aria-label={"Review " + r.lenderName + " " + r.facilityId.slice(0, 8)}
              onClick={() => setSelection({ kind: "history", item: r })}>Review</Button> }
          ]} />
      </div>
    </>}
  </>;
}

function FacilityForm({ mode, item, submit, cancel }: {
  mode: "create" | "next" | "correct"; item: FacilityObservation | null;
  submit: (draft: FacilityInput) => void; cancel: () => void;
}) {
  const prior = mode === "correct" ? item : null;
  const [id] = useState(() => crypto.randomUUID());
  const [basis, setBasis] = useState(prior?.rateBasis ?? "");
  const [review, setReview] = useState<FacilityInput | null>(null);
  return <form className={box} onSubmit={event => {
    event.preventDefault();
    if (review) { submit(review); return; }
    const form = new FormData(event.currentTarget);
    const read = (key: string) => field(form, key) || null;
    setReview({
      observationId: id, facilityId: item?.facilityId, supersedesObservationId: prior?.observationId, source: "Manual",
      lenderName: field(form, "lender"), facilityKind: field(form, "kind") as FacilityKind,
      currency: field(form, "currency"), asOfDate: field(form, "asOf"), evidenceReference: read("reference"),
      principalOutstanding: read("principal"), committedLimit: read("limit"), accruedInterest: read("accrued"),
      rateBasis: basis === "Fixed" || basis === "Floating" ? basis : null, fixedRatePercent: read("fixed"),
      floatingIndex: read("index"), spreadPercent: read("spread"), nextRateResetDate: read("reset"),
      maturityDate: read("maturity"), collateralDescription: read("collateral"), collateralValue: read("value"), note: read("note")
    });
  }}>
    <h4 className="font-semibold">{prior ? "Correct observation" : item ? "New observation" : "Add facility"}</h4>
    <p>Leave unknown terms blank. Enter annual percentages as plain numbers. This records a manual observation.</p>
    <div hidden={!!review}>
      <fieldset className={fields} disabled={!!review}>
        <Field label="Lender name" name="lender" required value={item?.lenderName} readOnly={mode === "next"} />
        <label className="grid gap-1">Facility kind
          <Select required name="kind" defaultValue={item?.facilityKind ?? ""} placeholder="Select a kind">
            {Object.entries(kinds).filter(([key]) => mode !== "next" || item?.facilityKind === key).map(([key, label]) =>
              <option key={key} value={key}>{label}</option>)}
          </Select>
        </label>
        <Field label="Currency" name="currency" required value={item?.currency} readOnly={mode === "next"} />
        <Field label="As of" name="asOf" required kind="date" value={prior?.asOfDate} />
        <Field label="Principal outstanding" name="principal" kind="amount" value={prior?.principalOutstanding} />
        <Field label="Committed limit" name="limit" kind="amount" value={prior?.committedLimit} />
        <Field label="Accrued interest" name="accrued" kind="amount" value={prior?.accruedInterest} />
        <label className="grid gap-1">Rate basis
          <Select value={basis} onChange={e => setBasis(e.target.value)}>
            <option value="">Unknown</option><option>Fixed</option><option>Floating</option>
          </Select>
        </label>
        {basis === "Fixed" && <Field label="Fixed rate (%)" kind="amount" name="fixed" value={prior?.fixedRatePercent} />}
        {basis === "Floating" && <>
          <Field label="Floating index" name="index" value={prior?.floatingIndex} />
          <Field label="Spread (%)" kind="amount" name="spread" value={prior?.spreadPercent} />
          <Field label="Next rate reset" kind="date" name="reset" value={prior?.nextRateResetDate} />
        </>}
        <Field label="Maturity" kind="date" name="maturity" value={prior?.maturityDate} />
        <Field label="Collateral description" name="collateral" value={prior?.collateralDescription} />
        <Field label="Collateral value" name="value" kind="amount" value={prior?.collateralValue} />
        <Field label="Evidence reference" name="reference" value={prior?.evidenceReference} />
        <Field label={prior ? "Reason for correction" : "Note"} name="note" required={!!prior} />
      </fieldset>
    </div>
    {review && <FacilityEvidence item={review} />}
    {review && <Button className="justify-self-start" size="sm" variant="outline" onClick={() => setReview(null)}>Edit details</Button>}
    <Actions submit={review ? (prior ? "Record correction" : "Record observation") : "Review observation"} cancel={cancel} />
  </form>;
}
