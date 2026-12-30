import { Link, useLocation } from "react-router-dom";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { LocalDateText } from "@/components/ui/local-date-text";
import type { StatementRow, StatementScope, StatementTradeReview } from "@/lib/api/statement-accounting.api";
import { formatEnumLabel } from "@/lib/display-labels";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { statementPath } from "./statement-commands";

export function TradeEvidence({ row, trade, scope }: {
  row: StatementRow; trade: StatementTradeReview; scope: StatementScope;
}) {
  const { search } = useLocation();
  const heading = trade.lots.length ? "Posted tax lots" : "Broker lot evidence";
  const missing = VALUE_STATE_LABELS.unavailable;
  const money = (value?: string | null) => value == null ? missing : value + " " + (row.currency || "Currency missing");
  const sale = trade.sale;
  const lots = trade.lots;
  const method = trade.reliefMethod;
  const relief = method && (["Fifo", "Lifo", "Hifo"].includes(method) ? method.toUpperCase() : formatEnumLabel(method));
  return <section className="space-y-2" aria-label={heading}>
    <h5 className="font-semibold">{heading}</h5>
    <p className="text-xs text-muted-foreground">{trade.fromOrder ? "Posted from a broker order" :
      trade.selfAttested ? "Statement trade · Self-attested" : "Statement trade · Imported and posted by different users"}</p>
    <dl className="grid gap-x-4 gap-y-2 text-xs md:grid-cols-3 xl:grid-cols-5">
      <div><dt className="text-muted-foreground">Trade date</dt><dd><LocalDateText value={row.date} /></dd></div>
      <div><dt className="text-muted-foreground">Settlement date</dt>
        <dd>{trade.settlementDate ? <LocalDateText value={trade.settlementDate} /> : missing}</dd></div>
      {[
        ["Signed shares", trade.quantity], ["Net cash", money(trade.netCash)], ["Unit price", money(trade.unitPrice)], ["Fees", money(trade.fees)],
        [sale ? "Basis relieved" : "Carrying basis", money(trade.basis)],
        ...(sale ? [["Net gain or loss", money(trade.netGain)], ["Broker net gain or loss", money(trade.reportedNetGain)],
          ["Relief policy", [relief, trade.policyRevision].filter(Boolean).join(" · ") || missing]] : [])
      ].map(([key, value]) => <div key={key}><dt className="text-muted-foreground">{key}</dt>
        <dd className="break-words font-mono tabular-nums">{value}</dd></div>)}
    </dl>
    {!lots.length && <p className="text-xs">The broker maintains the lots. The ledger records the basis and the fill journals.</p>}
    {lots.length > 0 && <DenseDataTable tableId="statement-trade-lots" ariaLabel="Lot quantities and basis"
      rows={lots.map((lot, index) => ({ ...lot, key: lot.recordId + "-" + index }))} getRowId={lot => lot.key}
      emptyText="No lot allocations." maxVisibleRows={8} columns={[
        { id: "lot", label: "Lot", rowHeader: true, render: lot =>
          <span className="break-all font-mono">{lot.lotId}</span> },
        { id: "acquired", label: "Acquired", render: lot => <LocalDateText value={lot.acquired} /> },
        { id: "quantity", label: "Shares", numeric: true, render: lot => <span className="font-mono">{lot.quantity}</span> },
        { id: "basis", label: "Basis", numeric: true, render: lot =>
          <span className="whitespace-nowrap font-mono">{money(lot.basis)}</span> }
      ]} />}
    <div className="flex flex-wrap gap-3">
      {trade.journalIds.map((id, index) => <Link key={id} className="underline"
        to={statementPath(scope, id, search, true)}>Posted journal {index + 1}</Link>)}
    </div>
    {!!trade.batchIds.length && <details>
      <summary className="cursor-pointer">Posted lot batch and record IDs</summary>
      <ul className="break-all font-mono text-xs">
        {trade.batchIds.map(id => <li key={id}>Batch {id}</li>)}
        {lots.map((lot, index) => <li key={index}>{lot.lotId} · {lot.recordId}</li>)}
      </ul>
    </details>}
  </section>;
}
