import { useState } from "react";
import { Link } from "react-router-dom";
import { BankBalanceReviewPanel } from "@/components/meridian/bank-balance-review-panel";
import { listAccountOversightBooks } from "@/lib/api/account-oversight.api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { appendRouteQuery, WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { confirmInstitution, readTreasuryCash } from "@/lib/api/treasury-review.api";
import type { InstitutionConfirmation, TreasuryAccount, TreasuryReviewData } from "@/types/treasury-review";
import { AccountProfile } from "./treasury-review.profile";
import { calendarDay, dateRange, Actions, box, current, Field, field, fields, missing, money, secondary, useEvidence, when, type ReviewProps } from "./treasury-review.shared";

export function AccountReview({ data }: ReviewProps) {
  const [selected, setSelected] = useState<TreasuryAccount | null>(null);
  const [profileAccount, setProfileAccount] = useState<string | null>(null);
  return <>
    <h3 className="text-sm font-semibold">Cash and broker margin</h3>
    <p className={secondary}>Cash and pending settlement come from the selected balance read. Neither indicates buying power.
      Margin remains a separate reported debt. Exclusions apply to institution totals.</p>
    <div className="overflow-x-auto">
      <DenseDataTable ariaLabel="Cash and margin by account" rows={data.accounts} getRowId={row => row.accountId}
        maxVisibleRows={null} emptyText="No active accounts for this fund." columns={[
          { id: "name", label: "Account", rowHeader: true, render: r => <>
            {r.supportsPhysicalProfile ? <Button size="sm" variant="ghost" className="h-auto whitespace-normal px-0 text-left underline underline-offset-2"
              aria-label={"View profile for " + r.name} aria-haspopup="dialog"
              onClick={() => setProfileAccount(r.accountId)}>{r.name}</Button> : r.name}
            <p className={secondary}>{r.accountCode}</p>
          </> },
          { id: "cash", label: "Reported cash", numeric: true, render: r => money(r.balance?.cash, r.balance?.currency) },
          { id: "pending", label: "Pending settlement", numeric: true, render: r => money(r.balance?.pendingSettlement, r.balance?.currency) },
          { id: "source", label: "Balance source", render: r => <>{r.balance?.source ?? missing}
            <p className={secondary}>{calendarDay(r.balance?.asOf)}</p>{r.cashExcluded && <p>{r.cashExcluded}</p>}</> },
          { id: "margin", label: "Margin debit", numeric: true, render: r => money(r.margin, r.marginCurrency) },
          { id: "reported", label: "Broker report", render: r => <>{[r.broker, r.environment].filter(Boolean).join(" · ")}
            {r.reportedAt && <p className={secondary}>{when(r.reportedAt)}</p>}{r.marginExcluded && <p>{r.marginExcluded}</p>}</> },
          { id: "trace", label: "Evidence", render: r => r.balance ?
            <Button size="sm" variant="outline" aria-label={"Trace cash for " + r.name} onClick={() => setSelected(r)}>Trace cash</Button> : "No read" }
        ]} />
    </div>
    {profileAccount && <AccountProfile key={JSON.stringify([data.fundProfileId, profileAccount])}
      profile={data.fundProfileId} account={profileAccount} close={() => setProfileAccount(null)} />}
    {selected?.balance && <section className={box} aria-label="Cash evidence">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h4>{selected.name} · Balance reads in recorded history</h4>
        <Button size="sm" variant="outline" onClick={() => setSelected(null)}>Close evidence</Button>
      </div>
      <Trace key={selected.balance.snapshotId} profile={data.fundProfileId} account={selected.accountId}
        snapshot={selected.balance.snapshotId} isBank={selected.isBank === true} />
    </section>}
  </>;
}

