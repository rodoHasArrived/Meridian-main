import { AmountCell } from "./AmountCell";
import { sumAmounts, toNumber } from "./money";
import { formatDecimal } from "@/lib/format";

export interface AgingTableRow {
  id: string;
  name: string;
  ref?: string | null;
  amounts: Array<number | string | null | undefined>;
}

export interface AgingTableProps {
  rows: AgingTableRow[];
  buckets?: string[];
  selectedRowId?: string | null;
  currency?: string;
  caption?: string;
  warnFrom?: number;
  onRowSelect?: (row: AgingTableRow) => void;
}

let injected = false;
function inject(): void {
  if (injected || typeof document === "undefined") return;
  injected = true;
  const css = `
.agt-wrap:focus-visible{outline:var(--focus-ring,2px solid var(--focus,#2D6FB3));outline-offset:-2px;}
.agt__empty{padding:16px 12px;font-family:var(--font-body,inherit);font-size:12px;color:var(--text-muted,#606870);text-align:center;}
.agt-wrap{overflow-x:auto;border:1px solid var(--border-color,#D2CDC3);border-radius:var(--radius-chip,2px);background:var(--bg-light,#F8F7F3);}
.agt{width:100%;min-width:720px;border-collapse:separate;border-spacing:0;font-family:var(--font-data,monospace);font-size:12px;}
.agt th,.agt td{text-align:right;white-space:nowrap;}
.agt th.agt--l,.agt td.agt--l{text-align:left;}
.agt thead th{padding:9px 12px;position:sticky;top:0;background:var(--bg-medium,#EBE8E1);z-index:1;font-family:var(--font-body,inherit);font-size:0.75rem;font-weight:600;font-variant:all-small-caps;letter-spacing:.03em;color:var(--text-muted,#606870);border-bottom:1px solid var(--border-strong,#AAA49A);border-right:1px solid var(--border-divider,#E2DED5);}
.agt thead th:last-child,.agt td:last-child{border-right:none;}
.agt td{padding:10px 12px;color:var(--text-primary,#20252B);border-top:1px solid var(--border-color,#D2CDC3);border-right:1px solid var(--border-divider,#E2DED5);vertical-align:top;}
.agt tbody tr:first-child td{border-top:none;}
.agt__name{font-family:var(--font-body,inherit);font-weight:600;}
.agt__ref{color:var(--text-secondary,#535C65);}
.agt__row--click{cursor:pointer;}
.agt__row--click:hover{background:var(--bg-hover,#EDEFF0);}
.agt__row--click:focus-visible{outline:2px solid var(--interaction-focus,#2D6FB3);outline-offset:-2px;}
.agt__row--on td{background:var(--interaction-selected-surface,#E7EDF2);}
.agt--warn{background:color-mix(in srgb,var(--orange,#986717) 8%,transparent);}
.agt--late{background:color-mix(in srgb,var(--red,#B54B42) 8%,transparent);}
.agt tfoot td{padding:10px 12px;background:var(--bg-medium,#EBE8E1);font-weight:700;border-top:2px solid var(--border-strong,#AAA49A);color:var(--text-primary,#20252B);}
.agt__foot-label{font-family:var(--font-body,inherit);font-variant:all-small-caps;letter-spacing:.03em;font-size:0.75rem;color:var(--text-secondary,#535C65);}
.agt__share{display:block;margin-top:2px;font-family:var(--font-body,inherit);font-size:0.75rem;font-weight:500;color:var(--text-muted,#606870);}
`;
  const el = document.createElement("style");
  el.setAttribute("data-meridian-component", "aging-table");
  el.textContent = css;
  document.head.appendChild(el);
}

export function AgingTable({
  rows,
  buckets = ["Current", "1-30", "31-60", "61-90", "90+"],
  selectedRowId = null,
  currency = "USD",
  caption = "Aging schedule",
  warnFrom = 2,
  onRowSelect
}: AgingTableProps) {
  inject();
  const showRef = rows.some((row) => row.ref != null && row.ref !== "");
  const lastBucketIndex = buckets.length - 1;
  const columnTotals = buckets.map((_, bucketIndex) => sumAmounts(rows.map((row) => row.amounts[bucketIndex])));
  const grandTotal = sumAmounts(columnTotals);

  const cellClass = (bucketIndex: number, value: number | string | null | undefined) => {
    const amount = toNumber(value);
    if (!Number.isFinite(amount) || amount === 0) return undefined;
    if (bucketIndex === lastBucketIndex) return "agt--late";
    if (bucketIndex >= warnFrom) return "agt--warn";
    return undefined;
  };

  return (
    <div className="agt-wrap" tabIndex={0} role="region" aria-label={caption || "Aging schedule"}>
      <table className="agt">
        <thead>
          <tr>
            <th className="agt--l" scope="col">Counterparty</th>
            {showRef ? <th className="agt--l" scope="col">Ref</th> : null}
            {buckets.map((bucket) => <th key={bucket} scope="col">{bucket}</th>)}
            <th scope="col">Total</th>
          </tr>
        </thead>
        <tbody>
          {rows.length === 0 ? (
            <tr>
              <td className="agt__empty" colSpan={(showRef ? 2 : 1) + buckets.length + 1}>No open items</td>
            </tr>
          ) : null}
          {rows.map((row) => {
            const selected = row.id === selectedRowId;
            return (
              <tr
                key={row.id}
                className={[
                  onRowSelect ? "agt__row--click" : "",
                  selected ? "agt__row--on" : ""
                ].filter(Boolean).join(" ") || undefined}
                tabIndex={onRowSelect ? 0 : undefined}
                aria-selected={selected || undefined}
                onClick={onRowSelect ? () => onRowSelect(row) : undefined}
                onKeyDown={onRowSelect ? (event) => {
                  if (event.key === "Enter" || event.key === " ") {
                    event.preventDefault();
                    onRowSelect(row);
                  }
                } : undefined}
              >
                <td className="agt--l agt__name">{row.name}</td>
                {showRef ? <td className="agt--l agt__ref">{row.ref}</td> : null}
                {buckets.map((bucket, bucketIndex) => (
                  <td key={bucket} className={cellClass(bucketIndex, row.amounts[bucketIndex])}>
                    <AmountCell value={toNumber(row.amounts[bucketIndex]) || 0} currency={currency} zeroDash />
                  </td>
                ))}
                <td>
                  <AmountCell value={sumAmounts(row.amounts)} currency={currency} strong />
                </td>
              </tr>
            );
          })}
        </tbody>
        <tfoot>
          <tr>
            <td className="agt--l agt__foot-label" colSpan={showRef ? 2 : 1}>Totals</td>
            {columnTotals.map((total, bucketIndex) => (
              <td key={buckets[bucketIndex]}>
                <AmountCell value={total} currency={currency} zeroDash strong />
                {grandTotal > 0 ? (
                  <span className="agt__share">{formatDecimal((total / grandTotal) * 100, 1)}%</span>
                ) : null}
              </td>
            ))}
            <td>
              <AmountCell value={grandTotal} currency={currency} strong />
            </td>
          </tr>
        </tfoot>
      </table>
    </div>
  );
}

AgingTable.displayName = "AgingTable";
