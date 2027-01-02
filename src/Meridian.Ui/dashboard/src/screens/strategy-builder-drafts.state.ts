// Keeps the Strategy Builder's unsaved work: stores it on this browser as it changes, brings it
// back after a reload or an outage, and exchanges it with the operator's other devices.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { requestConfirmation } from "@/lib/request-confirmation";
import { getSignedInOperator } from "@/lib/api/auth.api";
import { strategyDraftOwner, strategyDraftsKey, useStrategyDraftOwner } from "@/lib/strategy-draft-storage";
import {
  browserLocalStorage,
  dismissCollectionConflicts,
  rebindCollection,
  syncCollection,
  type WorkspaceSyncStatus
} from "@/lib/workspace-sync-engine";
import { apiWorkspaceSyncRemote } from "@/lib/workspace-sync-remote";
import type { StrategyBuilderState } from "@/screens/strategy-builder-screen.state";
import {
  discardStrategyDraft,
  findEditedDraft,
  keepStrategyDraft,
  readStrategyDrafts,
  strategyDraftCollection,
  strategyDraftSyncKey,
  type DraftHandle,
  type StrategyDraft
} from "@/screens/strategy-builder-drafts.store";

export const DRAFT_KEEP_DEBOUNCE_MS = 300;
export const DRAFT_SYNC_QUIET_MS = 5_000;
export const DRAFT_SYNC_RETRY_MS = 30_000;

/** Whether the editor's unsaved content is stored on this browser right now. */
export type DraftKeepStatus = "idle" | "kept" | "full" | "unavailable";

/** The tab's own draft, so a reload or a remount after an outage reopens exactly what was open. */
function activeDraftKey(owner: string): string {
  return `meridian.workstation.strategy-draft.active.v1:${owner}`;
}

function readActive(owner: string): DraftHandle | null {
  try {
    const parsed = JSON.parse(window.sessionStorage.getItem(activeDraftKey(owner)) ?? "null") as Partial<DraftHandle> | null;
    return typeof parsed?.id === "string" && typeof parsed.editToken === "string" ? { id: parsed.id, editToken: parsed.editToken } : null;
  } catch {
    return null;
  }
}

function writeActive(owner: string, handle: DraftHandle | null): void {
  try {
    if (handle) window.sessionStorage.setItem(activeDraftKey(owner), JSON.stringify(handle));
    else window.sessionStorage.removeItem(activeDraftKey(owner));
  } catch {
    // Without it the draft is still listed; it is only not reopened by itself.
  }
}

/**
 * @param exchange False while the host is unreachable by design (offline editing): drafts are kept
 * on this browser and exchanged the next time the builder opens with the host.
 */
