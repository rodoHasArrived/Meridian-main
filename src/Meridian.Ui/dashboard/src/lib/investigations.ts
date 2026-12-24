// Named investigations: a question the operator is working on, the pages (with their scope and
// filters) gathered while answering it, and personal notes. Like recent and pinned pages, this is a
// per-viewer convenience kept in this browser's storage. It is never a financial record, approval
// or shared state: a page entry is only a route to reopen, and notes are the operator's own words.
// Reopening an entry shows the record as it stands now, not as it stood when it was added.
//
// Every function takes the owner from strategyDraftOwner(username, companyId), so a shared browser
// never shows one operator another's questions or notes. Without a signed-in operator (null owner)
// nothing is stored: investigations then last until the page reloads or someone signs in.
import { useMemo, useSyncExternalStore } from "react";
import { getLocalStorage } from "@/lib/theme";

export interface InvestigationPage {
  /** Path and query, including the scope it was captured with (see completeScopeSearch). */
  route: string;
  /** The page name the operator saw when adding it. */
  label: string;
  /** ISO timestamp of when the page was added. */
  addedAt: string;
}

export interface Investigation {
  id: string;
  question: string;
  notes: string;
  createdAt: string;
  updatedAt: string;
  pages: InvestigationPage[];
  /**
   * Set once a move to the host has begun, so a retry continues that copy instead of making another.
   * `id` is null while it is not known whether the host created the copy.
   */
  hostCopy?: { id: string | null };
}

export interface InvestigationsState {
  investigations: Investigation[];
  activeId: string | null;
}

const STORAGE_KEY_PREFIX = "meridian.workstation.investigations.v1:";
export const INVESTIGATION_LIMIT = 12;
export const INVESTIGATION_PAGE_LIMIT = 25;
export const INVESTIGATION_QUESTION_MAX = 200;
export const INVESTIGATION_NOTES_MAX = 4000;

type Listener = () => void;
const listeners = new Set<Listener>();
/**
 * `raw` is the stored text last read or written, so a write by another tab can be recognised.
 * `unsaved` is true while the browser has refused to store this owner's latest change.
 */
const cache = new Map<string | null, { state: InvestigationsState; raw: string | null; unsaved: boolean }>();
let listeningForOtherTabs = false;
let clock: () => Date = () => new Date();

function isPage(value: unknown): value is InvestigationPage {
  const page = value as InvestigationPage | null;
  return typeof page?.route === "string" && page.route.startsWith("/")
    && typeof page.label === "string" && typeof page.addedAt === "string";
}

function normalizeInvestigation(value: unknown): Investigation | null {
  const item = value as Partial<Investigation> | null;
  if (typeof item?.id !== "string" || typeof item.question !== "string" || !item.question.trim()) {
    return null;
  }
  const hostCopyId = item.hostCopy?.id;
  return {
    id: item.id,
    question: item.question.slice(0, INVESTIGATION_QUESTION_MAX),
    notes: typeof item.notes === "string" ? item.notes.slice(0, INVESTIGATION_NOTES_MAX) : "",
    createdAt: typeof item.createdAt === "string" ? item.createdAt : "",
    updatedAt: typeof item.updatedAt === "string" ? item.updatedAt : "",
    pages: Array.isArray(item.pages) ? item.pages.filter(isPage).slice(0, INVESTIGATION_PAGE_LIMIT) : [],
    ...(typeof hostCopyId === "string" || hostCopyId === null ? { hostCopy: { id: hostCopyId } } : {})
  };
}

function parse(raw: string | null): InvestigationsState {
  try {
    const parsed = JSON.parse(raw ?? "null") as Partial<InvestigationsState> | null;
    const investigations = Array.isArray(parsed?.investigations)
      ? parsed.investigations.map(normalizeInvestigation).filter((item): item is Investigation => item !== null)
        .slice(0, INVESTIGATION_LIMIT)
      : [];
    const activeId = typeof parsed?.activeId === "string" && investigations.some((item) => item.id === parsed.activeId)
      ? parsed.activeId
      : null;
    return { investigations, activeId };
  } catch {
    return { investigations: [], activeId: null };
  }
}

