import { formatEnumLabel } from "@/lib/display-labels";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { useState } from "react";
import { Link, useLocation } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Input } from "@/components/ui/input";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Select } from "@/components/ui/select";
import { LocalDateText } from "@/components/ui/local-date-text";
import { treatments, type StatementRow, type Treatment, type AccountingIntent } from "@/lib/api/statement-accounting.api";
import { statementPath, type StatementActions } from "./statement-commands";
import { StatementPreview } from "./statement-audit";
import { TradeEvidence } from "./statement-trade-evidence";

function label(row: StatementRow) {
  return row.externalTransactionId || row.event.economicId.slice(0, 12);
}

export function ActivityReview(actions: StatementActions) {
  const { search } = useLocation();
  const { workspace, disabledReason, preview, simulate, execute, clearPreview } = actions;
  const [selected, setSelected] = useState<string[]>([]);
  const [focusId, setFocusId] = useState("");
  const [filter, setFilter] = useState("");
  const [query, setQuery] = useState("");
  const visible = workspace.rows.filter(row => (!filter || filter === row.status) &&
    [row.description, row.transactionType, row.externalTransactionId, row.event.economicId, row.runId, row.symbol, row.institution]
      .some(value => value?.toLowerCase().includes(query.trim().toLowerCase())));
  const focus = visible.find(row => row.event.economicId === focusId) ?? visible.at(0);
  const events = visible.filter(row => selected.includes(row.event.economicId)).map(row => row.event);
  const editable = workspace.open && workspace.canManage;
  const clear = () => { setSelected([]); clearPreview(); };
  const columns: DenseDataTableColumn<StatementRow>[] = [
    { id: "select", label: "Draft", render: row => {
      if (row.journalEntryId && (row.journalStatus || !["Reserved", "PossibleDuplicate"].includes(row.status))) return <Link className="underline"
        to={statementPath(workspace.scope, row.journalEntryId, search)}>{row.journalStatus || "Inspect"}</Link>;
      if (row.status !== "Classified" && row.status !== "Reserved") return VALUE_STATE_LABELS.notApplicable;
      const id = row.event.economicId;
      return <Checkbox aria-label={"Select " + label(row)} checked={selected.includes(id)}
        disabled={events.length >= 25 && !selected.includes(id)}
        onCheckedChange={checked => { clearPreview(); setSelected(checked ? [...selected, id] : selected.filter(item => item !== id)); }} />;
    } },
    { id: "date", label: "Date", sortValue: row => row.date, render: row => <LocalDateText value={row.date} /> },
    { id: "source", label: "Source transaction", rowHeader: true, sortValue: row => label(row),
      render: row => <span className="block max-w-56 truncate" title={label(row)}>{label(row)}</span> },
    { id: "type", label: "Source type", sortValue: row => row.transactionType, render: row => row.transactionType },
    { id: "amount", label: "Signed amount", numeric: true,
      render: row => <span className="whitespace-nowrap font-mono">{row.amount} {row.currency || "Currency missing"}</span> },
    { id: "treatment", label: "Treatment", render: row => row.trade
      ? row.trade.sale ? "Sale" : "Purchase"
      : row.treatment ? treatments[row.treatment] : VALUE_STATE_LABELS.unavailable },
    { id: "status", label: "Decision", sortValue: row => row.status, render: row => formatEnumLabel(row.status) }
  ];
  const prepareReason = disabledReason || (!preview ? "Preview the selected events first" :
    !preview.proposable && !preview.rows.some(row => row.status === "Reserved") ? "Resolve the preview blockers" : undefined);
  return <>
    <div className="flex flex-wrap items-end gap-3">
      <label className="text-xs font-semibold">Find activity<Input type="search" value={query} placeholder="Source ID, memo, symbol…"
        onChange={event => { clear(); setQuery(event.target.value); }} /></label>
      <label className="text-xs font-semibold">Decision status<Select value={filter} onChange={event => { clear(); setFilter(event.target.value); }}>
        <option value="">All statuses</option>
        {[...new Set(workspace.rows.map(row => row.status))].sort().map(status => <option key={status}>{formatEnumLabel(status)}</option>)}
      </Select></label>
      <p>{visible.length} of {workspace.rows.length} activities · {events.length} selected</p>
      {editable && workspace.unenrolledFiles > 0 && <Button type="button" size="sm" variant="outline"
        disabled={!!disabledReason} disabledReason={disabledReason}
        onClick={() => execute({ action: "EnrollFiles" })}>Permanently include legacy files for this period</Button>}
    </div>
    <DenseDataTable columns={columns} rows={visible} getRowId={row => row.event.economicId}
      tableId="statement-classification-queue" ariaLabel="Retained statement activity" selectedRowId={focus?.event.economicId}
      onRowSelect={row => setFocusId(row.event.economicId)} getRowSelectAriaLabel={row => "Review " + label(row)}
      caption="Select a row to inspect the source. Check eligible rows to prepare up to 25 drafts."
      emptyText={workspace.rows.length ? "No activity matches the filters." : "No accepted activity in this scope."}
      tableClassName="min-w-[55rem]" maxVisibleRows={20} />
    {events.length > 0 && <div className="flex flex-wrap items-center gap-2">
      <Button type="button" size="sm" variant="outline" onClick={() => simulate({ events })}>Preview selected ({events.length})</Button>
      {editable && <Button type="button" size="sm" disabled={!!prepareReason} disabledReason={prepareReason}
        onClick={() => execute({ action: "Prepare", events })}>Prepare eligible drafts</Button>}
      <Button type="button" size="sm" variant="ghost" onClick={clear}>Clear selection</Button>
      <span className="text-muted-foreground">Preparation recalculates entries. Approval and posting stay in the journal workbench.</span>
    </div>}
    {preview && <StatementPreview preview={preview} />}
    {focus && <Decision key={focus.event.economicId} row={focus} actions={actions} />}
  </>;
}

