import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { StatusBanner } from "@/components/ui/status-banner";
import { financialBatchApi } from "@/lib/api/financial-batches.api";
import { describeApiError } from "@/lib/api-errors";
import { formatTimestamp } from "@/lib/format";
import type { StatementFetchSchedule } from "@/types";

export function StatementFetchProgress({ schedule, refresh }: { schedule: StatementFetchSchedule; refresh: () => Promise<void> }) {
  const [reason, setReason] = useState("");
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const p = schedule.progress;
  if (!p) return null;
  const retry = p.hasRetainedDocument && ["ImportFailed", "Cancelled"].includes(p.status);
  const id = `release-${schedule.scheduleId}`;
  async function release() {
    if (!p || busy || !reason.trim()) return;
    setBusy(true);
    setError("");
    try {
      await financialBatchApi.release(schedule.scheduleId, p.version, reason.trim());
      await refresh();
    } catch (failure) {
      setError(describeApiError(failure, "Refresh the schedule before replacing its retained statement.").summary);
    } finally {
      setBusy(false);
    }
  }
  return <div className="mt-1 flex max-w-80 flex-col gap-1 whitespace-normal text-xs">
    <b>{p.status} · attempt {p.attempt}</b>
    <span>Attempted {formatTimestamp(p.attemptedAt)}</span>
    {p.retrievedAt && <span>Retrieved {formatTimestamp(p.retrievedAt)} · {p.pages} pages · {p.records} records</span>}
    {p.importedAt && <span>Imported {formatTimestamp(p.importedAt)}. Check Period batches for balance verification.</span>}
    {p.status === "FetchFailed" && <span>Run now requests the complete period again.</span>}
    {retry && <>
      <span>Run now retries the retained document.</span>
      <details>
        <summary className="cursor-pointer underline">Request a new delivery instead</summary>
        <p>The next run will fetch the period again. The previous evidence stays in the audit history.</p>
        <Label htmlFor={id}>Reason for replacement</Label>
        <Input id={id} maxLength={512} value={reason} disabled={busy} onChange={e => setReason(e.target.value)} />
        <Button type="button" variant="outline" size="sm" busy={busy} disabled={!reason.trim()} onClick={() => void release()}>
          Release failed delivery
        </Button>
      </details>
    </>}
    {error && <StatusBanner role="alert" tone="danger" title={error} />}
  </div>;
}