function Trace({ profile, account, snapshot, isBank }: { profile: string; account: string; snapshot: string; isBank: boolean }) {
  const [showBooks, setShowBooks] = useState(false);
  const read = useEvidence(signal => readTreasuryCash(profile, account, snapshot, signal));
  if (read.state === "loading") return <p role="status">Reading cash history…</p>;
  if (read.state === "error") return <p role="alert">{read.message}</p>;
  const selected = read.value.reads.find(row => row.snapshotId === snapshot);
  return <div className="grid gap-3 overflow-x-auto">
    <DenseDataTable ariaLabel="Recorded cash sources" emptyText="No retained cash reads." rows={read.value.reads} getRowId={r => r.snapshotId} maxVisibleRows={null}
      columns={[
        { id: "date", label: "As of", rowHeader: true, render: r => <>{calendarDay(r.asOf)}{r.snapshotId === snapshot && <p>Selected</p>}</> },
        { id: "source", label: "Source and read ID", render: r => <>{r.source}<p className="break-all font-mono">{r.snapshotId}</p></> },
        { id: "cash", label: "Cash", numeric: true, render: r => money(r.cash, r.currency) },
        { id: "difference", label: "Selected less this read", numeric: true,
          render: r => {
            if (r.snapshotId === snapshot) return VALUE_STATE_LABELS.notApplicable;
            if (selected?.currency && r.currency && r.currency !== selected.currency) return "Different currency";
            return r.selectedLessRead == null ? "Cannot compare" : money(r.selectedLessRead, r.currency);
          } },
        { id: "pending", label: "Pending", numeric: true, render: r => money(r.pendingSettlement, r.currency) },
        { id: "provider", label: "Provider time", render: r => when(r.providerBalanceAt) },
        { id: "read", label: "Fetched", render: r => when(r.fetchedAt) },
        { id: "recorded", label: "Recorded", render: r => when(r.recordedAt) }
      ]} />
    <div className="flex flex-wrap items-center gap-2">
      {isBank && <BankBalanceReviewPanel accountId={account} expectedSnapshotId={snapshot} />}
      {selected?.currency && (showBooks
        ? <CashCases profile={profile} account={account} currency={selected.currency} />
        : <Button variant="outline" onClick={() => setShowBooks(true)}>Find account cash cases</Button>)}
    </div>
  </div>;
}

function CashCases({ profile, account, currency }: { profile: string; account: string; currency: string }) {
  const read = useEvidence(signal => listAccountOversightBooks(profile, { signal }));
  if (read.state === "loading") return <p role="status">Checking accessible account books…</p>;
  if (read.state === "error") return <p role="alert">Could not verify the accessible ledger books for this fund.</p>;
  const matches = read.value.filter(book => book.fundStructureNodeId.toLowerCase() === account.toLowerCase()
    && book.fundProfileId === profile && book.baseCurrency === currency);
  if (matches.length === 0) return <p className={secondary}>No accessible account book for this account and currency.</p>;
  return <div className="grid gap-1">
    <p className={secondary}>Review cash cases in the account book. Check the date and supporting evidence for each case.</p>
    {matches.map(book => <Link className="underline" key={book.ledgerBookId} to={appendRouteQuery(
      WORKSTATION_ROUTE_CATALOG.accountingReconciliation,
      { oversight: "cases", fundProfileId: profile, accountId: account, ledgerBookId: book.ledgerBookId }
    ) + "#account-oversight"}>Cash cases · {book.displayName} · {currency}</Link>)}
  </div>;
}

interface Subject {
  label: string;
  key: string;
  accountId?: string;
  facilityId?: string;
  subjectVersion: string;
  prior?: InstitutionConfirmation;
}

function subjects(data: TreasuryReviewData): Subject[] {
  const matches = current(data.register.institutions).map(e => e.observation);
  const accounts = data.accounts.map(a => ({
    label: [a.name, a.accountCode, a.institutionHint].filter(Boolean).join(" · "),
    key: "account-" + a.accountId, accountId: a.accountId, subjectVersion: a.subjectVersion,
    prior: matches.find(m => m.accountId === a.accountId)
  }));
  const facilities = data.facilities.map(f => {
    const item = data.liabilities.facilities.find(row => row.facilityId === f.facilityId)?.current;
    return {
      label: [item?.lenderName, item?.currency, "Facility " + f.facilityId.slice(0, 8)].filter(Boolean).join(" · "),
      key: "facility-" + f.facilityId, facilityId: f.facilityId, subjectVersion: f.subjectVersion,
      prior: matches.find(m => m.facilityId === f.facilityId)
    };
  });
  return [...accounts, ...facilities];
}

