/**
 * Archive integrity section of the market-data retention safety panel.
 *
 * Tier migration records the verified content hash of each partition it archives. This section
 * asks the host to re-hash the archived copies and shows which still match, which changed or went
 * missing, and which migrations failed. The check is read-only. A verified archive whose original is
 * gone offers a separate retrieval preview and an authorized copy back (never an overwrite or move).
 */

import { useCallback, useEffect, useMemo, useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { ApiError } from "@/lib/api-errors";
import { formatTimestamp as formatDisplayTimestamp } from "@/lib/format";
import { getMarketDataArchiveIntegrity } from "@/lib/api/market-data-lifecycle.api";
import { ArchiveRetrievalControl } from "@/screens/data-operations-archive-retrieval";
import { canOfferArchiveRetrieval } from "@/screens/data-operations-archive-retrieval.view-model";
import {
  archiveIntegrityStatusLabel,
  archiveIntegrityStatusTone,
  describeArchivedScope,
  orderArchiveIntegrityItems,
  summarizeArchiveIntegrity
} from "@/screens/data-operations-archive-integrity.view-model";
import type { MarketDataArchiveIntegrityReport } from "@/types/market-data-lifecycle.types";

type ReportState =
  | { kind: "loading" }
  | { kind: "ready"; value: MarketDataArchiveIntegrityReport }
  | { kind: "unavailable"; message: string }
  | { kind: "failed"; message: string };

export function ArchiveIntegritySection() {
  const [state, setState] = useState<ReportState>({ kind: "loading" });
  const [checking, setChecking] = useState(false);

  const check = useCallback(async () => {
    setChecking(true);
    try {
      setState({ kind: "ready", value: await getMarketDataArchiveIntegrity() });
    } catch (reason) {
      setState(toFailure(reason));
    } finally {
      setChecking(false);
    }
  }, []);

  useEffect(() => { void check(); }, [check]);

  const items = useMemo(() => (state.kind === "ready" ? orderArchiveIntegrityItems(state.value.items) : []), [state]);
  const summary = state.kind === "ready" ? summarizeArchiveIntegrity(state.value) : null;

  return (
    <section aria-labelledby="archive-integrity-title" className="space-y-3">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div>
          <h3 id="archive-integrity-title" className="text-sm font-semibold">Archived market data</h3>
          <p className="text-xs text-muted-foreground">
            When tier migration archives a partition it records a hash of the data it verified. Checking re-reads each
            archived copy and compares. A match shows the archive holds what was archived; it does not show the original
            observations were correct. Checking moves, deletes and repairs nothing; a verified archive whose original is
            gone can be copied back after a preview, and the archive is kept.
          </p>
        </div>
        <Button type="button" size="sm" variant="outline" disabled={checking} onClick={() => void check()}>
          {checking ? "Checking…" : "Check again"}
        </Button>
      </div>

      {state.kind === "loading" ? <p className="text-xs text-muted-foreground" role="status">Checking archived copies…</p> : null}
      {state.kind === "unavailable" ? <StatusBanner tone="warning" title="Archive checks are not available on this host" detail={state.message} /> : null}
      {state.kind === "failed" ? <StatusBanner tone="danger" title="Archived copies could not be checked" detail={state.message} /> : null}

      {state.kind === "ready" && summary ? (
        <>
          <StatusBanner tone={summary.tone === "default" ? "info" : summary.tone} title={summary.headline} detail={summary.detail} />
          {items.length > 0 ? (
            <ul className="space-y-2" aria-label="Archived partitions">
              {items.map((item) => (
                <li key={item.logicalPath} className="rounded-[2px] border border-border p-3 text-xs">
                  <div className="flex flex-wrap items-center gap-2">
                    <Badge variant={archiveIntegrityStatusTone(item.status)}>{archiveIntegrityStatusLabel(item.status)}</Badge>
                    <span className="font-medium" title={`Logical partition ${item.logicalPath} · receipt ${item.receiptId}`}>
                      {describeArchivedScope(item)}
                    </span>
                  </div>
                  <div className="mt-1 text-muted-foreground">
                    Archived {formatTimestamp(item.archivedAtUtc)}
                    {item.sourceStillPresent ? " · original still in place" : ""}
                  </div>
                  <div
                    className="text-muted-foreground"
                    title={[item.expectedSha256 ? `archived sha256 ${item.expectedSha256}` : null, item.actualSha256 ? `current sha256 ${item.actualSha256}` : null]
                      .filter(Boolean).join(" · ") || undefined}
                  >
                    {item.explanation}
                  </div>
                  {canOfferArchiveRetrieval(item) ? (
                    <ArchiveRetrievalControl logicalPath={item.logicalPath} />
                  ) : null}
                </li>
              ))}
            </ul>
          ) : null}
          {state.value.failedTransitions.length > 0 ? (
            <div className="space-y-1">
              <h4 className="text-xs font-semibold">Migrations that did not complete</h4>
              <ul className="space-y-1" aria-label="Failed tier migrations">
                {state.value.failedTransitions.map((failed) => (
                  <li key={`${failed.logicalPath}:${failed.recordedAtUtc}`} className="text-xs text-muted-foreground" title={failed.detail ?? undefined}>
                    <span className="font-mono">{failed.logicalPath}</span> to the {failed.targetTier} tier · {formatTimestamp(failed.recordedAtUtc)} ·{" "}
                    {failed.sourceRetained ? "original kept" : "original not found when the failure was recorded"}
                  </li>
                ))}
              </ul>
            </div>
          ) : null}
          <ul className="list-disc space-y-0.5 pl-4 text-xs text-muted-foreground" aria-label="Archive check limitations">
            {state.value.limitations.map((line) => <li key={line}>{line}</li>)}
          </ul>
        </>
      ) : null}
    </section>
  );
}

function toFailure(reason: unknown): ReportState {
  if (reason instanceof ApiError && reason.status === 503) {
    return { kind: "unavailable", message: "Market-data lifecycle services are not registered on this host." };
  }
  if (reason instanceof ApiError && reason.status === 403) {
    return { kind: "failed", message: "Checking archived copies needs the View diagnostics or Manage storage permission." };
  }
  if (reason instanceof ApiError && reason.status === 409) {
    return { kind: "failed", message: "The tier migration receipt log cannot be read, so no archive can be shown as verified." };
  }
  return { kind: "failed", message: reason instanceof Error ? reason.message : "The check could not be completed." };
}

function formatTimestamp(value: string): string {
  return formatDisplayTimestamp(new Date(value));
}
