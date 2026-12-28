import { Search } from "lucide-react";
import { useMemo, useState } from "react";
import { FinancialValue } from "@/components/meridian/financial-value";
import {
  DenseDataTable,
  nextDenseSort,
  type DenseDataTableColumn,
  type DenseDataTableSortState
} from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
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
  const visible = useMemo(() => sortRecords(open.filter(row => matchesRecordFilter(row, filter)), sort), [open, filter, sort]);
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
    { id: "tradeDate", label: "Trade date", sortable: true, className: "whitespace-nowrap font-mono",
      render: ({ record }) => formatAccountingDate(record.tradeDate) },
    {
      id: "symbol", label: "Symbol", sortable: true, className: "statement-match-symbol",
      render: ({ record, state }) => <span className="grid grid-cols-[minmax(0,1fr)]">
        <span className="flex flex-wrap items-center gap-1.5 font-semibold">
          {record.symbol || record.activity}
          {state === "recorded" ? <Badge variant="success" className="min-h-0 px-1.5 py-0">Locked</Badge>
            : flaggedIds.has(record.breakId) ? <Badge variant="warning" className="min-h-0 px-1.5 py-0">Flagged</Badge> : null}
        </span>
        <span className="truncate font-mono text-muted-foreground" title={record.reference}>{record.reference}</span>
      </span>
    },
    { id: "units", label: "Units", numeric: true, sortable: true, hideable: true, render: ({ record }) => record.quantity },
    { id: "activity", label: "Type", hideable: true, render: ({ record }) => record.activity },
    { id: "recordId", label: "Record ID", defaultHidden: true, className: "break-all font-mono", render: ({ record }) => record.recordId },
    { id: "amount", label: "Amount", numeric: true, sortable: true,
      render: ({ record }) => <FinancialValue value={record.amount} currency={record.currency} condition="confirmed"
        decimals={exactPlaces(record.amount, record.currency)} /> }
  ];

  return <section className="statement-match-pane" aria-label={`${side} records`}>
    <header className="statement-match-pane-head">
      <h4>{side === "Statement" ? "Statement source" : "Internal book"}</h4>
      <span className="truncate font-mono text-xs text-muted-foreground" title={source}>{source}</span>
    </header>
    <div className="statement-match-filter">
      <Input type="search" value={filter} onChange={event => setFilter(event.target.value)} className="min-h-7 py-1 text-xs"
        leadingIcon={<Search className="h-3.5 w-3.5" />} aria-label={`Filter ${side.toLowerCase()} records`}
        placeholder="Filter symbol, reference, type…" />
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
