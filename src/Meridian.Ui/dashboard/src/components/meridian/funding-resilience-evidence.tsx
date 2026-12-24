import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { AlmFundingResilience } from "@/types/asset-liability.types";

const unavailable = VALUE_STATE_LABELS.unavailable;

function delayText(row: AlmFundingResilience) {
  if (row.status !== "Funded") return row.status === "AlreadyShort" ? "None" : unavailable;
  if (row.fundedWithoutReceipts) return "Receipts not needed";
  return row.toleratedReceiptDelayDays == null ? unavailable : `${row.toleratedReceiptDelayDays} days`;
}

function increaseText(row: AlmFundingResilience) {
  if (row.status !== "Funded") return row.status === "AlreadyShort" ? "None" : unavailable;
  return row.toleratedProjectedIncreasePercent == null ? "No projected payments" : `${bondDecimalText(row.toleratedProjectedIncreasePercent)}%`;
}

/** How close each funded ladder is to breaking, and which holdings it depends on. Absent on earlier retained runs. */
export function FundingResilienceEvidence({ rows }: { rows?: AlmFundingResilience[] | null }) {
  if (!rows?.length) return null;
  const holdings = rows.flatMap((row) => row.holdings.map((holding) => ({ ...holding, currency: row.currency })));
  return <div className="space-y-1">
    <DenseDataTable
      ariaLabel="Funding headroom and tolerances"
      caption="Funding headroom and tolerances · contractual ladder without reinvestment · each limit changes one input alone, so limits cannot be combined"
      emptyText="No funding limits." rows={rows} getRowId={(row) => row.currency}
      getRowClassName={(row) => (row.status === "AlreadyShort" ? "text-danger" : undefined)}
      columns={[
        { id: "currency", label: "Currency", render: (row) => row.currency },
        { id: "headroom", label: "Lowest cash above reserve", align: "right", className: "font-mono", render: (row) => `${bondDecimalText(row.headroom, unavailable)}${row.status === "AlreadyShort" ? " · short" : ""}` },
        { id: "date", label: "Tightest day", render: (row) => row.tightestDate ?? unavailable },
        { id: "delay", label: "All receipts can be late by", render: delayText },
        { id: "increase", label: "Projected payments can rise by", render: increaseText }
      ]}
    />
    {holdings.length ? <DenseDataTable
      ariaLabel="Funding reliance on each holding"
      caption="Funding reliance on each holding · loss of its receipts with no recovery"
      emptyText="No holdings with receipts." rows={holdings} getRowId={(row) => `${row.currency}-${row.securityId}`}
      getRowClassName={(row) => (row.isCritical ? "text-danger" : undefined)}
      columns={[
        { id: "security", label: "Security", className: "break-all font-mono", render: (row) => row.securityId },
        { id: "currency", label: "Currency", render: (row) => row.currency },
        { id: "receipts", label: "Receipts in horizon", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.receiptsInHorizon) },
        { id: "loss", label: "Loss that can be absorbed", align: "right", className: "font-mono", render: (row) => `${bondDecimalText(row.toleratedLossPercent)}%` },
        { id: "total", label: "If all receipts are lost", render: (row) => row.isCritical
          ? `Short from ${row.firstShortfallDate}, largest ${bondDecimalText(row.largestShortfall)} ${row.currency}` : "Reserve still met" }
      ]}
    /> : null}
    {rows.flatMap((row) => row.notes.map((note) => <p key={`${row.currency}-${note}`} className="text-xs text-muted-foreground">{row.currency}: {note}</p>))}
  </div>;
}
