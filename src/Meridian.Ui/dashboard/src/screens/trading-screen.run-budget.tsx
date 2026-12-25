import { Input } from "@/components/ui/input";
import type { PromotionGateForm, RunBudgetField } from "./trading-screen.promotion-evidence";

const fields: { field: RunBudgetField; label: string }[] = [
  { field: "budgetGross", label: "Largest position value" },
  { field: "budgetLoss", label: "Loss limit" },
  { field: "budgetTraded", label: "Total traded (optional)" }
];

/** The new run's own share of its account, for accounts that several strategies trade. */
export function RunBudgetFields({ form, disabled, update }: {
  form: PromotionGateForm; disabled: boolean; update: (field: RunBudgetField, value: string) => void;
}) {
  return <fieldset className="grid gap-3 rounded-lg border border-border/60 p-3 text-xs sm:grid-cols-3" disabled={disabled}>
    <legend className="px-1 font-semibold">Run budget (optional)</legend>
    <p className="text-muted-foreground sm:col-span-3">
      In the account&apos;s currency. Once a limit is reached, the run can only reduce its own position. Its open positions
      are not closed for it. Without a budget, only the account-wide limits apply.
    </p>
    {fields.map(({ field, label }) => <label key={field} className="grid gap-1">
      {label}
      <Input type="number" min="0.01" step="0.01" value={form[field] ?? ""} onChange={(event) => update(field, event.target.value)} />
    </label>)}
  </fieldset>;
}
