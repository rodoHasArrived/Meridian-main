// Unsaved Strategy Builder work: whether the editor's changes are kept, how they stand against the
// host, and the other drafts this operator can go back to.
import { useMemo } from "react";
import { RefreshCw } from "lucide-react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import type { ConflictNotice, WorkspaceSyncStatus } from "@/lib/workspace-sync-engine";
import { describeDraftBase, MAX_STRATEGY_DRAFTS, type StrategyDraft } from "@/screens/strategy-builder-drafts.store";
import type { StrategyBuilderDraftsState } from "@/screens/strategy-builder-drafts.state";
import type { StrategyBuilderDefinitionSummary } from "@/types";

/** Where the drafts stand with the host, in one sentence. */
export function describeDraftSync(status: WorkspaceSyncStatus): string {
  const host = status.boundEnvironment && status.boundEnvironment !== "unclassified" ? `${status.boundEnvironment} host` : "host";
  switch (status.mode) {
    case "synced":
      if (status.refusedCount > 0) {
        return `Synced with your ${host}, except ${pluralizeCount(status.refusedCount, "draft")} it refused. Those are on this browser only.`;
      }
      return status.hiddenRemoteCount > 0
        ? `Drafts are synced with your ${host}. ${status.hiddenRemoteCount} more could not be kept on this browser.`
        : `Drafts are synced with your ${host}, so your other devices can open them.`;
    case "pending":
      return `Waiting to sync drafts with your ${host}.`;
    case "offline":
      return "The host did not accept a sync just now. Recent changes are on this browser only; Meridian keeps trying.";
    case "host-changed":
      return `This is a different installation (${status.currentHost?.environmentClassification ?? "unclassified"}) from the one your drafts sync with. No drafts were sent to it.`;
    case "other-operator":
      return "The host reports a different operator from the one these drafts sync for. No drafts were sent or received.";
    case "unsupported-host":
      return "This host uses a different sync version. Drafts stay on this browser.";
    case "signed-out":
      return "Your session has ended. Drafts stay on this browser until you sign in again.";
    case "storage-full":
      return "This browser has no room to finish a sync, so some drafts may differ from your other devices. Discard drafts you no longer need.";
    case "unavailable":
      return "This host does not sync drafts. They stay on this browser.";
  }
}

function describeDraftConflict(notice: ConflictNotice): string {
  switch (notice.kind) {
    case "edited-elsewhere":
      return notice.copyId
        ? `"${notice.name}" was also edited on another device. Both versions are kept; this browser's is the conflict copy.`
        : `"${notice.name}" was also edited on another device, and this browser had no room for a second copy.`;
    case "deleted-elsewhere":
      return notice.copyId
        ? `"${notice.name}" was saved or discarded on another device. Your edits are kept as a conflict copy.`
        : `"${notice.name}" was saved or discarded on another device.`;
    case "edited-elsewhere-after-local-delete":
      return `"${notice.name}" was edited on another device after you finished with it here, so it was kept.`;
    case "rejected":
      return `The host refused the draft "${notice.name}", because it is too large, too many drafts are kept there, or it contains characters the host does not accept. It stays on this browser.`;
  }
}

function describeKept(drafts: StrategyBuilderDraftsState): { text: string; warning: boolean } | null {
  switch (drafts.keepStatus) {
    case "kept":
      return drafts.activeDraft
        ? { text: `Your changes are kept on this browser (${formatTimestamp(drafts.activeDraft.updatedAt)}).`, warning: false }
        : null;
    case "full":
      return { text: `Your changes are not being kept: all ${MAX_STRATEGY_DRAFTS} draft slots are in use. Discard a draft below, or save this definition.`, warning: true };
    case "unavailable":
      return { text: "Your changes are not being kept: this browser refused to store them. Save the definition or download it as JSON before you leave.", warning: true };
    case "idle":
      return null;
  }
}

