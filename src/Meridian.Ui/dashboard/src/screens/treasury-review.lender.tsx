import { useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { comparePrincipal, previewLenderFile, type LedgerSelection } from "@/lib/api/treasury-review.api";
import type { FacilityInput, FacilityObservation } from "@/types/treasury-review";
import { calendarDay, field, Field, fields, box, money, useEvidence, Actions, Evidence } from "./treasury-review.shared";
import { FacilityEvidence } from "./treasury-review.terms";

const header = "observation_id,facility_id,lender_name,facility_kind,currency,as_of,principal,limit,rate_basis," +
  "fixed_rate_percent,floating_index,spread_percent,next_reset_date,maturity_date,accrued_interest," +
  "collateral_description,collateral_value,evidence_reference";

export function LenderFile({ profile, submit, cancel }: {
  profile: string; submit: (draft: FacilityInput) => void; cancel: () => void;
}) {
  const [file, setFile] = useState<File | null>(null);
  const [version, setVersion] = useState(0);
  return <section className={box} aria-label="Lender statement">
    <p>Choose a UTF-8 CSV with one observation and a stable observation ID. Leave the facility ID blank only for a new facility.</p>
    <details>
      <summary className="cursor-pointer">CSV header and accepted terms</summary>
      <code className="block select-all break-all py-2">{header}</code>
      <p>Use UUIDs for IDs, YYYY-MM-DD for dates, decimal percentages, and blank cells for unknowns.
        Enter CreditLine, SecuritiesBackedLine, TermLoan, Repo or Other for the kind. Enter Fixed or Floating for a known rate basis.
        Include a reference to the original statement.</p>
    </details>
    <label className="grid gap-1">Lender statement file
      <Input type="file" accept=".csv,text/csv" onChange={event => {
        setFile(event.currentTarget.files?.[0] ?? null);
        setVersion(value => value + 1);
        event.currentTarget.value = "";
      }} />
    </label>
    {file && <InspectFile key={version} file={file} profile={profile} submit={submit} />}
    <Button className="justify-self-start" size="sm" variant="outline" onClick={cancel}>Close statement</Button>
  </section>;
}

function InspectFile({ file, profile, submit }: {
  file: File; profile: string; submit: (draft: FacilityInput) => void;
}) {
  const read = useEvidence(async signal => {
    if (file.size > 131072) throw new Error("Choose a statement with up to 32,768 characters.");
    const csv = new TextDecoder("utf-8", { fatal: true }).decode(await file.arrayBuffer());
    if (!csv.trim() || csv.length > 32768) throw new Error("Choose a nonempty statement with up to 32,768 characters.");
    return previewLenderFile(profile, csv, signal);
  });
  if (read.state === "loading") return <p role="status">Checking {file.name}…</p>;
  if (read.state === "error") return <p role="alert">{read.message}</p>;
  const { observation, alreadyRecorded } = read.value;
  return <>
    <h4 className="font-semibold">Review {file.name} · {profile}</h4>
    <FacilityEvidence item={observation} />
    {alreadyRecorded ? <p role="status">Already recorded. Check the history for corrections.</p> :
      <Button size="sm" className="justify-self-start" onClick={() => submit(observation)}>Approve lender observation</Button>}
  </>;
}

export function CompareLedger({ profile, item, cancel }: { profile: string; item: FacilityObservation; cancel: () => void }) {
  const [selection, setSelection] = useState<LedgerSelection | null>(null);
  return <section className={box} aria-label="Ledger comparison">
    <h4 className="font-semibold">{item.lenderName} · Principal at {calendarDay(item.asOfDate)} · {money(item.principalOutstanding, item.currency)}</h4>
    <p>Choose a dedicated principal account in the same currency. This compares posted credits less debits through the observation date.
      Interest and undrawn credit stay separate. No journal is created.</p>
    <form className="grid gap-2" onChange={() => setSelection(null)} onSubmit={e => {
      e.preventDefault();
      const form = new FormData(e.currentTarget);
      const id = field(form, "financialId");
      setSelection({ observationId: item.observationId, bookId: field(form, "book"),
        account: field(form, "account"), ...(id ? { financialAccountId: id } : {}) });
    }}>
      <div className={fields}>
        <Field name="book" label="Ledger book ID" required />
        <Field name="account" label="Principal account name" required />
        <Field name="financialId" label="Financial account ID, if applicable" />
      </div>
      <Actions submit="Compare posted principal" cancel={cancel} />
    </form>
    {selection && <PostedPrincipal key={JSON.stringify(selection)} profile={profile} selection={selection} />}
  </section>;
}

function PostedPrincipal({ profile, selection }: { profile: string; selection: LedgerSelection }) {
  const read = useEvidence(signal => comparePrincipal(profile, selection, signal));
  if (read.state === "loading") return <p role="status">Checking posted entries…</p>;
  if (read.state === "error") return <p role="alert">{read.message}</p>;
  const result = read.value;
  return <>
    <p>{result.accountName} · {result.accountingBasis} · Through {calendarDay(result.asOf)}</p>
    <dl className={fields}>
      <Evidence label="Reported principal">{money(result.principal, result.currency)}</Evidence>
      <Evidence label="Posted principal">{money(result.postedLiability, result.currency)}</Evidence>
      <Evidence label="Reported less posted">{money(result.difference, result.currency)}</Evidence>
    </dl>
    <div className="overflow-x-auto">
      <DenseDataTable ariaLabel="Posted principal evidence" rows={result.lines} getRowId={row => row.lineId}
        emptyText="No matching posted entries. The ledger balance is unknown." maxVisibleRows={null} columns={[
          { id: "date", label: "Effective", rowHeader: true, render: r => calendarDay(r.effectiveDate) },
          { id: "journal", label: "Journal ID", render: r => r.journalId },
          { id: "line", label: "Line ID", render: r => r.lineId },
          { id: "debit", label: "Debit", numeric: true, render: r => money(r.debit, result.currency) },
          { id: "credit", label: "Credit", numeric: true, render: r => money(r.credit, result.currency) }
        ]} />
    </div>
  </>;
}
