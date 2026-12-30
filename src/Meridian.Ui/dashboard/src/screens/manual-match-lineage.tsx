import { TechnicalDetails } from "@/components/ui/technical-details";
import type { StatementManualMatchGroup } from "@/types/statement-run-detail.types";
import { formatAccountingDate, formatDateTimeLabel } from "./accounting-screen.formatting";

export function ManualMatchLineage({ group }: { group: StatementManualMatchGroup }) {
  return <section aria-label="Manual match lineage" className="space-y-1 border-l-2 border-border pl-3 text-xs">
    <p className="font-medium">Matched by {group.actor} · {formatDateTimeLabel(group.matchedAtUtc)}</p>
    <p>{group.reason}</p>
    <TechnicalDetails label="Match group and allocations">
      <p className="break-all font-mono">{group.matchGroupId}</p>
      <ul>{group.members.map(row => <li className="break-all tabular-nums" key={String(row.isStatement) + row.recordId}>
        {row.isStatement ? "Statement" : "Ledger"} · {row.reference} · {row.amount} {row.currency} · {row.quantity} units
        {row.settlementDate ? ` · settles ${formatAccountingDate(row.settlementDate)}` : ""}{row.externalTransactionId ? ` · ID ${row.externalTransactionId}` : ""}
      </li>)}</ul>
    </TechnicalDetails>
  </section>;
}
