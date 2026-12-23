// What the page shows when no workspace is open: templates, saved workspaces, and the check that
// runs before a saved workspace's panels load.
import { useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeSyncStatus } from "@/lib/workspace-sync";
import { PANEL_WORKSPACE_CATALOG, findCapability } from "./catalog";
import { bindPanelWorkspacesToHost, dismissPanelWorkspaceConflicts } from "./library";
import type { PanelWorkspaceController, RestoreReview } from "./use-panel-workspace";

export function WorkspaceHome({ controller, onOpen, onCreate }: {
  controller: PanelWorkspaceController;
  onOpen(id: string): void;
  onCreate(templateId: string | null): void;
}) {
  const [confirming, setConfirming] = useState<string | null>(null);
  const { saved, draftIds, phase } = controller;
  const unsaved = [...draftIds].filter((id) => !saved.some((entry) => entry.id === id));
  return (
    <div className="space-y-6">
      {phase.kind === "refused" ? <StatusBanner tone="warning" role="alert" title={`${phase.name} was not opened`} detail={phase.message} /> : null}
      <section aria-labelledby="workspace-templates" className="space-y-2">
        <h3 id="workspace-templates" className="text-sm font-semibold text-foreground">Start from a template</h3>
        <ul className="grid gap-3 sm:grid-cols-2 xl:grid-cols-3">
          {PANEL_WORKSPACE_CATALOG.templates.map((template) => (
            <li key={template.id} className="flex flex-col justify-between gap-3 border border-border p-3">
              <div>
                <p className="font-semibold text-foreground">{template.name}</p>
                <p className="text-sm text-muted-foreground">{template.description}</p>
                <p className="mt-1 text-xs text-muted-foreground">{template.panels.map((panel) => findCapability(panel.type)?.title ?? panel.type).join(", ")}</p>
              </div>
              <Button type="button" size="sm" variant="outline" className="self-start" aria-label={`Start ${template.name}`} onClick={() => onCreate(template.id)}>Start</Button>
            </li>
          ))}
          <li className="flex flex-col justify-between gap-3 border border-dashed border-border p-3">
            <div>
              <p className="font-semibold text-foreground">Empty workspace</p>
              <p className="text-sm text-muted-foreground">Add the panels you need one at a time.</p>
            </div>
            <Button type="button" size="sm" variant="outline" className="self-start" aria-label="Start an empty workspace" onClick={() => onCreate(null)}>Start</Button>
          </li>
        </ul>
      </section>

      <section aria-labelledby="saved-workspaces" className="space-y-2">
        <h3 id="saved-workspaces" className="text-sm font-semibold text-foreground">Saved workspaces</h3>
        <SyncNotice controller={controller} />
        {saved.length === 0 && unsaved.length === 0 ? <p className="text-sm text-muted-foreground">Nothing saved yet.</p> : (
          <ul className="divide-y divide-border border-y border-border">
            {unsaved.map((id) => (
              <li key={id} className="flex flex-wrap items-center gap-2 py-2">
                <span className="min-w-0 flex-1 text-sm">Unsaved workspace <Badge variant="warning">Not saved</Badge></span>
                <Button type="button" size="sm" variant="outline" onClick={() => onOpen(id)}>Continue</Button>
                <Button type="button" size="sm" variant="ghost" onClick={() => controller.remove(id)}>Discard</Button>
              </li>
            ))}
            {saved.map((entry) => (
              <li key={entry.id} className="flex flex-wrap items-center gap-2 py-2">
                <span className="min-w-0 flex-1 truncate text-sm font-medium text-foreground">
                  {entry.name} {draftIds.has(entry.id) ? <Badge variant="warning">Unsaved changes</Badge> : null}
                </span>
                {confirming === entry.id ? (
                  <>
                    <span className="text-sm text-foreground">Delete on every device?</span>
                    <Button type="button" size="sm" variant="destructive" autoFocus onClick={() => { setConfirming(null); controller.remove(entry.id); }}>Delete</Button>
                    <Button type="button" size="sm" variant="outline" onClick={() => setConfirming(null)}>Keep</Button>
                  </>
                ) : (
                  <>
                    <Button type="button" size="sm" variant="outline" aria-label={`Open ${entry.name}`} onClick={() => onOpen(entry.id)}>Open</Button>
                    <Button type="button" size="sm" variant="ghost" aria-label={`Delete ${entry.name}`} onClick={() => setConfirming(entry.id)}>Delete</Button>
                  </>
                )}
              </li>
            ))}
          </ul>
        )}
      </section>
    </div>
  );
}