export function InstitutionReview({ data, save }: ReviewProps) {
  const [selected, setSelected] = useState<Subject | null>(null);
  const catalog = new Map(data.register.institutions.map(e => [e.observation.institutionId, e.observation.legalName]));
  return <>
    <h3 className="text-sm font-semibold">Exposure by confirmed institution</h3>
    <p className={secondary}>Only confirmed, current matches enter these totals. Signed cash can include negative balances.
      Known amounts exclude missing figures. Debt and cash are shown separately.</p>
    <div className="overflow-x-auto">
      <DenseDataTable ariaLabel="Confirmed institution totals" rows={data.byInstitution}
        emptyText="No matching evidence. Confirm the account or facility below." maxVisibleRows={null}
        getRowId={r => [r.institutionId, r.measure, r.currency].join("-")} columns={[
          { id: "name", label: "Institution", rowHeader: true, render: r => <>{r.legalName}<p className={secondary}>{r.institutionId.slice(0, 8)}</p></> },
          { id: "measure", label: "Measure", render: r => r.measure },
          { id: "total", label: "Known amount", numeric: true, render: r =>
            (!r.knownAmount ? missing + " · " + r.currency : (r.unknown > 0 && r.measure === "Outside principal" ? "At least " : "") + money(r.knownAmount, r.currency)) },
          { id: "count", label: "Observations", numeric: true, render: r => r.observations },
          { id: "unknown", label: "Unknown amounts", numeric: true, render: r => r.unknown },
          { id: "dates", label: "As of", render: r => dateRange(r.firstAsOf, r.lastAsOf) }
        ]} />
    </div>
    {selected ? <ConfirmMatch subject={selected} catalog={catalog} cancel={() => setSelected(null)} save={save} profile={data.fundProfileId} /> :
      <div className="overflow-x-auto">
        <DenseDataTable ariaLabel="Institution identity review" rows={subjects(data)} getRowId={r => r.key} maxVisibleRows={null}
          emptyText="No accounts or facilities to match." columns={[
            { id: "subject", label: "Account or facility", rowHeader: true, render: r => r.label },
            { id: "legal", label: "Confirmed legal name", render: r => !r.prior ? "Unconfirmed" :
              r.prior.subjectVersion === r.subjectVersion ? r.prior.legalName : "Changed · Review again" },
            { id: "source", label: "Evidence reference", render: r => r.prior?.reference ?? missing },
            { id: "action", label: "Identity", render: r => <Button size="sm" variant="outline"
              aria-label={"Review match for " + r.label} onClick={() => setSelected(r)}>Review match</Button> }
          ]} />
      </div>}
    <details><summary className="cursor-pointer">Confirmation history</summary>
      {data.register.institutions.map(({ observation: row, recordedAt, recordedBy }) =>
        <p key={row.observationId} className="break-words py-1">{when(recordedAt)} · {recordedBy} · {row.accountId || row.facilityId}
          {" · "}{row.legalName} · {row.institutionId} · {row.reference}</p>)}
    </details>
  </>;
}

function ConfirmMatch({ subject, catalog, profile, cancel, save }: {
  subject: Subject; catalog: Map<string, string>; profile: string; cancel: () => void; save: ReviewProps["save"];
}) {
  const [choice, setChoice] = useState("");
  const [id] = useState(() => crypto.randomUUID());
  const [newBank] = useState(() => crypto.randomUUID());
  return <form className={box} onSubmit={event => {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    const input: InstitutionConfirmation = {
      observationId: id, institutionId: choice === "new" ? newBank : choice, legalName: field(form, "legalName"),
      accountId: subject.accountId, facilityId: subject.facilityId, subjectVersion: subject.subjectVersion,
      reference: field(form, "reference"), supersedes: subject.prior?.observationId
    };
    save(id, async () => ({ id: (await confirmInstitution(profile, input)).observation.observationId }), "Institution match confirmed.");
  }}>
    <h4 className="font-semibold">{subject.label} · {subject.accountId ?? subject.facilityId}</h4>
    <p>Check a statement or agreement before grouping exposures. Matching display names alone cannot confirm legal identity.</p>
    {subject.prior && <p>Previous match · {subject.prior.legalName} · {subject.prior.reference}</p>}
    <div className={fields}>
      <label className="grid gap-1">Institution
        <Select required value={choice} onChange={e => setChoice(e.target.value)} placeholder="Choose after review">
          {[...catalog].map(([key, name]) => <option key={key} value={key}>{name} · {key.slice(0, 8)}</option>)}
          <option value="new">Add institution</option>
        </Select>
      </label>
      <Field key={choice} label="Legal name" name="legalName" value={catalog.get(choice)} readOnly={choice !== "new"} required />
      <Field label="Evidence reference" name="reference" required />
    </div>
    <Actions submit="Confirm institution match" cancel={cancel} />
  </form>;
}
