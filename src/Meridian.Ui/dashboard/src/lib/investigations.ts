// Named investigations: a question the operator is working on, the pages (with their scope and
// filters) gathered while answering it, and personal notes. Like recent and pinned pages, this is a
// per-viewer convenience kept in this browser's storage. It is never a financial record, approval
// or shared state: a page entry is only a route to reopen, and notes are the operator's own words.
// Reopening an entry shows the record as it stands now, not as it stood when it was added.
import { useSyncExternalStore } from "react";
import { getLocalStorage } from "@/lib/theme";

export interface InvestigationPage {
  /** Path and query, e.g. "/accounting/reconciliation?fundAccountId=…&reconciliationBreak=…". */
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
}

export interface InvestigationsState {
  investigations: Investigation[];
  activeId: string | null;
}

const STORAGE_KEY = "meridian.workstation.investigations.v1";
export const INVESTIGATION_LIMIT = 12;
export const INVESTIGATION_PAGE_LIMIT = 25;
export const INVESTIGATION_QUESTION_MAX = 200;
export const INVESTIGATION_NOTES_MAX = 4000;

type Listener = () => void;
const listeners = new Set<Listener>();
let cache: InvestigationsState | null = null;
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
  return {
    id: item.id,
    question: item.question.slice(0, INVESTIGATION_QUESTION_MAX),
    notes: typeof item.notes === "string" ? item.notes.slice(0, INVESTIGATION_NOTES_MAX) : "",
    createdAt: typeof item.createdAt === "string" ? item.createdAt : "",
    updatedAt: typeof item.updatedAt === "string" ? item.updatedAt : "",
    pages: Array.isArray(item.pages) ? item.pages.filter(isPage).slice(0, INVESTIGATION_PAGE_LIMIT) : []
  };
}

function read(): InvestigationsState {
  try {
    const raw = getLocalStorage()?.getItem(STORAGE_KEY);
    if (!raw) return { investigations: [], activeId: null };
    const parsed = JSON.parse(raw) as Partial<InvestigationsState> | null;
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

function write(state: InvestigationsState) {
  try {
    getLocalStorage()?.setItem(STORAGE_KEY, JSON.stringify(state));
  } catch {
    // Storage full, blocked or private: investigations last for this session only.
  }
}

function snapshot(): InvestigationsState {
  cache ??= read();
  return cache;
}

function publish(next: InvestigationsState) {
  cache = next;
  write(next);
  for (const listener of listeners) listener();
}

function newId(): string {
  const random = globalThis.crypto?.randomUUID?.();
  return random ?? `inv-${clock().getTime().toString(36)}-${Math.random().toString(36).slice(2, 10)}`;
}

function update(id: string, change: (item: Investigation) => Investigation): Investigation | null {
  const current = snapshot();
  const existing = current.investigations.find((item) => item.id === id);
  if (!existing) return null;
  const changed = { ...change(existing), updatedAt: clock().toISOString() };
  // The most recently worked investigation is listed first.
  publish({
    ...current,
    investigations: [changed, ...current.investigations.filter((item) => item.id !== id)]
  });
  return changed;
}

/**
 * Starts an investigation and makes it active. Returns null for an empty question or when the
 * limit is reached; investigations are never dropped silently to make room.
 */
export function startInvestigation(question: string, firstPage?: Omit<InvestigationPage, "addedAt"> | null): Investigation | null {
  const trimmed = question.trim().slice(0, INVESTIGATION_QUESTION_MAX);
  const current = snapshot();
  if (!trimmed || current.investigations.length >= INVESTIGATION_LIMIT) return null;
  const now = clock().toISOString();
  const pages = firstPage && firstPage.route.startsWith("/") && firstPage.label.trim()
    ? [{ route: firstPage.route, label: firstPage.label, addedAt: now }]
    : [];
  const created: Investigation = { id: newId(), question: trimmed, notes: "", createdAt: now, updatedAt: now, pages };
  publish({ investigations: [created, ...current.investigations], activeId: created.id });
  return created;
}

export type AddInvestigationPageOutcome = "added" | "already-present" | "full" | "not-found" | "invalid";

/** Adds a page to an investigation, once per route, keeping the order in which pages were added. */
export function addInvestigationPage(id: string, page: Omit<InvestigationPage, "addedAt">): AddInvestigationPageOutcome {
  if (!page.route.startsWith("/") || !page.label.trim()) return "invalid";
  const existing = snapshot().investigations.find((item) => item.id === id);
  if (!existing) return "not-found";
  if (existing.pages.some((entry) => entry.route === page.route)) return "already-present";
  if (existing.pages.length >= INVESTIGATION_PAGE_LIMIT) return "full";
  update(id, (item) => ({
    ...item,
    pages: [...item.pages, { route: page.route, label: page.label, addedAt: clock().toISOString() }]
  }));
  return "added";
}

export function removeInvestigationPage(id: string, route: string) {
  update(id, (item) => ({ ...item, pages: item.pages.filter((page) => page.route !== route) }));
}

export function setInvestigationNotes(id: string, notes: string) {
  update(id, (item) => ({ ...item, notes: notes.slice(0, INVESTIGATION_NOTES_MAX) }));
}

export function renameInvestigation(id: string, question: string) {
  const trimmed = question.trim().slice(0, INVESTIGATION_QUESTION_MAX);
  if (!trimmed) return;
  update(id, (item) => ({ ...item, question: trimmed }));
}

export function setActiveInvestigation(id: string | null) {
  const current = snapshot();
  const activeId = id !== null && current.investigations.some((item) => item.id === id) ? id : null;
  if (activeId === current.activeId) return;
  publish({ ...current, activeId });
}

/** Removes an investigation. Its pages are routes only, so no record changes. */
export function deleteInvestigation(id: string) {
  const current = snapshot();
  if (!current.investigations.some((item) => item.id === id)) return;
  publish({
    investigations: current.investigations.filter((item) => item.id !== id),
    activeId: current.activeId === id ? null : current.activeId
  });
}

export function getActiveInvestigation(state: InvestigationsState = snapshot()): Investigation | null {
  return state.investigations.find((item) => item.id === state.activeId) ?? null;
}

function subscribe(listener: Listener) {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function useInvestigations(): InvestigationsState {
  return useSyncExternalStore(subscribe, snapshot, snapshot);
}

/** Test seam: forget the in-memory copy so the next read goes back to storage. */
export function resetInvestigationsCache() {
  cache = null;
}

/** Test seam: fix the clock used for timestamps. */
export function setInvestigationsClock(next: (() => Date) | null) {
  clock = next ?? (() => new Date());
}
