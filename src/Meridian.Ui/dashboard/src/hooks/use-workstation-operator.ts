import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { getSignedInOperator, type SignedInOperator } from "@/lib/api/auth.api";
import { isHostUnreachable } from "@/lib/host-reachability";
import type { StorageLike } from "@/lib/activity-log/storage";

/** How often an unreachable host is asked again while the workspace is hidden. */
export const HOST_RECHECK_INTERVAL_MS = 10_000;

/**
 * A desk name is shared. Recheck the caller on return to the tab and on manual
 * refresh. A changed operator, company or permission set gets a new shell,
 * including new request owners, selections, recovery dialogs and panel state.
 */
export function useWorkstationOperator() {
  const [operator, setOperator] = useState<{ caller?: SignedInOperator | null; generation: number }>({ generation: 0 });
  const [failure, setFailure] = useState<"unreachable" | "failed" | null>(null);
  const [lastVerifiedAt, setLastVerifiedAt] = useState<string | null>(null);
  const prior = useRef<SignedInOperator | null | undefined>(undefined);
  const pending = useRef<AbortController | null>(null);
  const verify = useCallback(async () => {
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    let next: SignedInOperator | null;
    try {
      next = await getSignedInOperator({ signal: controller.signal });
    } catch (error) {
      if (!controller.signal.aborted) {
        pending.current = null;
        // Hide the workspace until verified. A failed read cannot prove a change
        // of operator and must not discard an outstanding order lookup.
        setFailure(isHostUnreachable(error) ? "unreachable" : "failed");
      }
      return false;
    }
    if (controller.signal.aborted) return false;
    pending.current = null;
    setFailure(null);
    setLastVerifiedAt(new Date().toISOString());
    const changed = prior.current !== undefined && prior.current?.identity !== next?.identity;
    prior.current = next;
    setOperator(current => !changed && current.caller !== undefined ? current : {
      caller: next, generation: current.generation + (changed ? 1 : 0)
    });
    // The remounted shell performs its own initial refresh.
    return !changed;
  }, []);

  useEffect(() => {
    const check = () => { void verify(); };
    check();
    window.addEventListener("focus", check);
    window.addEventListener("pageshow", check);
    return () => {
      pending.current?.abort();
      window.removeEventListener("focus", check);
      window.removeEventListener("pageshow", check);
    };
  }, [verify]);

  // An outage ends without the operator doing anything, so the workspace returns by itself. A host
  // that answered with an error is not asked again until the operator does.
  useEffect(() => {
    if (failure !== "unreachable") return undefined;
    const timer = window.setInterval(() => { if (!pending.current) void verify(); }, HOST_RECHECK_INTERVAL_MS);
    return () => window.clearInterval(timer);
  }, [failure, verify]);

  // Never read another operator's persisted activity or carry undo callbacks across a session.
  // Without a verified caller, history stays in memory for this visit only.
  const identity = operator.caller?.identity;
  const storage = useMemo<StorageLike>(() => ({
    getItem: key => identity ? window.sessionStorage.getItem(`${key}:${identity}`) : null,
    setItem: (key, value) => { if (identity) window.sessionStorage.setItem(`${key}:${identity}`, value); },
    removeItem: key => { if (identity) window.sessionStorage.removeItem(`${key}:${identity}`); }
  }), [identity]);

  return {
    verificationFailed: failure !== null,
    hostUnreachable: failure === "unreachable",
    /** When the host last confirmed who is signed in (this device's clock). */
    lastVerifiedAt,
    strategyReadOnly: operator.caller?.permissionNames?.includes("ManageStrategies") === false,
    canManageProviders: operator.caller?.canManageProviders === true,
    canManageCredentials: operator.caller?.canManageCredentials === true,
    ready: operator.caller !== undefined,
    companyId: operator.caller?.companyId,
    isLocalOperator: operator.caller?.isLocalOperator === true,
    username: operator.caller?.username ?? null,
    /** Who this workspace was opened for, for comparison only; null when no one is signed in. */
    identity: identity ?? null,
    generation: operator.generation,
    storage,
    verify
  };
}