export function useStrategyBuilderDrafts(builder: StrategyBuilderState, { exchange = true }: { exchange?: boolean } = {}) {
  const owner = useStrategyDraftOwner();
  const { definition, dirty, identity, resumeDraft } = builder;
  const [drafts, setDrafts] = useState<StrategyDraft[]>(() => (owner ? readStrategyDrafts(owner, browserLocalStorage()) : []));
  const [active, setActiveState] = useState<DraftHandle | null>(null);
  const [keepStatus, setKeepStatus] = useState<DraftKeepStatus>("idle");
  const [replacedElsewhere, setReplacedElsewhere] = useState(false);
  const [syncStatus, setSyncStatus] = useState<WorkspaceSyncStatus | null>(null);
  const [syncing, setSyncing] = useState(false);

  const activeRef = useRef<DraftHandle | null>(null);
  const editor = useRef({ definition, dirty, identity });
  editor.current = { definition, dirty, identity };
  /** The editor holds changes that are not in browser storage yet. */
  const unkept = useRef(false);
  const mounted = useRef(true);
  const syncInFlight = useRef(false);
  const syncAgain = useRef(false);

  const setActive = useCallback((handle: DraftHandle | null) => {
    activeRef.current = handle;
    setActiveState(handle);
    if (owner) writeActive(owner, handle);
  }, [owner]);

  const refresh = useCallback(() => {
    if (owner) setDrafts(readStrategyDrafts(owner, browserLocalStorage()));
  }, [owner]);

  /** Stores the editor's content now. Synchronous, so it also works while the page is being closed. */
  const keepNow = useCallback(() => {
    if (!owner || !unkept.current || !editor.current.dirty) return;
    const result = keepStrategyDraft(owner, browserLocalStorage(), {
      handle: activeRef.current,
      definition: editor.current.definition,
      base: editor.current.identity,
      now: new Date()
    });
    setKeepStatus(result.status);
    if (result.status === "kept") {
      unkept.current = false;
      setReplacedElsewhere(false);
      setActive({ id: result.draft.id, editToken: result.draft.editToken });
      refresh();
    }
  }, [owner, refresh, setActive]);

  /** Re-reads the drafts and checks that the one in the editor is still the version it wrote. */
  const followActive = useCallback(() => {
    const handle = activeRef.current;
    if (owner && handle) {
      const own = findEditedDraft(readStrategyDrafts(owner, browserLocalStorage()), handle);
      if (!own) {
        setActive(null);
        setReplacedElsewhere(true);
      } else if (own.id !== handle.id) {
        setActive({ id: own.id, editToken: own.editToken });
      }
    }
    refresh();
  }, [owner, refresh, setActive]);

  // --- Exchange with the host ---

  const sync = useCallback(async () => {
    if (!owner || !exchange) return;
    if (syncInFlight.current) {
      syncAgain.current = true;
      return;
    }
    syncInFlight.current = true;
    setSyncing(true);
    const storage = browserLocalStorage();
    try {
      do {
        syncAgain.current = false;
        const status = await syncCollection(strategyDraftCollection(owner, storage), {
          remote: apiWorkspaceSyncRemote,
          storage,
          confirmOperator: async () => {
            const caller = await getSignedInOperator();
            return strategyDraftOwner(caller?.username, caller?.companyId) === owner;
          }
        });
        if (!mounted.current) return;
        setSyncStatus(status);
        // Another device may have replaced or removed the draft this editor shows. The editor keeps
        // its content; the next change starts a new draft instead of overwriting the other version.
        followActive();
      } while (syncAgain.current);
    } finally {
      syncInFlight.current = false;
      if (mounted.current) setSyncing(false);
    }
  }, [exchange, followActive, owner]);

  useEffect(() => {
    const otherTabWrote = (event: StorageEvent) => {
      if (owner && event.key === strategyDraftsKey(owner)) followActive();
    };
    window.addEventListener("storage", otherTabWrote);
    return () => window.removeEventListener("storage", otherTabWrote);
  }, [followActive, owner]);

  const unfinished = syncStatus?.mode === "offline" || syncStatus?.mode === "storage-full" || syncStatus?.mode === "pending";
  useEffect(() => {
    if (!unfinished) return undefined;
    const timer = window.setInterval(() => { void sync(); }, DRAFT_SYNC_RETRY_MS);
    return () => window.clearInterval(timer);
  }, [sync, unfinished]);

  // --- Follow the editor ---

  const wasDirty = useRef(false);
  useEffect(() => {
    if (!owner) return undefined;
    if (dirty) {
      wasDirty.current = true;
      unkept.current = true;
      const keep = window.setTimeout(keepNow, DRAFT_KEEP_DEBOUNCE_MS);
      const exchangeLater = window.setTimeout(() => { void sync(); }, DRAFT_SYNC_QUIET_MS);
      return () => {
        window.clearTimeout(keep);
        window.clearTimeout(exchangeLater);
      };
    }
    unkept.current = false;
    if (!wasDirty.current) return undefined;
    // Saved, or replaced after the operator confirmed discarding the changes: the draft is done.
    wasDirty.current = false;
    setKeepStatus("idle");
    setReplacedElsewhere(false);
    if (activeRef.current) {
      discardStrategyDraft(owner, browserLocalStorage(), activeRef.current);
      setActive(null);
      refresh();
      void sync();
    }
    return undefined;
  }, [definition, dirty, identity, keepNow, owner, refresh, setActive, sync]);

  useEffect(() => {
    const keepIfHidden = () => { if (document.visibilityState === "hidden") keepNow(); };
    window.addEventListener("pagehide", keepNow);
    document.addEventListener("visibilitychange", keepIfHidden);
    return () => {
      window.removeEventListener("pagehide", keepNow);
      document.removeEventListener("visibilitychange", keepIfHidden);
      // The shell also unmounts this screen when it cannot confirm the operator (host outage).
      keepNow();
    };
  }, [keepNow]);

  // --- Bring work back ---

  const open = useCallback((draft: StrategyDraft, restored: boolean) => {
    unkept.current = false;
    setReplacedElsewhere(false);
    setKeepStatus("kept");
    setActive({ id: draft.id, editToken: draft.editToken });
    resumeDraft(draft, restored);
  }, [resumeDraft, setActive]);

  useEffect(() => {
    mounted.current = true;
    if (owner && !editor.current.dirty) {
      const mine = findEditedDraft(readStrategyDrafts(owner, browserLocalStorage()), readActive(owner));
      const base = editor.current.identity;
      if (mine && (!base || (mine.base?.definitionId === base.definitionId && mine.base.revision === base.revision))) {
        open(mine, true);
      }
    }
    void sync();
    return () => { mounted.current = false; };
  }, [open, owner, sync]);

  /** Opens another draft. What the editor holds now is kept as its own draft first. */
  const resume = useCallback(async (draft: StrategyDraft) => {
    keepNow();
    if (editor.current.dirty && unkept.current && !await builder.confirmDiscard()) return;
    open(draft, false);
  }, [builder, keepNow, open]);

  const discard = useCallback(async (draft: StrategyDraft) => {
    if (!owner || !await requestConfirmation({
      title: `Discard the draft "${draft.name}"?`,
      consequence: "The draft is removed from your saved drafts. This cannot be undone.",
      confirmLabel: "Discard draft", destructive: true
    })) return;
    discardStrategyDraft(owner, browserLocalStorage(), draft);
    refresh();
    void sync();
  }, [owner, refresh, sync]);

  const useThisHost = useCallback(() => {
    if (!owner || !syncStatus?.currentHost) return;
    rebindCollection(strategyDraftSyncKey(owner), syncStatus.currentHost, browserLocalStorage());
    void sync();
  }, [owner, sync, syncStatus]);

  const dismissConflicts = useCallback(() => {
    if (!owner) return;
    dismissCollectionConflicts(strategyDraftSyncKey(owner), browserLocalStorage());
    setSyncStatus((status) => (status ? { ...status, conflicts: [] } : status));
  }, [owner]);

  const activeDraft = useMemo(() => findEditedDraft(drafts, active), [active, drafts]);
  return {
    enabled: owner !== null,
    exchange,
    activeDraft: dirty ? activeDraft : null,
    otherDrafts: useMemo(() => drafts.filter((draft) => draft !== activeDraft), [activeDraft, drafts]),
    keepStatus: dirty ? keepStatus : "idle" as DraftKeepStatus,
    replacedElsewhere: replacedElsewhere && dirty,
    syncStatus, syncing,
    resume, discard, sync, useThisHost, dismissConflicts
  };
}

export type StrategyBuilderDraftsState = ReturnType<typeof useStrategyBuilderDrafts>;
