import { createContext, useCallback, useContext, useEffect, useRef, useState } from "react";
import { useLocation, useNavigate } from "react-router-dom";
import { getLocalStorage } from "@/lib/theme";
import { normalizeArrangement, normalizePreferences, preferenceKey, type Arrangement, type PersonalPreferences } from "@/lib/workstation-personalization";
import { workspacePath } from "@/lib/workspace";
import type { EntityKind } from "./entity-inspector";
import type { RecordKind } from "@/lib/record-workspace-context";

export type RecordShortcut = { kind: EntityKind | RecordKind; id: string; label: string; workspaceHref: string };
export function recordKey(record: RecordShortcut) {
  return JSON.stringify([record.kind, record.id, record.workspaceHref]);
}

function load(owner: string | null) {
  const storage = owner ? getLocalStorage() : null;
  let preferences = normalizePreferences();
  let temporary = !storage;
  try {
    const value = owner && storage?.getItem(preferenceKey(owner));
    if (value) preferences = normalizePreferences(JSON.parse(value));
  } catch {
    temporary = true;
  }
  return { owner, preferences, temporary, restored: null as Arrangement | null, recent: [] as RecordShortcut[], starred: [] as RecordShortcut[] };
}

export function usePersonalWorkstation(owner: string | null, initialSession: boolean) {
  const location = useLocation();
  const navigate = useNavigate();
  const entry = useRef(location);
  const started = useRef(false);
  const [saved, setSaved] = useState(() => load(owner));
  const [panel, setPanel] = useState<"favorites" | "arrange" | null>(null);
  // Never render another operator's shortcuts while the session is resolving.
  const state = saved.owner === owner ? saved : load(owner);
  if (saved.owner !== owner) {
    setSaved(state);
    setPanel(null);
  }
  const { preferences } = state;
  const { favorites, start } = preferences;
  const arrangement = state.restored ?? preferences.arrangement;
  useEffect(() => {
    if (started.current) return;
    const first = entry.current;
    if (!initialSession || first.pathname !== "/" || first.search || first.hash || first.key !== location.key) {
      started.current = true;
      return;
    }
    if (!owner) return;
    started.current = true;
    const navigation = performance.getEntriesByType?.("navigation")[0] as PerformanceNavigationTiming | undefined;
    if (start && navigation?.type !== "back_forward") navigate(workspacePath(start), { replace: true });
  }, [initialSession, location.key, navigate, owner, start]);

  useEffect(() => { setPanel(null); }, [location.pathname]);

  function update(patch: Partial<PersonalPreferences>) {
    const next = normalizePreferences({ ...preferences, ...patch });
    const storage = owner ? getLocalStorage() : null;
    let temporary = !storage;
    try {
      if (owner) storage?.setItem(preferenceKey(owner), JSON.stringify(next));
    } catch {
      temporary = true;
    }
    setSaved(current => ({ ...current, preferences: next, temporary, restored: patch.arrangement ? null : current.restored }));
  }

  const visit = useCallback(({ kind, id, label, workspaceHref }: RecordShortcut) => {
    const link = { kind, id, label, workspaceHref };
    const key = recordKey(link);
    setSaved(current => ({
      ...current,
      recent: [link, ...current.recent.filter(item => recordKey(item) !== key)].slice(0, 20),
      starred: current.starred.map(item => recordKey(item) === key ? link : item)
    }));
  }, []);

  function toggleRecord({ kind, id, label, workspaceHref }: RecordShortcut) {
    const link = { kind, id, label, workspaceHref };
    const key = recordKey(link);
    setSaved(current => ({
      ...current,
      starred: current.starred.some(item => recordKey(item) === key)
        ? current.starred.filter(item => recordKey(item) !== key) : [...current.starred, link]
    }));
  }

  return {
    ...state, panel, setPanel, arrangement, favorites, update, visit, toggleRecord,
    clearRecent: () => setSaved(current => ({ ...current, recent: [] })),
    togglePage: (page: string) => update({ favorites: favorites.includes(page) ? favorites.filter(id => id !== page) : [...favorites, page] }),
    arrange: (patch: Partial<Arrangement>) => update({ arrangement: { ...arrangement, ...patch } }),
    restore: (value: Arrangement) => setSaved(current => ({
      ...current, restored: normalizeArrangement(value)
    }))
  };
}

export const PersonalContext = createContext<ReturnType<typeof usePersonalWorkstation> | null>(null);
export const usePersonalDesk = () => useContext(PersonalContext);
