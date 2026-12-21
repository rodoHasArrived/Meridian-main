import { usePersonalDesk } from "./personal-workstation";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import { Check, CloudOff, LayoutGrid, Plus, RefreshCw, Trash2, Users } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Popover } from "@/components/ui/popover";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle
} from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { useToast } from "@/components/ui/toast";
import { COMPANION_PANES } from "@/lib/companion-pane/pane-window";
import { readOpenCompanionPaneIds } from "@/lib/companion-pane/open-registry";
import { DEFAULT_DENSITY, readEffectiveDensity, type Density } from "@/lib/density";
import {
  MAX_LAYOUT_DESCRIPTION_LENGTH,
  MAX_LAYOUT_NAME_LENGTH,
  buildLayoutRestorePlan,
  captureLayoutState,
  createUserLayout,
  generateLayoutId,
  listTeamLayouts,
  readUserLayouts,
  removeUserLayout,
  upsertUserLayout,
  type LayoutRestorePlan,
  type SavedLayout
} from "@/lib/saved-layouts";
import {
  describeSyncStatus,
  dismissConflictNotices,
  rebindToHost,
  syncSavedLayouts,
  type ConflictNotice,
  type WorkspaceSyncRemote,
  type WorkspaceSyncStatus
} from "@/lib/workspace-sync";
import { getHostIdentity, getPersonalWorkspace, savePersonalWorkspaceItem } from "@/lib/api/operator-workstation.api";
import type { AppShellOperatingScopeInput } from "@/app-shell.operating-scope";

/** Saved layouts sync with the signed-in operator's host through the personal workspace API. */
export const apiWorkspaceSyncRemote: WorkspaceSyncRemote = {
  getHostIdentity: () => getHostIdentity(),
  list: (since) => getPersonalWorkspace(since),
  put: (itemId, change) => savePersonalWorkspaceItem(itemId, change)
};

export interface LayoutSwitcherProps {
  showLabel?: boolean;
  /** Current route (pathname + search) to snapshot when saving a layout. */
  route: string;
  operatingScope: AppShellOperatingScopeInput;
  onRestore: (plan: LayoutRestorePlan) => void;
  /** Test seams. */
  storage?: Storage | null;
  readDensity?: () => Density;
  readPanes?: () => string[];
  generateId?: () => string;
  /** Host sync for saved layouts; null keeps layouts on this browser only. */
  syncRemote?: WorkspaceSyncRemote | null;
}

/**
 * Header workspace switcher. Lists the operator's saved layouts alongside
 * read-only shared team presets, and captures the current arrangement — route,
 * operating scope, density, and popped-out companion panes — as a new named
 * layout. Restoring hands a plan back to the shell, which replays it.
 */
