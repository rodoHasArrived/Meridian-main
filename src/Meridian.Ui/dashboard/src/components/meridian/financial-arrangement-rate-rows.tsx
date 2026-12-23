import type { ArrangementFixingDraft, ArrangementSpreadStepDraft } from "@/components/meridian/financial-arrangement-draft";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";

interface RowsProps<T extends object> {
  name: string;
  rows: T[];
  fields: ReadonlyArray<{ key: keyof T & string; label: string; type?: string }>;
  blank: T;
  onChange: (rows: T[]) => void;
}

/** Dated rows after the first, which the form shows as single fields. Numbering therefore starts at two. */
function Rows<T extends object>({ name, rows, fields, blank, onChange }: RowsProps<T>) {
  const title = name.charAt(0).toUpperCase() + name.slice(1);
  return (
    <div className="grid gap-2">
      {rows.map((row, index) => (
        <div key={index} className="flex flex-wrap items-end gap-2">
          {fields.map((field) => (
            <label key={field.key} className="grid gap-1 font-medium text-muted-foreground">{title} {index + 2} {field.label}
              <Input aria-label={`${title} ${index + 2} ${field.label}`} type={field.type} required value={String(row[field.key])}
                onChange={(e) => onChange(rows.map((current, i) => (i === index ? { ...current, [field.key]: e.target.value } : current)))} />
            </label>
          ))}
          <Button type="button" size="sm" variant="ghost" aria-label={`Remove ${name} ${index + 2}`}
            onClick={() => onChange(rows.filter((_, i) => i !== index))}>Remove</Button>
        </div>
      ))}
      <Button type="button" size="sm" variant="outline" className="w-fit" disabled={rows.length >= 1199}
        onClick={() => onChange([...rows, { ...blank }])}>Add {name}</Button>
    </div>
  );
}

/** Further observed fixings and contractual spread steps for a floating loan. */
export function ArrangementRateRows({ fixings, steps, onChange }: {
  fixings: ArrangementFixingDraft[];
  steps: ArrangementSpreadStepDraft[];
  onChange: (change: { moreFixings?: ArrangementFixingDraft[]; moreSpreadSteps?: ArrangementSpreadStepDraft[] }) => void;
}) {
  return (
    <fieldset className="grid gap-2 rounded border border-border/60 p-2 md:col-span-4">
      <legend>Further fixings and spread steps</legend>
      <Rows name="fixing" rows={fixings} blank={{ date: "", rate: "", source: "" }} onChange={(moreFixings) => onChange({ moreFixings })}
        fields={[{ key: "date", label: "date", type: "date" }, { key: "rate", label: "rate" }, { key: "source", label: "source" }]} />
      <Rows name="spread step" rows={steps} blank={{ date: "", spread: "", reason: "" }} onChange={(moreSpreadSteps) => onChange({ moreSpreadSteps })}
        fields={[{ key: "date", label: "date", type: "date" }, { key: "spread", label: "spread" }, { key: "reason", label: "reason" }]} />
    </fieldset>
  );
}