function SyncNotice({ controller }: { controller: PanelWorkspaceController }) {
  const { syncStatus: status, syncing } = controller;
  if (!status) return <p className="text-xs text-muted-foreground">Saved on this browser.</p>;
  return (
    <div className="space-y-2">
      <div className="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
        <span role="status">{syncing ? "Syncing." : describeSyncStatus(status, "workspaces")}</span>
        {(status.mode === "host-changed" || status.mode === "other-operator") && status.currentHost ? (
          <Button type="button" size="sm" variant="outline" onClick={() => { bindPanelWorkspacesToHost(status.currentHost!); void controller.sync(); }}>
            {status.mode === "other-operator" ? "Sync these workspaces as the signed-in user" : "Use this host for workspaces"}
          </Button>
        ) : status.mode === "offline" || status.mode === "storage-full" ? (
          <Button type="button" size="sm" variant="ghost" disabled={syncing} onClick={() => { void controller.sync(); }}>Try again</Button>
        ) : null}
      </div>
      {status.conflicts.length > 0 ? (
        <div className="space-y-1">
          <StatusBanner tone="warning" title="Some workspaces changed in two places" detail={status.conflicts.map((notice) => describeConflict(notice.kind, notice.name)).join(" ")} />
          <Button type="button" size="sm" variant="ghost" onClick={() => { dismissPanelWorkspaceConflicts(); void controller.sync(); }}>Dismiss</Button>
        </div>
      ) : null}
    </div>
  );
}

function describeConflict(kind: string, name: string): string {
  switch (kind) {
    case "edited-elsewhere": return `${name} also changed on another device. Your version is kept as a conflict copy.`;
    case "deleted-elsewhere": return `${name} was deleted on another device. Your version is kept as a conflict copy.`;
    case "edited-elsewhere-after-local-delete": return `${name} changed on another device after you deleted it here, so it was kept.`;
    default: return `The host did not accept ${name}. It is still saved on this browser.`;
  }
}

/** Shown before any panel loads, so nothing is read for a scope the user has not confirmed. */
export function RestoreReviewView({ review, onAccept, onCancel }: {
  review: RestoreReview;
  onAccept(choice: "as-saved" | "without-account"): void;
  onCancel(): void;
}) {
  const { document, issues, otherAccounts } = review;
  return (
    <section aria-labelledby="restore-review" className="max-w-3xl space-y-4">
      <h3 id="restore-review" className="text-base font-semibold text-foreground">Check {document.name} before opening</h3>
      {otherAccounts.length > 0 ? (
        <StatusBanner tone="warning" title="This workspace uses a different account"
          detail={`It was saved with ${otherAccounts.join(", ")}. The workstation has another account selected. Opening it does not change the workstation's account.`} />
      ) : null}
      {issues.length > 0 ? (
        <div className="space-y-1">
          <p className="text-sm font-medium text-foreground">Part of the saved workspace changed while it was being read:</p>
          <ul className="list-disc space-y-1 pl-5 text-sm text-foreground">
            {groupMessages(issues.map((issue) => issue.message)).map(([message, count]) => <li key={message}>{message}{count > 1 ? ` (${count} times)` : ""}</li>)}
          </ul>
          <p className="text-sm text-muted-foreground">The saved copy stays as it is until you save.</p>
        </div>
      ) : null}
      <div className="flex flex-wrap gap-2">
        <Button type="button" autoFocus onClick={() => onAccept("as-saved")}>{otherAccounts.length > 0 ? "Open with the saved account" : "Open"}</Button>
        {otherAccounts.length > 0 ? <Button type="button" variant="outline" onClick={() => onAccept("without-account")}>Open and choose an account</Button> : null}
        <Button type="button" variant="ghost" onClick={onCancel}>Cancel</Button>
      </div>
    </section>
  );
}

function groupMessages(messages: string[]): [string, number][] {
  const counts = new Map<string, number>();
  for (const message of messages) counts.set(message, (counts.get(message) ?? 0) + 1);
  return [...counts];
}