export function LayoutSwitcher({
  showLabel = false,
  route,
  operatingScope,
  onRestore,
  storage,
  readDensity = () => readEffectiveDensity(storage),
  readPanes = () => readOpenCompanionPaneIds(storage),
  generateId = generateLayoutId,
  syncRemote = apiWorkspaceSyncRemote
}: LayoutSwitcherProps) {
  const desk = usePersonalDesk();
  const toast = useToast();
  const anchorRef = useRef<HTMLButtonElement>(null);
  const menuRef = useRef<HTMLDivElement>(null);
  const saveTriggerRef = useRef<HTMLButtonElement>(null);
  const returnToSaveTrigger = useRef(false);
  const menuId = useId();
  const [open, setOpen] = useState(false);
  const [saveOpen, setSaveOpen] = useState(false);
  const [name, setName] = useState("");
  const [description, setDescription] = useState("");
  const [userLayouts, setUserLayouts] = useState<SavedLayout[]>(() => readUserLayouts(storage));
  const teamLayouts = useMemo(() => listTeamLayouts(), []);
  const [syncStatus, setSyncStatus] = useState<WorkspaceSyncStatus | null>(null);
  const [syncing, setSyncing] = useState(false);
  const syncInFlight = useRef(false);
  const syncRequestedAgain = useRef(false);

  // Local first: layouts are already saved on this browser; syncing only exchanges them with the
  // host. A failed or refused sync never removes a local layout.
  const runSync = async () => {
    if (!syncRemote) {
      return;
    }
    if (syncInFlight.current) {
      // A save or delete during a pass: run once more afterwards so it is sent promptly.
      syncRequestedAgain.current = true;
      return;
    }
    syncInFlight.current = true;
    setSyncing(true);
    try {
      do {
        syncRequestedAgain.current = false;
        const status = await syncSavedLayouts({ remote: syncRemote, storage: storage ?? undefined });
        setSyncStatus(status);
        setUserLayouts(readUserLayouts(storage));
      } while (syncRequestedAgain.current);
    } finally {
      syncInFlight.current = false;
      setSyncing(false);
    }
  };

  useEffect(() => {
    if (open) {
      void runSync();
    }
    // runSync reads the latest props each call; re-running on its identity would loop.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open]);

  useEffect(() => {
    if (!open) {
      return;
    }
    const target = returnToSaveTrigger.current
      ? saveTriggerRef.current
      : menuRef.current?.querySelector<HTMLElement>('[role="menuitem"]');
    returnToSaveTrigger.current = false;
    target?.focus();
  }, [open]);

  const closeMenu = () => {
    setOpen(false);
    anchorRef.current?.focus();
  };

  const closeSaveDialog = () => {
    returnToSaveTrigger.current = true;
    setSaveOpen(false);
    setOpen(true);
  };

  const handleRestore = (layout: SavedLayout) => {
    closeMenu();
    onRestore(buildLayoutRestorePlan(layout));
    toast.success(`Restored ${layout.name}.`, describeLayoutState(layout));
  };

  const handleDelete = (layout: SavedLayout) => {
    setUserLayouts(removeUserLayout(layout.id, storage));
    toast.info(`Removed ${layout.name}.`);
    void runSync();
  };

  const handleSave = () => {
    const trimmed = name.trim();
    if (!trimmed) {
      return;
    }
    const layout = createUserLayout({
      id: generateId(),
      name: trimmed,
      description,
      state: captureLayoutState({
        route,
        operatingScope,
        density: readDensity(),
        arrangement: desk?.arrangement,
        panes: readPanes()
      })
    });
    if (!layout) {
      toast.danger("Layout could not be saved.", "The current route is invalid or the layout exceeds the saved-view size limit. Shorten the view settings and try again.");
      return;
    }
    setUserLayouts(upsertUserLayout(layout, storage));
    toast.success(`Saved layout ${layout.name}.`, describeLayoutState(layout));
    void runSync();
    closeSaveDialog();
    setName("");
    setDescription("");
  };

  return (
    <>
      <Button
        ref={anchorRef}
        aria-label={showLabel ? "Saved layouts" : "Saved workspace layouts"}
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-controls={open ? menuId : undefined}
        onClick={() => setOpen((current) => !current)}
        size="sm"
        title="Saved workspace layouts"
        type="button"
        variant="ghost"
      >
        <LayoutGrid aria-hidden="true" className="size-4" />
        <span className={showLabel ? undefined : "hidden sm:inline"}>{showLabel ? "Saved layouts" : "Workspaces"}</span>
      </Button>

      <Popover
        ariaLabel="Saved workspace layouts"
        open={open}
        onClose={closeMenu}
        closeOnEsc={false}
        anchorEl={anchorRef.current}
        position="bottom"
        className="min-w-[260px]"
      >
        <div
          ref={menuRef}
          id={menuId}
          className="max-h-[70vh] overflow-y-auto"
          role="menu"
          aria-label="Saved workspace layouts"
          onKeyDown={(event) => {
            if (event.key === "Escape") {
              event.preventDefault();
              event.stopPropagation();
              closeMenu();
              return;
            }
            if (!["ArrowDown", "ArrowUp", "Home", "End"].includes(event.key)) {
              return;
            }
            const items = Array.from(menuRef.current?.querySelectorAll<HTMLElement>('button:not([disabled])') ?? []);
            if (!items.length) {
              return;
            }
            event.preventDefault();
            const current = items.indexOf(document.activeElement as HTMLElement);
            const next = event.key === "Home" ? 0
              : event.key === "End" ? items.length - 1
              : (current + (event.key === "ArrowDown" ? 1 : -1) + items.length) % items.length;
            items[next].focus();
          }}
        >
          <LayoutSection title="Your layouts" icon={<LayoutGrid aria-hidden="true" className="size-3.5" />}>
            {syncRemote && (syncStatus || syncing) ? (
              <LayoutSyncStatus
                status={syncStatus}
                syncing={syncing}
                onRetry={() => void runSync()}
                onUseThisHost={(host) => {
                  rebindToHost(host, storage ?? undefined);
                  void runSync();
                }}
                onDismissConflicts={() => {
                  dismissConflictNotices(storage ?? undefined);
                  setSyncStatus((current) => (current ? { ...current, conflicts: [] } : current));
                }}
              />
            ) : null}
            {userLayouts.length === 0 ? (
              <p className="px-2 py-2 text-xs text-muted-foreground">
                No saved layouts yet. Arrange your workspace, then save it below.
              </p>
            ) : (
              userLayouts.map((layout) => (
                <LayoutRow
                  key={layout.id}
                  layout={layout}
                  onRestore={() => handleRestore(layout)}
                  onDelete={() => handleDelete(layout)}
                />
              ))
            )}
          </LayoutSection>

          <LayoutSection
            title="Shared team presets"
            icon={<Users aria-hidden="true" className="size-3.5" />}
          >
            {teamLayouts.map((layout) => (
              <LayoutRow key={layout.id} layout={layout} onRestore={() => handleRestore(layout)} />
            ))}
          </LayoutSection>

          <div className="mt-1 border-t border-border pt-2">
            <button
              type="button"
              role="menuitem"
              ref={saveTriggerRef}
              className="flex w-full items-center gap-2 rounded-[2px] px-2 py-2 text-left text-sm font-medium text-foreground transition-colors hover:bg-secondary focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40"
              onClick={() => {
                setOpen(false);
                setSaveOpen(true);
              }}
            >
              <Plus aria-hidden="true" className="size-4" />
              Save current layout…
            </button>
          </div>
        </div>
      </Popover>

      <Dialog open={saveOpen} onOpenChange={(next) => { if (!next) closeSaveDialog(); }}>
        <DialogContent aria-labelledby="save-layout-title" aria-describedby="save-layout-help">
          <DialogHeader>
            <DialogTitle id="save-layout-title">Save this layout</DialogTitle>
            <DialogDescription id="save-layout-help">
              Saves the route, operating scope, display density, navigation order, inspector layout and open companion panes.
            </DialogDescription>
          </DialogHeader>
          <div className="space-y-3 pt-2">
            <div>
              <label className="text-sm font-medium text-foreground" htmlFor="save-layout-name">
                Layout name
              </label>
              <Input
                id="save-layout-name"
                maxLength={MAX_LAYOUT_NAME_LENGTH}
                onChange={(event) => setName(event.target.value)}
                placeholder="Month-End Close"
                value={name}
              />
            </div>
            <div>
              <label className="text-sm font-medium text-foreground" htmlFor="save-layout-description">
                Description (optional)
              </label>
              <Input
                id="save-layout-description"
                maxLength={MAX_LAYOUT_DESCRIPTION_LENGTH}
                onChange={(event) => setDescription(event.target.value)}
                placeholder="What this arrangement is for"
                value={description}
              />
            </div>
            <div className="flex justify-end gap-3 pt-2">
              <Button onClick={closeSaveDialog} size="sm" type="button" variant="outline">
                Cancel
              </Button>
              <Button disabled={!name.trim()} onClick={handleSave} size="sm" type="button">
                Save layout
              </Button>
            </div>
          </div>
        </DialogContent>
      </Dialog>
    </>
  );
}

function LayoutSyncStatus({
  status,
  syncing,
  onRetry,
  onUseThisHost,
  onDismissConflicts
}: {
  status: WorkspaceSyncStatus | null;
  syncing: boolean;
  onRetry: () => void;
  onUseThisHost: (host: NonNullable<WorkspaceSyncStatus["currentHost"]>) => void;
  onDismissConflicts: () => void;
}) {
  if (!status) {
    return (
      <p aria-live="polite" className="mx-2 mb-1 px-2 py-1.5 text-xs text-muted-foreground" data-testid="layout-sync-status">
        Syncing layouts with the host…
      </p>
    );
  }
  const degraded = status.mode !== "synced" && status.mode !== "pending";
  return (
    <div className="mx-2 mb-1 space-y-1 rounded-[2px] border border-border px-2 py-1.5 text-xs" data-testid="layout-sync-status">
      <p aria-live="polite" className={degraded ? "flex items-start gap-1.5 text-warning" : "flex items-start gap-1.5 text-muted-foreground"}>
        {degraded ? <CloudOff aria-hidden="true" className="mt-0.5 size-3 shrink-0" /> : null}
        <span>{syncing ? "Syncing layouts with the host…" : describeSyncStatus(status)}</span>
      </p>
      {(status.mode === "host-changed" || status.mode === "other-operator") && status.currentHost ? (
        <button
          className="text-left font-medium text-primary underline-offset-2 hover:underline"
          onClick={() => onUseThisHost(status.currentHost!)}
          type="button"
        >
          {status.mode === "other-operator"
            ? "Sync these layouts as the signed-in operator (nothing is deleted)"
            : "Use this host for my layouts (nothing is deleted on either host)"}
        </button>
      ) : null}
      {status.mode === "offline" ? (
        <button
          className="inline-flex items-center gap-1 font-medium text-primary underline-offset-2 hover:underline"
          disabled={syncing}
          onClick={onRetry}
          type="button"
        >
          <RefreshCw aria-hidden="true" className="size-3" />
          Try again
        </button>
      ) : null}
      {status.conflicts.length > 0 ? (
        <div className="space-y-0.5" role="status">
          {status.conflicts.slice(0, 3).map((notice) => (
            <p className="text-foreground" key={`${notice.itemId}-${notice.copyId ?? notice.kind}`}>
              {describeConflict(notice)}
            </p>
          ))}
          <button
            className="font-medium text-primary underline-offset-2 hover:underline"
            onClick={onDismissConflicts}
            type="button"
          >
            Dismiss
          </button>
        </div>
      ) : null}
    </div>
  );
}

function describeConflict(notice: ConflictNotice): string {
  switch (notice.kind) {
    case "edited-elsewhere":
      return notice.copyId
        ? `"${notice.name}" changed on another device. Both versions are kept; yours is the conflict copy.`
        : `"${notice.name}" changed on another device. The host's version is shown.`;
    case "deleted-elsewhere":
      return notice.copyId
        ? `"${notice.name}" was deleted on another device. Your edit is kept as a conflict copy.`
        : `"${notice.name}" was deleted on another device.`;
    case "edited-elsewhere-after-local-delete":
      return `"${notice.name}" was edited on another device after you deleted it here, so it was kept.`;
    case "rejected":
      return `"${notice.name}" could not be synced: the host refused it. It stays on this browser.`;
  }
}

function LayoutSection({
  title,
  icon,
  children
}: {
  title: string;
  icon: React.ReactNode;
  children: React.ReactNode;
}) {
  return (
    <div className="mb-1">
      <div className="flex items-center gap-1.5 px-2 py-1 text-xs font-semibold uppercase tracking-[0.08em] text-muted-foreground">
        {icon}
        {title}
      </div>
      {children}
    </div>
  );
}

function LayoutRow({
  layout,
  onRestore,
  onDelete
}: {
  layout: SavedLayout;
  onRestore: () => void;
  onDelete?: () => void;
}) {
  return (
    <div className="group flex items-center gap-1 rounded-[2px] hover:bg-secondary">
      <button
        type="button"
        role="menuitem"
        className="flex min-w-0 flex-1 flex-col gap-0.5 rounded-[2px] px-2 py-1.5 text-left focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40"
        onClick={onRestore}
        title={`Restore ${layout.name}`}
      >
        <span className="flex items-center gap-1.5 truncate text-sm font-medium text-foreground">
          <Check aria-hidden="true" className="size-3.5 shrink-0 opacity-0" />
          {layout.name}
        </span>
        {layout.description ? (
          <span className="truncate pl-5 text-xs text-muted-foreground">{layout.description}</span>
        ) : null}
      </button>
      {onDelete ? (
        <button
          type="button"
          className="mr-1 shrink-0 rounded-[2px] p-1 text-muted-foreground opacity-0 transition-opacity hover:text-danger focus-visible:opacity-100 focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40 group-hover:opacity-100"
          onClick={onDelete}
          aria-label={`Delete layout ${layout.name}`}
          title={`Delete ${layout.name}`}
        >
          <Trash2 aria-hidden="true" className="size-3.5" />
        </button>
      ) : null}
    </div>
  );
}

function describeLayoutState(layout: SavedLayout): string {
  const paneCount = layout.state.panes.length;
  const paneLabel = paneCount === 0
    ? "no popped-out panes"
    : layout.state.panes.map((id) => COMPANION_PANES[id]?.title ?? id).join(", ");
  const density = layout.state.density === DEFAULT_DENSITY ? "default density" : `${layout.state.density} density`;
  return `${density} · ${paneLabel}`;
}