export function investigationsKey(owner: string): string {
  return `${STORAGE_KEY_PREFIX}${owner}`;
}

/** The stored text, or undefined when nothing can be read and the in-memory copy is all there is. */
function readRaw(owner: string | null): string | null | undefined {
  try {
    return owner === null ? undefined : getLocalStorage()?.getItem(investigationsKey(owner));
  } catch {
    return undefined;
  }
}

function notify() {
  for (const listener of listeners) listener();
}

/** Takes over what another tab stored since this one last read or wrote; returns the latest state. */
function refresh(owner: string | null): InvestigationsState {
  const known = cache.get(owner);
  const raw = readRaw(owner);
  if (known && (raw === undefined || raw === known.raw)) return known.state;
  const state = parse(raw ?? null);
  cache.set(owner, { state, raw: raw ?? null, unsaved: false });
  if (known) notify();
  return state;
}

function snapshot(owner: string | null): InvestigationsState {
  // What was typed while nobody was signed in must not reappear after an operator's session.
  if (owner !== null) cache.delete(null);
  return cache.get(owner)?.state ?? refresh(owner);
}

function publish(owner: string | null, state: InvestigationsState) {
  let raw = cache.get(owner)?.raw ?? null;
  let unsaved = owner !== null;
  if (owner !== null) {
    try {
      const next = JSON.stringify(state);
      const storage = getLocalStorage();
      if (storage) {
        storage.setItem(investigationsKey(owner), next);
        raw = next;
        unsaved = false;
      }
    } catch {
      // Storage full, blocked or private: the change lasts for this session only, and
      // areInvestigationsUnsaved lets the screen say so.
    }
  }
  cache.set(owner, { state, raw, unsaved });
  notify();
}

function newId(): string {
  const random = globalThis.crypto?.randomUUID?.();
  return random ?? `inv-${clock().getTime().toString(36)}-${Math.random().toString(36).slice(2, 10)}`;
}

function update(
  owner: string | null,
  id: string,
  change: (item: Investigation) => Investigation,
  { keepPosition = false }: { keepPosition?: boolean } = {}
): void {
  const current = refresh(owner);
  const existing = current.investigations.find((item) => item.id === id);
  if (!existing) return;
  const changed = { ...change(existing), updatedAt: clock().toISOString() };
  publish(owner, {
    ...current,
    investigations: keepPosition
      ? current.investigations.map((item) => (item.id === id ? changed : item))
      : [changed, ...current.investigations.filter((item) => item.id !== id)]
  });
}

/**
 * Starts an investigation and makes it active. Returns null for an empty question or when the
 * limit is reached; investigations are never dropped silently to make room.
 */
export function startInvestigation(owner: string | null, question: string, firstPage?: Omit<InvestigationPage, "addedAt"> | null): Investigation | null {
  const trimmed = question.trim().slice(0, INVESTIGATION_QUESTION_MAX);
  const current = refresh(owner);
  if (!trimmed || current.investigations.length >= INVESTIGATION_LIMIT) return null;
  const now = clock().toISOString();
  const pages = firstPage && firstPage.route.startsWith("/") && firstPage.label.trim()
    ? [{ route: firstPage.route, label: firstPage.label, addedAt: now }]
    : [];
  const created: Investigation = { id: newId(), question: trimmed, notes: "", createdAt: now, updatedAt: now, pages };
  publish(owner, { investigations: [created, ...current.investigations], activeId: created.id });
  return created;
}

export type AddInvestigationPageOutcome = "added" | "already-present" | "full" | "not-found" | "invalid";

/** Adds a page to an investigation, once per route, keeping the order in which pages were added. */
export function addInvestigationPage(owner: string | null, id: string, page: Omit<InvestigationPage, "addedAt">): AddInvestigationPageOutcome {
  if (!page.route.startsWith("/") || !page.label.trim()) return "invalid";
  const existing = refresh(owner).investigations.find((item) => item.id === id);
  if (!existing) return "not-found";
  if (existing.pages.some((entry) => entry.route === page.route)) return "already-present";
  if (existing.pages.length >= INVESTIGATION_PAGE_LIMIT) return "full";
  update(owner, id, (item) => ({
    ...item,
    pages: [...item.pages, { route: page.route, label: page.label, addedAt: clock().toISOString() }]
  }));
  return "added";
}

