import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { cn } from "@/lib/utils";
import type { PromotionEvaluationResult } from "@/types";
import {
  useWalkForwardEvidenceRecorder,
  type WalkForwardEvidenceField,
  type WalkForwardEvidenceServices
} from "./trading-screen.walk-forward-evidence";

const statusTone = {
  success: "text-success",
  warning: "text-warning",
  danger: "text-danger"
} as const;

const fields: Array<{ field: WalkForwardEvidenceField; label: string; inputMode: "decimal" | "numeric" | "text"; placeholder: string }> = [
  { field: "outOfSampleSharpe", label: "Out-of-sample Sharpe", inputMode: "decimal", placeholder: "0.85" },
  { field: "outOfSampleMaxDrawdownPercent", label: "Out-of-sample max drawdown (%)", inputMode: "decimal", placeholder: "12.5" },
  { field: "degradationRatio", label: "Degradation ratio (OOS / in-sample)", inputMode: "decimal", placeholder: "0.70" },
  { field: "windowCount", label: "Windows evaluated", inputMode: "numeric", placeholder: "6" },
  { field: "sourceReference", label: "Retained walk-forward report", inputMode: "text", placeholder: "reports/walk-forward/2026-q4.json" }
];

export function WalkForwardEvidencePanel({
  evaluation,
  reevaluate,
  disabled,
  services
}: {
  evaluation: PromotionEvaluationResult | null;
  reevaluate: () => Promise<void>;
  disabled?: boolean;
  services?: WalkForwardEvidenceServices;
}) {
  const recorder = useWalkForwardEvidenceRecorder({ evaluation, reevaluate, disabled, services });
  const { panel } = recorder;
  if (!panel.visible) return null;

  return (
    <section aria-label={panel.title} className="rounded-lg border border-border/60 p-3 text-xs">
      <p className="font-semibold">{panel.title}</p>
      <p className={cn("mt-1", statusTone[panel.statusTone])}>{panel.statusText}</p>
      {panel.recordedRows.length > 0 && (
        <dl aria-label="Recorded walk-forward evidence" className="mt-2 grid gap-2 sm:grid-cols-3">
          {panel.recordedRows.map((row) => (
            <div key={row.id} className="min-w-0">
              <dt className="opacity-75">{row.label}</dt>
              <dd className="break-all font-mono">{row.value}</dd>
            </div>
          ))}
        </dl>
      )}
      <form
        className="mt-3 grid gap-2 sm:grid-cols-2"
        onSubmit={(event) => {
          event.preventDefault();
          void recorder.submit();
        }}
      >
        <fieldset className="contents" disabled={recorder.busy || disabled}>
          {fields.map((item) => (
            <label key={item.field} className={cn("grid gap-1", item.field === "sourceReference" && "sm:col-span-2")}>
              {item.label}
              <Input
                inputMode={item.inputMode}
                placeholder={item.placeholder}
                value={recorder.form[item.field]}
                onChange={(event) => recorder.updateField(item.field, event.target.value)}
                className={cn(item.field === "sourceReference" && "font-mono")}
              />
            </label>
          ))}
        </fieldset>
        <p className="text-muted-foreground sm:col-span-2">{panel.helpText}</p>
        <div className="sm:col-span-2">
          <Button
            type="submit"
            size="sm"
            variant="outline"
            disabled={!recorder.canSubmit}
            busy={recorder.busy}
            busyLabel="Recording..."
          >
            {panel.submitLabel}
          </Button>
        </div>
      </form>
      {recorder.confirmation && <p role="status" className="mt-2 text-success">{recorder.confirmation}</p>}
      {recorder.errorText && <p role="alert" className="mt-2 text-danger">{recorder.errorText}</p>}
    </section>
  );
}
