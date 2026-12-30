import { useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { bondDecimalText as amount } from "@/lib/bond-decimal-format";
import type { AlmCurrencyLadder, AlmFundingStressCurrency } from "@/types/asset-liability.types";

export function RetainedFunding({ row, scenario }: { row: AlmCurrencyLadder | AlmFundingStressCurrency; scenario: string }) {
  const [expanded, setExpanded] = useState(false);
  const funding = row.retainedFunding;
  if (!funding || !row.isComplete || row.currency !== funding.currency) return null;

  const title = `${scenario} · ${row.currency} retained funding`;
  return <details onToggle={event => setExpanded(event.currentTarget.open)} className="space-y-2 text-xs">
    <summary>{title} · {amount(funding.requiredFunding)} required</summary>
    {expanded && <>
      <p>Minimum reserve {amount(funding.minimumReserve)} {row.currency}. {funding.assumptions}</p>
      <DenseDataTable ariaLabel={title} rows={funding.observations} getRowId={point => point.date}
        emptyText="No dated observations." columns={[
          { id: "date", label: "Date", render: point => point.date },
          { id: "balance", label: "Cash above reserve before funding", align: "right", render: point => amount(point.reserveRelativeBalance) },
          { id: "increment", label: "Additional cash required", align: "right", render: point => amount(point.increment) },
          { id: "total", label: "Required to date", align: "right", render: point => amount(point.requiredToDate) }
        ]} />
      {funding.receipts.length > 0 && <DenseDataTable ariaLabel={`${title} without each receipt`}
        caption="Each row excludes one receipt. The effects cannot be added."
        rows={funding.receipts.map((receipt, index) => ({ ...receipt, index }))} getRowId={receipt => String(receipt.index)}
        emptyText="No receipts." columns={[
          { id: "date", label: "Payment date", render: receipt => receipt.paymentDate },
          { id: "security", label: "Security", render: receipt => receipt.securityId },
          { id: "amount", label: "Receipt", align: "right", render: receipt => `${amount(receipt.amount)} ${receipt.isForecast ? "forecast" : "contractual"}` },
          { id: "without", label: "Required without receipt", align: "right", render: receipt => amount(receipt.requiredWithoutReceipt) },
          { id: "extra", label: "Increase", align: "right", render: receipt => amount(receipt.additionalRequirement) }
        ]} />}
    </>}
  </details>;
}
