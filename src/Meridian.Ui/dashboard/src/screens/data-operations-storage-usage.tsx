/**
 * Storage use by information class: a read-only measurement of what the host stores and where.
 * Nothing here moves or deletes data.
 */

import { useCallback, useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { ApiError } from "@/lib/api-errors";
import { getStorageUsageByInformationClass } from "@/lib/api/market-data-lifecycle.api";
import { formatBytes } from "@/screens/data-operations-maintenance.view-model";
import { storageUsageRows, summarizeStorageUsage } from "@/screens/data-operations-storage-usage.view-model";
import type { StorageUsageBucket, StorageUsageReport } from "@/types/market-data-lifecycle.types";

type UsageState =
  | { kind: "loading" }
  | { kind: "ready"; value: StorageUsageReport }
  | { kind: "failed"; tone: "warning" | "danger"; message: string };

export function StorageUsageSection() {
  const [state, setState] = useState<UsageState>({ kind: "loading" });
  const [measuring, setMeasuring] = useState(false);

  const measure = useCallback(async () => {
    setMeasuring(true);
    try {
      setState({ kind: "ready", value: await getStorageUsageByInformationClass() });
    } catch (reason) {
      setState(toFailure(reason));
    } finally {
      setMeasuring(false);
    }
  }, []);

  useEffect(() => { void measure(); }, [measure]);

  return (
    <section aria-labelledby="storage-usage-title" className="space-y-3">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div>
          <h3 id="storage-usage-title" className="text-sm font-semibold">Storage use by information class</h3>
          <p className="text-xs text-muted-foreground">
            File sizes under the storage root and its tiers, grouped by what the files hold. Financial and operational
            records are shown apart from market data because market-data retention never deletes them.
          </p>
        </div>
        <Button type="button" size="sm" variant="outline" disabled={measuring} onClick={() => void measure()}>
          {measuring ? "Measuring…" : "Measure again"}
        </Button>
      </div>

      {state.kind === "loading" ? <p className="text-xs text-muted-foreground" role="status">Measuring stored information…</p> : null}
      {state.kind === "failed" ? <StatusBanner tone={state.tone} title="Storage use could not be measured" detail={state.message} /> : null}

      {state.kind === "ready" ? <UsageDetail report={state.value} /> : null}
    </section>
  );
}

function UsageDetail({ report }: { report: StorageUsageReport }) {
  const summary = summarizeStorageUsage(report);
  const rows = storageUsageRows(report);
  return (
    <>
      <StatusBanner tone={report.truncated ? "warning" : "info"} title={summary.headline} detail={summary.detail} />
      <ul className="space-y-2" aria-label="Storage use by information class">
        {rows.map((row) => (
          <li key={row.key} className="rounded-[2px] border border-border p-3 text-xs">
            <div className="flex flex-wrap items-baseline justify-between gap-2">
              <span className="font-medium">{row.label}</span>
              <span>{row.bytesLabel} · {row.share} · {row.filesLabel}</span>
            </div>
            <div className="text-muted-foreground">{row.description}</div>
            {row.contributors ? <div className="text-muted-foreground">Largest: {row.contributors}</div> : null}
          </li>
        ))}
      </ul>
      {report.marketData.logicalPartitions > 0 ? (
        <div className="grid gap-3 text-xs sm:grid-cols-3">
          <BucketList title="Market data by tier" buckets={report.marketData.byTier} />
          <BucketList title="Market data by event type" buckets={report.marketData.byEventType} />
          <BucketList title="Market data by age since last write" buckets={report.marketData.byAge} />
        </div>
      ) : null}
      {report.marketData.multiTierExamples.length > 0 ? (
        <div className="space-y-1 text-xs">
          <h4 className="font-semibold">Partitions stored in more than one tier</h4>
          <ul className="space-y-0.5 text-muted-foreground" aria-label="Partitions stored in more than one tier">
            {report.marketData.multiTierExamples.map((path) => <li key={path} className="font-mono">{path}</li>)}
          </ul>
        </div>
      ) : null}
      <ul className="list-disc space-y-0.5 pl-4 text-xs text-muted-foreground" aria-label="Storage use limitations">
        {report.limitations.map((line) => <li key={line}>{line}</li>)}
      </ul>
    </>
  );
}

function BucketList({ title, buckets }: { title: string; buckets: StorageUsageBucket[] }) {
  return (
    <div className="space-y-1">
      <h4 className="font-semibold">{title}</h4>
      <ul className="space-y-0.5 text-muted-foreground" aria-label={title}>
        {buckets.map((bucket) => (
          <li key={bucket.name} className="flex justify-between gap-2">
            <span>{bucket.name}</span>
            <span>{formatBytes(bucket.bytes)}</span>
          </li>
        ))}
      </ul>
    </div>
  );
}

function toFailure(reason: unknown): UsageState {
  if (reason instanceof ApiError && reason.status === 503) {
    return { kind: "failed", tone: "warning", message: "Storage lifecycle services are not registered on this host." };
  }
  if (reason instanceof ApiError && reason.status === 403) {
    return { kind: "failed", tone: "warning", message: "Measuring storage needs the View diagnostics or Manage storage permission." };
  }
  return { kind: "failed", tone: "danger", message: reason instanceof Error ? reason.message : "The measurement could not be completed." };
}
