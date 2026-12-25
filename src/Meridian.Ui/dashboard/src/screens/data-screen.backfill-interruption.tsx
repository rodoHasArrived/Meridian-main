// What a backfill stopped by a host restart left missing, with one confirmed resubmission of only
// those dates. Nothing is submitted until the operator has seen the dates and confirmed.
import { useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { ErrorNotice } from "@/components/ui/error-notice";
import { LocalDateText } from "@/components/ui/local-date-text";
import { getBackfillInterruption, resubmitInterruptedBackfill } from "@/lib/api/operations-visibility.api";
import { pluralizeCount } from "@/lib/format";
import type { BackfillInterruptionRecovery, BackfillUncoveredRange } from "@/types/operations-visibility";

export function BackfillInterruption({ executionId }: { executionId: string }) {
  const [recovery, setRecovery] = useState<BackfillInterruptionRecovery | null>(null);
  const [failure, setFailure] = useState<{ title: string; error: unknown } | null>(null);
  const [busy, setBusy] = useState(false);

  async function run(title: string, action: () => Promise<BackfillInterruptionRecovery>) {
    setBusy(true);
    setFailure(null);
    try {
      setRecovery(await action());
    } catch (error) {
      // The dates on screen may no longer be right, so they have to be checked again.
      setRecovery(null);
      setFailure({ title, error });
    } finally {
      setBusy(false);
    }
  }

  const code = recovery?.state === "RangesMissing" ? recovery.confirmationCode : null;
  const symbols = new Set(recovery?.ranges.map(range => range.symbol)).size;
  return (
    <section aria-label={`Missing dates for job ${executionId}`} className="space-y-2 border-l-2 border-warning pl-3">
      <p className="text-sm font-medium text-foreground">The host restarted before this backfill finished.</p>
      {failure ? <ErrorNotice title={failure.title} error={failure.error} /> : null}
      {recovery ? (
        <div role="status" className="space-y-1 text-sm">
          <p>{recovery.message}</p>
          {recovery.resubmissionId ? <p className="break-all text-xs text-muted-foreground">Job {recovery.resubmissionId}: {recovery.resubmissionStatus}</p> : null}
        </div>
      ) : null}
      {recovery && recovery.ranges.length > 0 ? (
        <div className="max-h-72 overflow-auto">
          <DenseDataTable<BackfillUncoveredRange> ariaLabel="Dates not stored" rows={recovery.ranges} emptyText="No dates are missing."
            getRowId={range => `${range.symbol}:${range.from}`} columns={[
              { id: "symbol", label: "Symbol", rowHeader: true, render: range => range.symbol },
              { id: "from", label: "From", render: range => <LocalDateText value={range.from} /> },
              { id: "to", label: "To", render: range => <LocalDateText value={range.to} /> }
            ]} />
        </div>
      ) : null}
      <div className="flex flex-wrap gap-2">
        <Button type="button" size="sm" variant="outline" busy={busy && !code} disabled={busy}
          onClick={() => void run("Missing dates could not be checked.", () => getBackfillInterruption(executionId))}>
          {recovery || failure ? "Check again" : "Show missing dates"}
        </Button>
        {code ? (
          <Button type="button" size="sm" disabled={busy} busy={busy}
            onClick={() => void run("The missing dates were not submitted.", () => resubmitInterruptedBackfill(executionId, code))}>
            Submit only these dates ({pluralizeCount(symbols, "symbol")})
          </Button>
        ) : null}
      </div>
    </section>
  );
}
