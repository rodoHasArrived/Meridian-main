import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { exactDecimalText, parseExactDecimal } from "@/lib/exact-financial-value";

export interface ValueInspection {
  amount: string | number | null;
  currency?: string | null;
  unit?: string | null;
  condition?: string;
  basis?: string | null;
  freshness?: string | null;
  period?: string | null;
  reason?: string;
}

/** The signed source operand remains independent of rounding and debit/credit presentation. */
export function ValueInspector(props: ValueInspection) {
  const parsed = parseExactDecimal(props.amount);
  if (!parsed) return null;
  const operand = exactDecimalText(parsed);
  return <InspectionContent key={JSON.stringify(props)} {...props} operand={operand} />;
}

function InspectionContent({ operand, currency, unit, condition, basis, freshness, period, reason }: ValueInspection & { operand: string }) {
  const [notice, setNotice] = useState("");
  async function copy() {
    try {
      await navigator.clipboard.writeText(operand);
      setNotice("Source number copied.");
    } catch {
      setNotice("Copy unavailable. Select the source number to copy it manually.");
    }
  }
  const fields = [
    ["Currency", currency], ["Unit", unit === currency ? null : unit], ["Period", period], ["Basis", basis],
    ["Data condition", condition], ["Freshness", freshness]
  ] as const;
  return <section aria-label="Value inspector" className="grid min-w-0 gap-2 rounded-md border border-border bg-card p-3">
    <h3 className="text-sm font-semibold">Source number</h3>
    <div className="flex flex-wrap items-center gap-2">
      <div className="min-w-0 flex-[1_1_12rem]">
        <Input readOnly aria-label="Signed source number" value={operand} className="font-mono tabular-nums"
          onFocus={event => event.currentTarget.select()} />
      </div>
      <Button type="button" variant="outline" size="sm" onClick={() => void copy()}>Copy number</Button>
    </div>
    {notice && <p role="status" className="text-xs">{notice}</p>}
    {fields.some(([, value]) => value) && <dl className="grid grid-cols-2 gap-2 text-xs [overflow-wrap:anywhere]">
      {fields.map(([name, value]) => value && <div key={name}>
        <dt className="text-muted-foreground">{name}</dt><dd>{value}</dd>
      </div>)}
    </dl>}
    {reason && <p className="text-xs leading-5 [overflow-wrap:anywhere]">{reason}</p>}
  </section>;
}