function Duplicates({ row, actions }: { row: StatementRow; actions: StatementActions }) {
  const { workspace, disabledReason, execute } = actions;
  const duplicates = row.duplicates ?? [];
  if (duplicates.length === 0) return null;
  const events = [row.event];
  const count = row.duplicateCount ?? duplicates.length;
  const editable = workspace.canManage && workspace.open;
  const copyReason = disabledReason || (row.journalStatus && !["Rejected", "Reversed", "Rebooked"].includes(row.journalStatus)
    ? "Reject or reverse its journal before excluding this activity" : undefined);
  return <section className="space-y-2 rounded border border-border p-3" aria-label="Matching activity from other imports">
    <h5 className="font-semibold">Same amount, currency and date in another import ({count})</h5>
    <ul className="space-y-2">
      {duplicates.map(item => {
        const name = item.externalTransactionId || item.economicId.slice(0, 12);
        return <li key={item.economicId} className="flex flex-wrap items-center gap-2">
          <span className="min-w-0 break-words">{item.institution} · {name} · <LocalDateText value={item.date} /> ·{" "}
            {item.description || "No retained description"} · {item.batchId ? "Batch" : "File"} {(item.batchId || item.runId).slice(0, 12)} · {formatEnumLabel(item.status)}</span>
          {editable && row.canExclude !== false && row.status !== "Posted" && row.status !== "ExclusionPending" && <Button type="button" size="sm" variant="outline" disabled={!!copyReason}
            disabledReason={copyReason} aria-label={"Exclude this activity as a copy of " + name}
            onClick={() => execute({ action: "RequestExclusion", events, counterpartyEconomicId: item.economicId })}>Exclude as a copy</Button>}
        </li>;
      })}
    </ul>
    {count > duplicates.length && <p>{count - duplicates.length} more not shown.</p>}
    {editable && row.duplicateFingerprint && <div className="flex flex-wrap items-center gap-2">
      <Button type="button" size="sm" variant="outline" disabled={!!disabledReason} disabledReason={disabledReason}
        onClick={() => execute({ action: "ConfirmSeparate", events, duplicateFingerprint: row.duplicateFingerprint! })}>
        {count === 1 ? "Both occurred" : `All ${count + 1} occurred`}</Button>
      <span className="text-muted-foreground">Excluding a copy needs a second reviewer. Confirming lets each activity be booked.</span>
    </div>}
  </section>;
}