export function StrategyBuilderDraftsPanel({ drafts, saved, busy = false }: {
  drafts: StrategyBuilderDraftsState;
  saved: StrategyBuilderDefinitionSummary[] | null;
  busy?: boolean;
}) {
  const { discard, otherDrafts, resume, syncStatus } = drafts;
  const columns = useMemo<DenseDataTableColumn<StrategyDraft>[]>(() => [
    {
      id: "name", label: "Draft", rowHeader: true, sortValue: (row) => row.name,
      render: (row) => (
        <span className="flex flex-wrap items-center gap-2">
          <span className="font-medium text-foreground">{row.name}</span>
          {row.fromOtherDevice ? <Badge variant="outline">Other device</Badge> : null}
        </span>
      )
    },
    { id: "base", label: "Started from", render: (row) => describeDraftBase(row, saved) },
    { id: "updated", label: "Last change", sortValue: (row) => row.updatedAt, render: (row) => formatTimestamp(row.updatedAt) },
    {
      id: "actions", label: "", srLabel: "Actions", align: "right",
      render: (row) => (
        <span className="inline-flex items-center gap-1">
          <Button type="button" size="sm" variant="outline" aria-label={`Resume draft ${row.name}`}
            disabled={busy} disabledReason={busy ? "Wait for the current request to finish." : null} onClick={() => resume(row)}>Resume</Button>
          <Button type="button" size="sm" variant="ghost" aria-label={`Discard draft ${row.name}`} onClick={() => discard(row)}>Discard</Button>
        </span>
      )
    }
  ], [busy, discard, resume, saved]);

  if (!drafts.enabled) return null;
  const kept = describeKept(drafts);
  const showSync = syncStatus !== null && (kept !== null || otherDrafts.length > 0);
  const conflicts = syncStatus?.conflicts ?? [];
  if (!kept && !drafts.replacedElsewhere && otherDrafts.length === 0 && conflicts.length === 0) return null;
  const rebindable = syncStatus?.currentHost && syncStatus.mode === "host-changed";

  return (
    <section aria-label="Unsaved drafts" className="min-w-0 space-y-2 text-sm" data-testid="strategy-builder-drafts">
      <div aria-live="polite" className="space-y-1">
        {kept ? <p className={kept.warning ? "text-warning" : "text-muted-foreground"}>{kept.text}</p> : null}
        {drafts.activeDraft?.base ? <p className="text-muted-foreground">{describeDraftBase(drafts.activeDraft, saved)}</p> : null}
        {drafts.replacedElsewhere ? (
          <p className="text-warning">
            This draft was changed, saved or discarded on another device or in another tab. The editor still shows your version; your next change is kept as a separate draft.
          </p>
        ) : null}
        {showSync ? (
          <p className="flex flex-wrap items-center gap-x-2 text-muted-foreground">
            <span>{describeDraftSync(syncStatus)}</span>
            {syncStatus.mode === "offline" ? (
              <Button type="button" size="sm" variant="ghost" disabled={drafts.syncing} disabledReason={drafts.syncing ? "Trying the host now." : null}
                onClick={() => void drafts.sync()}>
                <RefreshCw className="h-3.5 w-3.5" aria-hidden="true" />
                <span className="ml-1.5">Try again</span>
              </Button>
            ) : null}
            {rebindable ? (
              <Button type="button" size="sm" variant="ghost" onClick={drafts.useThisHost}>Sync my drafts with this host</Button>
            ) : null}
          </p>
        ) : null}
      </div>
      {conflicts.length > 0 ? (
        <div role="status" className="space-y-1">
          {conflicts.map((notice) => (
            <p key={`${notice.itemId}-${notice.kind}`} className="text-foreground">{describeDraftConflict(notice)}</p>
          ))}
          <Button type="button" size="sm" variant="ghost" onClick={drafts.dismissConflicts}>Dismiss</Button>
        </div>
      ) : null}
      {otherDrafts.length > 0 ? (
        <DenseDataTable ariaLabel="Drafts not open in the editor" columns={columns} rows={otherDrafts} getRowId={(row) => row.id}
          emptyText="No other drafts." defaultSort={{ columnId: "updated", direction: "desc" }} />
      ) : null}
    </section>
  );
}
