import { useId, useState } from "react";
import { FinancialValue } from "@/components/meridian/financial-value";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import type { BrokerageValueBridge, BrokerageValueBridgeEntry, BrokerageValueBridgeLine } from "@/types";

interface BridgeRow {
  id: string;
  label: string;
  amount: string | null;
  line: BrokerageValueBridgeLine | null;
}

/** The server does the arithmetic; this shows each step and the activity behind it. */
export function BrokerageValueBridgeResult({ bridge, onUseOpeningDate, onUseClosingDate }: {
  bridge: BrokerageValueBridge;
  onUseOpeningDate: (date: string) => void;
  onUseClosingDate: (date: string) => void;
}) {
  const [openKind, setOpenKind] = useState<string | null>(null);
  const activityId = useId();
  if (!bridge.isAvailable || !bridge.currency) {
    return <div role="group" aria-label="Change in value not explained" className="space-y-2">
      <p role="status">The change cannot be explained for these dates.</p>
      <ul className="list-disc space-y-1 pl-5 text-warning">{bridge.reasons.map(reason => <li key={reason}>{reason}</li>)}</ul>
      <div className="flex flex-wrap gap-2">
        {bridge.nearestOpeningDates.map(date => <Button key={`from-${date}`} type="button" size="sm" variant="outline"
          onClick={() => onUseOpeningDate(date)}>Start from {date}</Button>)}
        {bridge.nearestClosingDates.map(date => <Button key={`to-${date}`} type="button" size="sm" variant="outline"
          onClick={() => onUseClosingDate(date)}>End on {date}</Button>)}
      </div>
    </div>;
  }

  const currency = bridge.currency;
  const rows: BridgeRow[] = [
    { id: "opening", label: `Value on ${bridge.openingDate}`, amount: bridge.openingValue, line: null },
    ...bridge.lines.map(line => ({ id: line.kind, label: line.label, amount: line.amount, line })),
    { id: "closing", label: `Value on ${bridge.closingDate}`, amount: bridge.closingValue, line: null }
  ];
  const opened = bridge.lines.find(line => line.kind === openKind) ?? null;
  return <div className="space-y-3">
    <DenseDataTable<BridgeRow> ariaLabel={`Why the value changed, ${currency}`} rows={rows} getRowId={row => row.id} emptyText="No values." columns={[
      { id: "step", label: "Step", rowHeader: true, render: row => row.label },
      { id: "amount", label: "Amount", numeric: true, render: row =>
        <FinancialValue value={row.amount} currency={currency} signed={row.line !== null} condition="provisional" basis="Broker balances and recorded cash" /> },
      { id: "activity", label: "Activity", render: row => !row.line ? "Recorded balance"
        : row.line.entries.length === 0 ? "None recorded"
          : <Button type="button" size="sm" variant="ghost" aria-expanded={openKind === row.id} aria-controls={activityId}
              aria-label={`${openKind === row.id ? "Hide" : "Show"} activity for ${row.label}`}
              onClick={() => setOpenKind(current => current === row.id ? null : row.id)}>
              {row.line.kind === "Remainder" ? pluralizeCount(row.line.entries.length, "trade row")
                : pluralizeCount(row.line.entries.length, "row")}
            </Button> }
    ]} />
    <div id={activityId}>
      {opened ? <>
        {opened.kind === "Remainder" ? <p className="text-muted-foreground">These purchases, sales and mergers swapped cash for holdings. They are listed here and are not part of the amount.</p> : null}
        <DenseDataTable<BrokerageValueBridgeEntry> ariaLabel={`Activity for ${opened.label}`} rows={opened.entries} getRowId={entry => entry.transactionId}
          emptyText="None recorded." columns={[
            { id: "posted", label: "Date", rowHeader: true, render: entry => formatTimestamp(entry.postedAt, { timeZone: "UTC" }) },
            { id: "category", label: "Type", render: entry => entry.category === "Other" ? `Unclassified (${entry.transactionType})` : entry.category },
            { id: "detail", label: "Detail", render: entry => [entry.symbol, entry.description].filter(Boolean).join(" · ") || "Not given" },
            { id: "amount", label: "Amount", numeric: true, render: entry => entry.amount === null ? "Not given as cash"
              : <FinancialValue value={entry.amount} currency={currency} signed condition="provisional" /> },
            { id: "reference", label: "Broker reference", className: "font-mono", render: entry => entry.transactionId }
          ]} />
      </> : null}
    </div>
    <ul className="list-disc space-y-1 pl-5 text-muted-foreground">{bridge.notes.map(note => <li key={note}>{note}</li>)}</ul>
  </div>;
}
