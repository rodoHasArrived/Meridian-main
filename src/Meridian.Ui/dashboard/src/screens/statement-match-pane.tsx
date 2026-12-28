import { Lock, Search } from "lucide-react";
import { useMemo, useState } from "react";
import { FinancialValue } from "@/components/meridian/financial-value";
import {
  DenseDataTable,
  nextDenseSort,
  type DenseDataTableColumn,
  type DenseDataTableSortState
} from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import type { StatementMatchCandidate } from "@/types/statement-run-detail.types";
import { formatAccountingDate } from "./accounting-screen.formatting";
import { exactPlaces, matchesRecordFilter, sortRecords } from "./statement-match-selection";

interface PaneRow {
  record: StatementMatchCandidate;
  state: "open" | "staged" | "recorded";
}

const GROUP_LABELS = { staged: "Staged · not yet recorded", recorded: "Confirmed" } as const;

const REFERENCE_TAIL = 8;

/**
 * The source's own transaction ID identifies a record best, so it stands in for the evidence reference when stated.
 * Long values usually differ only at the end, so the end stays visible and the start truncates.
 */
function RecordReference({ record }: { record: StatementMatchCandidate }) {
  const externalId = record.externalTransactionId?.trim();
  const value = externalId || record.reference;
  const split = Math.max(0, value.length - REFERENCE_TAIL);
  return <span className="flex min-w-0 font-mono text-muted-foreground"
    title={externalId ? `External ID ${externalId} · Reference ${record.reference}` : record.reference}>
    {externalId ? <span className="flex-none whitespace-pre font-sans">ID </span> : null}
    {split ? <span className="truncate">{value.slice(0, split)}</span> : null}
    <span className={split ? "flex-none whitespace-pre" : "truncate"}>{value.slice(split)}</span>
  </span>;
}

export interface StatementMatchPaneProps {
  side: "Statement" | "Ledger";
  source: string;
  open: readonly StatementMatchCandidate[];
  staged: readonly StatementMatchCandidate[];
  recorded: readonly StatementMatchCandidate[];
  selectedIds: ReadonlySet<string>;
  likelyIds: ReadonlySet<string>;
  flaggedIds: ReadonlySet<string>;
  disabled: boolean;
  onToggle: (breakId: string, checked: boolean) => void;
}

/** One side of the split-pane matcher: filter, sortable records, then the rows already matched. */
export function StatementMatchPane({
  side, source, open, staged, recorded, selectedIds, likelyIds, flaggedIds, disabled, onToggle
}: StatementMatchPaneProps) {
  const [filter, setFilter] = useState("");
  const [sort, setSort] = useState<DenseDataTableSortState>({ columnId: "tradeDate", direction: "asc" });
  const [likelyOnly, setLikelyOnly] = useState(false);
  const likelyCount = open.filter(row => likelyIds.has(row.recordId)).length;
  const narrowed = likelyOnly && likelyCount > 0;
  const visible = useMemo(() => sortRecords(open.filter(row => matchesRecordFilter(row, filter)
    && (!narrowed || likelyIds.has(row.recordId) || selectedIds.has(row.breakId))), sort),
  [open, filter, sort, narrowed, likelyIds, selectedIds]);
  const rows: PaneRow[] = [
    ...visible.map(record => ({ record, state: "open" as const })),
    ...staged.map(record => ({ record, state: "staged" as const })),
    ...recorded.map(record => ({ record, state: "recorded" as const }))
  ];

  const columns: DenseDataTableColumn<PaneRow>[] = [
    {
      id: "select", label: "", srLabel: "Select", className: "statement-match-select",
      render: ({ record, state }) => state === "open"
        ? <Checkbox checked={selectedIds.has(record.breakId)} disabled={disabled}
            aria-label={`${side} ${record.reference} ${record.amount} ${record.currency}`}
            onCheckedChange={checked => onToggle(record.breakId, checked)} />
        : null
    },
    { id: "tradeDate", label: "Trade date", sortable: true, className: "whitespace-nowrap",
      render: ({ record }) => <span className="grid">
        <span className="font-mono">{formatAccountingDate(record.tradeDate)}</span>
        <span className="text-muted-foreground">{record.settlementDate ? `Settles ${formatAccountingDate(record.settlementDate)}` : "No settle date"}</span>
      </span> },
    {
      id: "symbol", label: "Symbol", sortable: true, className: "statement-match-symbol",
      render: ({ record, state }) => <span className="grid grid-cols-[minmax(0,1fr)]">
        <span className="flex flex-wrap items-center gap-1.5 font-semibold">
          {record.symbol || record.activity}
          {state === "recorded" ? <Badge variant="success" className="statement-match-tag"><Lock className="h-3 w-3" aria-hidden="true" />Locked</Badge>
            : flaggedIds.has(record.breakId) ? <Badge variant="warning" className="statement-match-tag">Flagged</Badge> : null}
        </span>
        <RecordReference record={record} />
      </span>
    },
    { id: "units", label: "Units", numeric: true, sortable: true, hideable: true, render: ({ record }) => record.quantity },
    { id: "activity", label: "Type", hideable: true, render: ({ record }) => record.activity },
    { id: "reference", label: "Reference", defaultHidden: true, className: "break-all font-mono", render: ({ record }) => record.reference },
    { id: "recordId", label: "Record ID", defaultHidden: true, className: "break-all font-mono", render: ({ record }) => record.recordId },
    { id: "amount", label: "Amount", numeric: true, sortable: true,
      render: ({ record }) => <FinancialValue value={record.amount} currency={record.currency} condition="confirmed"
        decimals={exactPlaces(record.amount, record.currency)} /> }
  ];

  return <section className="statement-match-pane" aria-label={`${side} records`}>
    <header className="statement-match-pane-head">
      <h4>{side === "Statement" ? "Statement source" : "Internal book"}</h4>
      {likelyCount ? <Button size="sm" variant="ghost" className="statement-match-likely" aria-pressed={narrowed}
        onClick={() => setLikelyOnly(!narrowed)}>Only likely counterparts ({likelyCount})</Button>
        : <span className="truncate font-mono text-xs text-muted-foreground" title={source}>{source}</span>}
    </header>
    <div className="statement-match-filter">
      <Input type="search" value={filter} onChange={event => setFilter(event.target.value)} className="min-h-7 py-1 text-xs"
        leadingIcon={<Search className="h-3.5 w-3.5" />} aria-label={`Filter ${side.toLowerCase()} records`}
        placeholder="Filter symbol, ID, reference…" />
      <span className="whitespace-nowrap font-mono text-xs text-muted-foreground">{visible.length} / {open.length}</span>
    </div>
    <DenseDataTable
      tableId={`statement-match-${side.toLowerCase()}`}
      ariaLabel={`${side} records to match`}
      columns={columns}
      rows={rows}
      getRowId={({ record, state }) => `${state}:${record.breakId}:${record.recordId}`}
      getRowGroup={({ state }) => state === "open" ? null : { id: state, label: GROUP_LABELS[state] }}
      getRowClassName={({ record, state }) => state !== "open" ? `statement-match-row--${state}`
        : selectedIds.has(record.breakId) ? "statement-match-row statement-match-row--selected"
          : likelyIds.has(record.recordId) ? "statement-match-row statement-match-row--likely" : "statement-match-row"}
      sort={sort}
      onToggleSort={columnId => setSort(current => nextDenseSort(current, columns.find(column => column.id === columnId) ?? { id: columnId }))}
      emptyText={filter ? `No records match “${filter}”` : "No eligible records"}
    />
  </section>;
}
