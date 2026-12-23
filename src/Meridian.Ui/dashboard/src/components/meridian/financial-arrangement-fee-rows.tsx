import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import type { ArrangementFeeBasis, ArrangementFeeKind, FinancialArrangementTemplate } from "@/types/financial-arrangement.types";

const MAX_FEES = 50;

/** One fee beyond the form's dedicated fields; values stay as typed until the server validates them. */
export interface ArrangementFeeDraft { feeId: string; kind: ArrangementFeeKind; basis: ArrangementFeeBasis; amount: string }

export interface ArrangementFeeCharge { kind: ArrangementFeeKind; basis: ArrangementFeeBasis; label: string }

/**
 * The charges a template calculates, each as one choice of when and on what. Offering pairs keeps a
 * percentage from being set against an amount the fee does not relate to.
 */
export function feeChargeOptions(template: FinancialArrangementTemplate | undefined): ArrangementFeeCharge[] {
  if (!template) return [];
  const [whole, wholeName]: [ArrangementFeeBasis, string] = template.usesDelayedDraw
    ? ["PercentOfCommitment", "% of total commitment"] : ["PercentOfOriginalPrincipal", "% of original principal"];
  const timed = (kind: ArrangementFeeKind, when: string): ArrangementFeeCharge[] => [
    { kind, basis: "FixedAmount", label: `${when}: fixed amount` },
    { kind, basis: whole, label: `${when}: ${wholeName}` }
  ];
  const options: ArrangementFeeCharge[] = [
    ...timed("PeriodicFixed", "Every payment date"),
    ...timed("Exit", "Final payment date"),
    ...timed("Upfront", "Start date"),
    { kind: "PerDraw", basis: "PercentOfEventAmount", label: "Each draw: % of the draw" },
    { kind: "PerDraw", basis: "FixedAmount", label: "Each draw: fixed amount" },
    { kind: "PerCancellation", basis: "PercentOfEventAmount", label: "Each cancellation: % of the cancelled amount" },
    { kind: "PerCancellation", basis: "FixedAmount", label: "Each cancellation: fixed amount" },
    { kind: "Commitment", basis: "AnnualRateOnUndrawnCommitment", label: "Undrawn commitment: annual rate" }
  ];
  return options.filter((option) => template.calculableFees.includes(option.kind));
}

const chargeKey = (charge: { kind: string; basis: string }) => `${charge.kind}:${charge.basis}`;

export function ArrangementFeeRows({ rows, options, currency, rateUnit, onChange }: {
  rows: ArrangementFeeDraft[];
  options: ArrangementFeeCharge[];
  currency: string;
  rateUnit: string;
  onChange: (rows: ArrangementFeeDraft[]) => void;
}) {
  if (options.length === 0) return null;
  const update = (index: number, change: Partial<ArrangementFeeDraft>) => onChange(rows.map((row, i) => (i === index ? { ...row, ...change } : row)));
  return (
    <fieldset className="grid gap-2 rounded border border-border/60 p-2 md:col-span-4" aria-label="Additional fees">
      <legend>Additional fees</legend>
      {rows.map((row, index) => (
        <div key={index} className="flex flex-wrap items-end gap-2">
          <label className="grid gap-1 font-medium text-muted-foreground">Fee {index + 1} charge
            <Select aria-label={`Fee ${index + 1} charge`} value={chargeKey(row)} onChange={(e) => {
              const option = options.find((o) => chargeKey(o) === e.target.value);
              if (option) update(index, { kind: option.kind, basis: option.basis });
            }}>
              {options.map((option) => <option key={chargeKey(option)} value={chargeKey(option)}>{option.label}</option>)}
            </Select>
          </label>
          <label className="grid gap-1 font-medium text-muted-foreground">Fee {index + 1} identifier
            <Input aria-label={`Fee ${index + 1} identifier`} required placeholder="e.g. agency" value={row.feeId} onChange={(e) => update(index, { feeId: e.target.value })} />
          </label>
          <label className="grid gap-1 font-medium text-muted-foreground">Fee {index + 1} {row.basis === "FixedAmount" ? `amount (${currency})` : `rate (${rateUnit})`}
            <Input aria-label={`Fee ${index + 1} amount`} required value={row.amount} onChange={(e) => update(index, { amount: e.target.value })} />
          </label>
          <Button type="button" size="sm" variant="ghost" aria-label={`Remove fee ${index + 1}`} onClick={() => onChange(rows.filter((_, i) => i !== index))}>Remove</Button>
        </div>
      ))}
      <Button type="button" size="sm" variant="outline" className="w-fit" disabled={rows.length >= MAX_FEES}
        onClick={() => onChange([...rows, { feeId: "", kind: options[0].kind, basis: options[0].basis, amount: "" }])}>Add fee</Button>
    </fieldset>
  );
}