function Decision({ row, actions }: { row: StatementRow; actions: StatementActions }) {
  const { workspace, disabledReason, execute } = actions;
  const [treatment, choose] = useState<Treatment | "">(row.treatment ?? "");
  const [fields, setFields] = useState<Record<string, string>>({});
  const input = (name: string, title: string, type = "text") => <label className="text-xs font-semibold">{title}
    <Input type={type} value={fields[name] ?? ""} onChange={event => setFields({ ...fields, [name]: event.target.value })} /></label>;
  const events = [row.event];
  const intent: AccountingIntent = { action: "Adjudicate", events, treatment: treatment || undefined };
  const carry = treatment === "BorrowFee" || treatment === "PaymentInLieu";
  const transfer = treatment === "InternalTransfer";
  const fee = treatment === "Commission" || treatment === "WithholdingTax";
  if (transfer) {
    intent.counterpartyAccountId = fields.accountId;
    intent.counterpartyEconomicId = fields.otherEvent;
  }
  if (fee && fields.prior) intent.relatedJournalEntryId = fields.prior;
  if (treatment === "DividendDeclaration" && fields.runId) intent.positionRunId = fields.runId;
  if (carry) intent.shortCarry = {
    taxLotRecordId: fields.recordId, lotId: fields.lotId, accrualStart: fields.start, accrualEnd: fields.end, quantity: fields.quantity,
    ...(treatment === "BorrowFee" ? { referencePrice: fields.price, annualRate: fields.rate, daysPerYear: Number(fields.days || "360") }
      : { amountPerUnit: fields.dividend })
  };
  const required = transfer ? ["accountId", "otherEvent"] : carry ? ["recordId", "lotId", "start", "end", "quantity",
    ...(treatment === "BorrowFee" ? ["price", "rate"] : ["dividend"])] : [];
  const reviewReason = disabledReason || (!treatment || required.some(field => !fields[field]?.trim()) ? "Supply the treatment and required terms" : undefined);
  const approveReason = disabledReason || (!workspace.canApprove ? "Controller approval required" :
    workspace.actor.toLowerCase() === row.reviewer?.toLowerCase() ? "Another reviewer must approve the exclusion" : undefined);
  return <div className="space-y-3 border-t border-border pt-3">
    <h4 className="break-words font-semibold">{row.institution} · {label(row)} · {formatEnumLabel(row.status)}</h4>
    <p className="break-words">{row.description || "No retained description"} · {row.symbol || "No instrument"}</p>
    <p className="break-words">{row.explanation}</p>
    <details><summary className="cursor-pointer">Source and decision evidence</summary>
      <dl className="grid gap-2 pt-2 text-xs md:grid-cols-2">
        {[["Economic ID", row.event.economicId], ["Revision", row.event.revisionId], ["Run", row.runId],
          ["Batch", row.batchId], ["Security ID", row.securityId], ["Reviewer", row.reviewer], ["Evidence", row.evidenceId],
          ["Rule", row.ruleId && row.ruleId + " v" + row.ruleRevision], ["Journal", row.trade?.journalIds.join(", ") || row.journalEntryId]].map(([key, value]) =>
          <div key={key}><dt className="text-muted-foreground">{key}</dt><dd className="break-all font-mono">{value || VALUE_STATE_LABELS.unavailable}</dd></div>)}
      </dl>
    </details>
    {row.status === "Posted" && row.trade && <TradeEvidence trade={row.trade} scope={workspace.scope} row={row} />}
    <Duplicates row={row} actions={actions} />
    {workspace.canManage && workspace.open && !row.journalEntryId && !row.trade && !row.isTrade && <div className="grid items-end gap-3 md:grid-cols-3 xl:grid-cols-4">
      <label className="text-xs font-semibold">Reviewed treatment<Select value={treatment} onChange={event => choose(event.target.value as Treatment | "")}>
        <option value="">Select treatment</option>
        {Object.entries(treatments).map(([id, name]) => <option key={id} value={id}>{name}</option>)}
      </Select></label>
      {transfer && <>{input("accountId", "Other fund account ID")}{input("otherEvent", "Reciprocal economic ID")}
        <p>Review both sides and prepare from the outflow.</p></>}
      {fee && input("prior", "Posted accrual ID, if applicable")}
      {treatment === "DividendDeclaration" && input("runId", "Position run ID, if different")}
      {carry && <>{input("recordId", "Tax lot record ID")}{input("lotId", "Lot ID")}{input("quantity", "Borrowed units")}
        {input("start", "Accrual start", "date")}{input("end", "Exclusive end or pay date", "date")}
        {treatment === "BorrowFee" ? <>{input("price", "Reference price")}{input("rate", "Annual rate as fraction")}
          <label className="text-xs font-semibold">Day count<Select value={fields.days || "360"}
            onChange={event => setFields({ ...fields, days: event.target.value })}><option>360</option><option>365</option></Select></label>
        </> : input("dividend", "Dividend per unit")}</>}
      <Button type="button" size="sm" variant="outline" disabled={!!reviewReason} disabledReason={reviewReason}
        onClick={() => execute(intent)}>Record treatment</Button>
      <Button type="button" size="sm" variant="outline" disabled={!!disabledReason} disabledReason={disabledReason}
        onClick={() => execute({ action: "Reject", events })}>Reject classification</Button>
    </div>}
    {workspace.canManage && workspace.open && row.canExclude !== false && !["Posted", "Excluded", "AwaitingApproval"].includes(row.status) &&
      <div className="flex flex-wrap items-center gap-2">
        {row.status === "ExclusionPending" ?
          <Button type="button" size="sm" variant="outline" disabled={!!approveReason} disabledReason={approveReason}
            onClick={() => execute({ action: "ApproveExclusion", events })}>Approve exclusion</Button> :
          <Button type="button" size="sm" variant="outline" disabled={!!disabledReason} disabledReason={disabledReason}
            onClick={() => execute({ action: "RequestExclusion", events })}>Request exclusion</Button>}
        <span className="text-muted-foreground">A second reviewer must verify the evidence before this event can clear close.</span>
      </div>}
  </div>;
}
