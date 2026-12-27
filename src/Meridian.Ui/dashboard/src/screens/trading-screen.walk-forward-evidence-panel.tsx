import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { formatDecimal, formatPercent, formatTimestamp } from "@/lib/format";
import { cn } from "@/lib/utils";
import type { PromotionEvaluationResult } from "@/types";
import {
  describeWalkForwardCandidate,
  useWalkForwardEvidenceRecorder,
  type WalkForwardEvidenceServices
} from "./trading-screen.walk-forward-evidence";

const statusTone = {
  success: "text-success",
  warning: "text-warning",
  danger: "text-danger"
} as const;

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
      {recorder.reports.length > 0 && (
        <ul aria-label="Retained walk-forward reports" className="mt-3 space-y-2">
          {recorder.reports.map((report) => (
            <li key={report.reportId} className="rounded border border-border/60 p-2">
              <p>
                {report.windows.length} window(s), {report.outOfSampleDays} test day(s), out-of-sample Sharpe{" "}
                {formatDecimal(report.outOfSampleSharpeRatio, 2)}, max drawdown{" "}
                {formatPercent(report.outOfSampleMaxDrawdownPercent * 100, { minimumFractionDigits: 1, maximumFractionDigits: 2 })}.
                Recorded by {report.recordedBy}, {formatTimestamp(report.recordedAt)}.
              </p>
              <ul className="mt-1 list-disc pl-4 text-muted-foreground">
                {report.disclosures.map((disclosure) => <li key={disclosure}>{disclosure}</li>)}
              </ul>
              {report.reportId === recorder.attachedReportId ? (
                <p className="mt-1 font-semibold">Attached to this run</p>
              ) : (
                <Button
                  type="button"
                  size="sm"
                  variant="outline"
                  className="mt-1"
                  disabled={recorder.busy || disabled}
                  onClick={() => void recorder.attachReport(report)}
                >
                  Attach this report
                </Button>
              )}
            </li>
          ))}
        </ul>
      )}
      {recorder.loaded && recorder.candidates.length < 2 ? (
        <p className="mt-3 text-muted-foreground">
          A report needs at least two completed backtests of this exact strategy revision: one to train on and a later one to test.
          Run them first, then evaluate the gate again.
        </p>
      ) : (
        <form
          className="mt-3 grid gap-2"
          onSubmit={(event) => {
            event.preventDefault();
            void recorder.submit();
          }}
        >
          <fieldset className="contents" disabled={recorder.busy || disabled || !recorder.loaded}>
            {recorder.windows.map((window, index) => (
              <div key={index} className="grid gap-2 sm:grid-cols-[1fr_1fr_auto] sm:items-end">
                {([["trainingRunId", "training"], ["testRunId", "test"]] as const).map(([field, role]) => (
                  <label key={field} className="grid gap-1">
                    {`Window ${index + 1} ${role} backtest`}
                    <Select
                      value={window[field]}
                      placeholder="Choose a backtest"
                      onChange={(event) => recorder.updateWindow(index, { [field]: event.target.value })}
                    >
                      {recorder.candidates.map((candidate) => (
                        <option key={candidate.runId} value={candidate.runId}>{describeWalkForwardCandidate(candidate)}</option>
                      ))}
                    </Select>
                  </label>
                ))}
                {recorder.windows.length > 1 && (
                  <Button type="button" size="sm" variant="outline" aria-label={`Remove window ${index + 1}`} onClick={() => recorder.removeWindow(index)}>
                    Remove
                  </Button>
                )}
              </div>
            ))}
            <div>
              <Button type="button" size="sm" variant="outline" onClick={recorder.addWindow}>Add window</Button>
            </div>
          </fieldset>
          <p className="text-muted-foreground">{panel.helpText}</p>
          <div>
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
      )}
      {recorder.confirmation && <p role="status" className="mt-2 text-success">{recorder.confirmation}</p>}
      {recorder.errorText && <p role="alert" className="mt-2 text-danger">{recorder.errorText}</p>}
    </section>
  );
}