export function removeInvestigationPage(owner: string | null, id: string, route: string) {
  update(owner, id, (item) => ({ ...item, pages: item.pages.filter((page) => page.route !== route) }));
}

/** Saves notes without moving the investigation, so the list never shifts under the operator's pointer. */
export function setInvestigationNotes(owner: string | null, id: string, notes: string) {
  update(owner, id, (item) => ({ ...item, notes: notes.slice(0, INVESTIGATION_NOTES_MAX) }), { keepPosition: true });
}

/** Records the host copy a move has begun, or clears it when the host is known to have created none. */
export function setInvestigationHostCopy(owner: string | null, id: string, hostCopy: Investigation["hostCopy"]) {
  update(owner, id, (item) => ({ ...item, hostCopy }), { keepPosition: true });
}

export function renameInvestigation(owner: string | null, id: string, question: string) {
  const trimmed = question.trim().slice(0, INVESTIGATION_QUESTION_MAX);
  if (!trimmed) return;
  update(owner, id, (item) => ({ ...item, question: trimmed }));
}

export function setActiveInvestigation(owner: string | null, id: string | null) {
  const current = refresh(owner);
  const activeId = id !== null && current.investigations.some((item) => item.id === id) ? id : null;
  if (activeId === current.activeId) return;
  publish(owner, { ...current, activeId });
}

/** Removes an investigation. Its pages are routes only, so no record changes. */
export function deleteInvestigation(owner: string | null, id: string) {
  const current = refresh(owner);
  if (!current.investigations.some((item) => item.id === id)) return;
  publish(owner, {
    investigations: current.investigations.filter((item) => item.id !== id),
    activeId: current.activeId === id ? null : current.activeId
  });
}

export function getInvestigations(owner: string | null): InvestigationsState {
  return refresh(owner);
}

/**
 * True when the browser refused to store this owner's latest change, so it lasts only until the
 * page reloads. Without a signed-in operator nothing is ever stored; that is not a failure.
 */
export function areInvestigationsUnsaved(owner: string | null): boolean {
  return cache.get(owner)?.unsaved ?? false;
}

export function getActiveInvestigation(state: InvestigationsState): Investigation | null {
  return state.investigations.find((item) => item.id === state.activeId) ?? null;
}

function onStorage(event: StorageEvent) {
  for (const owner of [...cache.keys()]) {
    // A null key means the whole store was cleared.
    if (owner !== null && (event.key === null || event.key === investigationsKey(owner))) refresh(owner);
  }
}

function subscribe(listener: Listener) {
  if (!listeningForOtherTabs) {
    listeningForOtherTabs = true;
    window.addEventListener("storage", onStorage);
  }
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function useInvestigations(owner: string | null): InvestigationsState {
  return useSyncExternalStore(subscribe, () => snapshot(owner));
}

export function useInvestigationsUnsaved(owner: string | null): boolean {
  return useSyncExternalStore(subscribe, () => areInvestigationsUnsaved(owner));
}

/** The active investigation without its notes, so the shell does not re-render while they are typed. */
export function useActiveInvestigationPages(owner: string | null): Pick<Investigation, "id" | "question" | "pages"> | null {
  const active = () => getActiveInvestigation(snapshot(owner));
  const id = useSyncExternalStore(subscribe, () => active()?.id);
  const question = useSyncExternalStore(subscribe, () => active()?.question);
  const pages = useSyncExternalStore(subscribe, () => active()?.pages);
  return useMemo(
    () => (id !== undefined && question !== undefined && pages !== undefined ? { id, question, pages } : null),
    [id, pages, question]
  );
}

/** Test seam: forget the in-memory copies so the next read goes back to storage. */
export function resetInvestigationsCache() {
  cache.clear();
}

/** Test seam: fix the clock used for timestamps. */
export function setInvestigationsClock(next: (() => Date) | null) {
  clock = next ?? (() => new Date());
}
