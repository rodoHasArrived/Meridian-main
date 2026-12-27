// Backup and recovery card of Settings diagnostics. It reports receipts only; it cannot start a backup.
import { ArchiveRestore } from "lucide-react";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ErrorNotice } from "@/components/ui/error-notice";
import { StatusBanner } from "@/components/ui/status-banner";
import { TimeText } from "@/components/ui/time-text";
import { usePolledRead } from "@/hooks/use-polled-read";
import { getRecoveryStatus } from "@/lib/api/operations-visibility.api";
import { formatNumber, pluralizeCount } from "@/lib/format";
import type { RecoveryObjective, RecoveryRestoreCheck } from "@/types/operations-visibility";

const POLL_INTERVAL_MS = 300_000;
const minutes = (seconds: number) => `${formatNumber(seconds / 60, { maximumFractionDigits: 1 })} min`;

function objectiveText(objective: RecoveryObjective): string {
  if (objective.state === "Unproven" || objective.measuredSeconds === null || objective.limitSeconds === null) return "Unproven";
  return `${objective.state === "Proven" ? "Met" : "Not met"}: ${minutes(objective.measuredSeconds)}, limit ${minutes(objective.limitSeconds)}`;
}

function RestoreCheckResult({ check }: { check: RecoveryRestoreCheck | null | undefined }) {
  if (!check) return <>Never reported</>;
  if (!check.readable) return <>Could not be read</>;
  return (
    <>
      {check.passed ? "Passed" : "Failed"}, <TimeText value={check.completedAtUtc} fallback="time not recorded" />
      {check.passed ? null : <>. {check.lastPassedAtUtc ? <>Last passed <TimeText value={check.lastPassedAtUtc} /></> : "It has never passed"}</>}
      {check.overdue ? ". A newer result is overdue" : null}
    </>
  );
}

export function RecoveryStatusPanel() {
  const { data, error } = usePolledRead(getRecoveryStatus, POLL_INTERVAL_MS);
  return (
    <Card id="backup-and-recovery" className="panel-surface scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base"><ArchiveRestore className="h-4 w-4 text-primary" aria-hidden="true" />Backup and recovery</CardTitle>
        <CardDescription>What the backup and restore scripts last recorded here. A backup taken without saving its summary does not appear.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        {error ? <ErrorNotice error={error} title="Backup records could not be read." /> : null}
        {data && !error && !data.available ? <StatusBanner tone="warning" title="Backup records could not be read" detail="When the last backup ran is not known." /> : null}
        {data?.available && !error ? (
          <>
            <dl className="grid gap-3 text-sm sm:grid-cols-2">
              <div><dt className="text-xs text-muted-foreground">Last backup</dt><dd>{data.lastBackup
                ? <TimeText value={data.lastBackup.completedAtUtc} fallback="Time not recorded" /> : "Never recorded"}</dd></div>
              <div><dt className="text-xs text-muted-foreground">Last restore drill</dt><dd>{data.lastDrill
                ? <>{data.lastDrill.passed ? "Passed" : "Failed"}, <TimeText value={data.lastDrill.completedAtUtc ?? data.lastDrill.startedAtUtc} /></> : "Never recorded"}</dd></div>
              <div><dt className="text-xs text-muted-foreground">Nightly restore check</dt><dd><RestoreCheckResult check={data.restoreCheck} /></dd></div>
              <div><dt className="text-xs text-muted-foreground">Recent data that could be lost (RPO)</dt><dd>{objectiveText(data.recoveryPoint)}</dd></div>
              <div><dt className="text-xs text-muted-foreground">Time to recover (RTO)</dt><dd>{objectiveText(data.recoveryTime)}</dd></div>
            </dl>
            {data.lastBackupFailedAtUtc ? (
              <StatusBanner tone="danger" title="The latest backup attempt failed" detail={<>Failed <TimeText value={data.lastBackupFailedAtUtc} />. The full receipt is with the backup files.</>} />
            ) : null}
            {data.unreadableReceipts > 0 ? (
              <StatusBanner tone="warning" title={`${pluralizeCount(data.unreadableReceipts, "record")} could not be read`} detail="A later backup or drill may be missing from this card." />
            ) : null}
          </>
        ) : null}
        {!data && !error ? <p role="status" className="text-sm">Reading backup records…</p> : null}
      </CardContent>
    </Card>
  );
}
