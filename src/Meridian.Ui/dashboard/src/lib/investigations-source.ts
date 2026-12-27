// One view of the operator's investigations for the shell, the dialog and the command palette.
// When the host offers investigations they are kept there, where the desktop workstation and the MCP
// tools can read them, and the host checks whether each page's record changed since it was added.
// When it does not (HTTP 501/404), or no one is signed in, they stay in this browser, per operator and
// company, exactly as lib/investigations keeps them. Either way they are personal working state, never a record.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  addInvestigationFigureOnHost,
  addInvestigationPageOnHost,
  createInvestigation,
  deleteInvestigationOnHost,
  getInvestigationFreshness,
  investigationProblem,
  isInvestigationsUnsupported,
  listInvestigations,
  removeInvestigationFigureOnHost,
  removeInvestigationPageOnHost,
  updateInvestigation
} from "@/lib/api/investigations.api";
import { amountPassportKey } from "@/lib/amount-passport-api";
import { describeApiError } from "@/lib/api-errors";
import * as local from "@/lib/investigations";
import { getLocalStorage } from "@/lib/theme";
import type { AmountPassportIdentity } from "@/types/amount-passport";
import type { HostInvestigation, InvestigationFigure, InvestigationFreshness, InvestigationPage } from "@/types/investigations";

export type InvestigationsMode = "loading" | "host" | "local";

export interface InvestigationView {
  id: string;
  question: string;
  notes: string;
  /** Host revision; null for an investigation kept in this browser. */
  revision: number | null;
  createdAt: string;
  pages: InvestigationPage[];
  /** Always empty for an investigation kept in this browser: only the host can read a figure again. */
  figures: InvestigationFigure[];
}

/** The active investigation as the shell needs it: no notes, so typing them does not re-render the shell. */
export interface ActiveInvestigationSummary {
  id: string;
  question: string;
  pages: InvestigationPage[];
  figures: InvestigationFigure[];
  revision: number | null;
}

export interface InvestigationOutcome {
  ok: boolean;
  message: string;
  /** The change applies in this tab, but the browser could not store it. */
  unsaved?: boolean;
}

export interface InvestigationsSource {
  owner: string | null;
  mode: InvestigationsMode;
  /** Investigations kept on the host; empty unless mode is "host". */
  hostInvestigations: InvestigationView[];
  activeId: string | null;
  active: ActiveInvestigationSummary | null;
  freshness: InvestigationFreshness | null;
  freshnessError: string | null;
  /** Why the host's investigations could not be read, when it offers them but failed; null otherwise. */
  hostUnavailableReason: string | null;
  /** No one is signed in, so the host was not asked: it keeps investigations only for a signed-in operator. */
  signInRequired: boolean;
  start: (question: string, firstPage: { route: string; label: string } | null) => Promise<InvestigationOutcome>;
  addPage: (page: { route: string; label: string }) => Promise<InvestigationOutcome>;
  removePage: (route: string) => Promise<InvestigationOutcome>;
  addFigure: (source: AmountPassportIdentity) => Promise<InvestigationOutcome>;
  removeFigure: (figureId: string) => Promise<InvestigationOutcome>;
  saveNotes: (id: string, notes: string) => Promise<InvestigationOutcome>;
  close: (id: string) => Promise<InvestigationOutcome>;
  setActive: (id: string | null) => void;
  checkFreshness: () => Promise<void>;
  moveLocalToHost: () => Promise<InvestigationOutcome>;
}

/** How often a notes save is sent when another tab or device keeps changing the investigation first. */
const NOTES_SAVE_ATTEMPTS = 3;

const HOST_ACTIVE_KEY = "meridian.workstation.investigations.host-active.v1:";

function readHostActive(owner: string | null): string | null {
  if (owner === null) return null;
  try {
    return getLocalStorage()?.getItem(`${HOST_ACTIVE_KEY}${owner}`) ?? null;
  } catch {
    return null;
  }
}

function writeHostActive(owner: string | null, id: string | null) {
  if (owner === null) return;
  try {
    const storage = getLocalStorage();
    if (id) storage?.setItem(`${HOST_ACTIVE_KEY}${owner}`, id);
    else storage?.removeItem(`${HOST_ACTIVE_KEY}${owner}`);
  } catch {
    // Without storage the active investigation lasts for this session only.
  }
}

function fromHost(item: HostInvestigation): InvestigationView {
  return {
    id: item.investigationId,
    question: item.question,
    notes: item.notes,
    revision: item.revision,
    createdAt: item.createdAt,
    pages: item.pages,
    figures: item.figures ?? []
  };
}

export function fromLocal(item: local.Investigation): InvestigationView {
  return { id: item.id, question: item.question, notes: item.notes, revision: null, createdAt: item.createdAt, pages: item.pages, figures: [] };
}

function refusal(error: unknown, fallback: string): InvestigationOutcome {
  const problem = investigationProblem(error);
  return { ok: false, message: problem ? problem.message : describeApiError(error, fallback).summary };
}

class NotesDoNotFitError extends Error {
  constructor() {
    super(`The host copy has different notes, and both together exceed ${local.INVESTIGATION_NOTES_MAX} characters. Shorten the host copy's notes first.`);
  }
}

/** The copy an earlier move of this investigation left on the host, or null when there is none. */
async function findHostCopy(item: local.Investigation): Promise<HostInvestigation | null> {
  if (!item.hostCopy) return null;
  const { id } = item.hostCopy;
  const items = await listInvestigations();
  if (id !== null) return items.find((entry) => entry.investigationId === id) ?? null;
  // The host's answer to the create never arrived. Accept only what that request would have made.
  const firstRoute = item.pages[0]?.route;
  return items.find((entry) => entry.revision === 1 && entry.question === item.question.trim() && !entry.notes
    && entry.pages.length === (firstRoute === undefined ? 0 : 1) && entry.pages[0]?.route === firstRoute) ?? null;
}

/**
 * Copies an investigation kept in this browser to the host. Each step is remembered with the browser's
 * own copy, so moving again after a failure adds only what is missing.
 */
async function copyToHost(owner: string | null, item: local.Investigation, onCopy: (copy: HostInvestigation) => unknown): Promise<void> {
  let copy = await findHostCopy(item);
  if (!copy) {
    const first = item.pages[0];
    local.setInvestigationHostCopy(owner, item.id, { id: null });
    try {
      copy = await createInvestigation(item.question, first ? { route: first.route, label: first.label } : null);
    } catch (error) {
      // A refusal means that nothing was created. Any other failure leaves that unknown.
      if (investigationProblem(error)) local.setInvestigationHostCopy(owner, item.id, undefined);
      throw error;
    }
  }
  const { investigationId } = copy;
  local.setInvestigationHostCopy(owner, item.id, { id: investigationId });
  onCopy(copy);
  const present = new Set(copy.pages.map((page) => page.route));
  for (const page of item.pages) {
    if (present.has(page.route)) continue;
    copy = await addInvestigationPageOnHost(investigationId, copy.revision, { route: page.route, label: page.label });
    onCopy(copy);
  }
  if (item.notes && !copy.notes.includes(item.notes)) {
    // Notes written on the host copy after an earlier attempt are kept, ahead of these.
    const notes = copy.notes ? `${copy.notes}\n\n${item.notes}` : item.notes;
    if (notes.length > local.INVESTIGATION_NOTES_MAX) throw new NotesDoNotFitError();
    onCopy(await updateInvestigation(investigationId, { expectedRevision: copy.revision, notes }));
  }
}

const FIGURES_NEED_HOST = "This host does not keep investigations, so it could not check a figure later. Add the page instead.";

const LOCAL_ADD_TEXT: Record<local.AddInvestigationPageOutcome, string> = {
  added: "Added this page.",
  "already-present": "This page is already in the investigation.",
  full: `An investigation holds at most ${local.INVESTIGATION_PAGE_LIMIT} pages. Remove one first.`,
  "not-found": "That investigation no longer exists.",
  invalid: "This page cannot be added."
};

export function useInvestigationsSource(
  owner: string | null,
  { enabled = true, localOperator = false }: { enabled?: boolean; localOperator?: boolean } = {}
): InvestigationsSource {
  const localActive = local.useActiveInvestigationPages(owner);
  const [mode, setMode] = useState<InvestigationsMode>("loading");
  const [hostItems, setHostItems] = useState<InvestigationView[]>([]);
  const [hostActive, setHostActiveState] = useState<string | null>(() => readHostActive(owner));
  const [freshness, setFreshness] = useState<InvestigationFreshness | null>(null);
  const [freshnessError, setFreshnessError] = useState<string | null>(null);
  const [hostUnavailableReason, setHostUnavailableReason] = useState<string | null>(null);
  const modeRef = useRef(mode);
  modeRef.current = mode;
  // The latest host items, updated as each response arrives, so a queued change uses the current
  // revision without waiting for a render.
  const hostItemsRef = useRef(hostItems);
  const updateHostItems = useCallback((update: (current: InvestigationView[]) => InvestigationView[]) => {
    hostItemsRef.current = update(hostItemsRef.current);
    setHostItems(hostItemsRef.current);
  }, []);
  // Changes to kept investigations reach the host one at a time, each with the revision the one before it left.
  const hostChanges = useRef<Promise<unknown>>(Promise.resolve());
  const inOrder = useCallback(<T,>(change: () => Promise<T>): Promise<T> => {
    const result = hostChanges.current.then(change);
    hostChanges.current = result.catch(() => undefined);
    return result;
  }, []);

  useEffect(() => {
    // Another operator's investigations and active choice never carry over.
    updateHostItems(() => []);
    setHostActiveState(readHostActive(owner));
    setFreshness(null);
    if (!enabled) return;
    if (localOperator) {
      // Every host write needs a sign-in, so a list from the host could be neither added to nor changed.
      setHostUnavailableReason(null);
      setMode("local");
      return;
    }
    let current = true;
    setMode("loading");
    listInvestigations().then((items) => {
      if (!current) return;
      updateHostItems(() => items.map(fromHost));
      setHostUnavailableReason(null);
      setMode("host");
    }).catch((error: unknown) => {
      if (!current) return;
      // An unsupported host keeps investigations in this browser. Any other failure also falls back,
      // so the operator keeps working, and says why; the dialog states where investigations are kept.
      setHostUnavailableReason(isInvestigationsUnsupported(error)
        ? null
        : describeApiError(error, "Investigations on the host could not be read.").summary);
      setMode("local");
    });
    return () => { current = false; };
  }, [enabled, localOperator, owner, updateHostItems]);

  const replace = useCallback((item: HostInvestigation) => {
    const view = fromHost(item);
    // Keep each investigation's place in the list; a new one goes first.
    updateHostItems((current) => current.some((entry) => entry.id === view.id)
      ? current.map((entry) => (entry.id === view.id ? view : entry))
      : [view, ...current]);
    return view;
  }, [updateHostItems]);

  // Replaces an investigation already listed. A late answer never adds one the list no longer holds,
  // for example after another operator signed in.
  const refresh = useCallback((item: HostInvestigation) => {
    if (hostItemsRef.current.some((entry) => entry.id === item.investigationId)) replace(item);
  }, [replace]);

  const latestRevision = useCallback((id: string, fallback: number) =>
    hostItemsRef.current.find((entry) => entry.id === id)?.revision ?? fallback, []);

  const setActive = useCallback((id: string | null) => {
    setFreshness(null);
    setFreshnessError(null);
    if (modeRef.current === "host") {
      setHostActiveState(id);
      writeHostActive(owner, id);
    } else {
      local.setActiveInvestigation(owner, id);
    }
  }, [owner]);

  const hostActiveItem = mode === "host" ? hostItems.find((item) => item.id === hostActive) ?? null : null;
  const active = useMemo<ActiveInvestigationSummary | null>(() => {
    if (mode === "host") {
      return hostActiveItem
        ? { id: hostActiveItem.id, question: hostActiveItem.question, pages: hostActiveItem.pages, figures: hostActiveItem.figures,
          revision: hostActiveItem.revision }
        : null;
    }
    return localActive ? { ...localActive, figures: [], revision: null } : null;
  }, [hostActiveItem, localActive, mode]);
  const activeId = active?.id ?? null;

  const unsavedOutcome = useCallback((message: string): InvestigationOutcome =>
    ({ ok: true, message, unsaved: local.areInvestigationsUnsaved(owner) }), [owner]);

  const start = useCallback(async (question: string, firstPage: { route: string; label: string } | null): Promise<InvestigationOutcome> => {
    if (!question.trim()) return { ok: false, message: "Enter the question you are investigating." };
    const startedText = firstPage ? `Started, with ${firstPage.label} as its first page.` : "Started.";
    if (modeRef.current !== "host") {
      const created = local.startInvestigation(owner, question, firstPage);
      return created
        ? unsavedOutcome(startedText)
        : { ok: false, message: `You can keep at most ${local.INVESTIGATION_LIMIT} investigations. Close one first.` };
    }
    try {
      const view = replace(await createInvestigation(question.trim(), firstPage));
      setActive(view.id);
      return { ok: true, message: startedText };
    } catch (error) {
      return refusal(error, "The investigation was not started.");
    }
  }, [owner, replace, setActive, unsavedOutcome]);

  const addPage = useCallback(async (page: { route: string; label: string }): Promise<InvestigationOutcome> => {
    if (!active) return { ok: false, message: "Choose an investigation first." };
    if (active.revision === null) {
      const outcome = local.addInvestigationPage(owner, active.id, page);
      return outcome === "added" ? unsavedOutcome(LOCAL_ADD_TEXT.added) : { ok: false, message: LOCAL_ADD_TEXT[outcome] };
    }
    const { id, revision } = active;
    try {
      refresh(await inOrder(() => addInvestigationPageOnHost(id, latestRevision(id, revision), page)));
      setFreshness(null);
      return { ok: true, message: "Added this page." };
    } catch (error) {
      return refusal(error, "The page was not added.");
    }
  }, [active, inOrder, latestRevision, owner, refresh, unsavedOutcome]);

  const removePage = useCallback(async (route: string): Promise<InvestigationOutcome> => {
    if (!active) return { ok: false, message: "Choose an investigation first." };
    if (active.revision === null) {
      local.removeInvestigationPage(owner, active.id, route);
      return unsavedOutcome("Removed the page.");
    }
    const { id, revision } = active;
    try {
      refresh(await inOrder(() => removeInvestigationPageOnHost(id, latestRevision(id, revision), route)));
      return { ok: true, message: "Removed the page." };
    } catch (error) {
      return refusal(error, "The page was not removed.");
    }
  }, [active, inOrder, latestRevision, owner, refresh, unsavedOutcome]);

  const addFigure = useCallback(async (figure: AmountPassportIdentity): Promise<InvestigationOutcome> => {
    if (!active) return { ok: false, message: "Choose an investigation first." };
    if (active.revision === null) return { ok: false, message: FIGURES_NEED_HOST };
    const { id, revision } = active;
    try {
      refresh(await inOrder(() => addInvestigationFigureOnHost(id, latestRevision(id, revision), figure)));
      setFreshness(null);
      return { ok: true, message: `Added to "${active.question}".` };
    } catch (error) {
      return refusal(error, "The figure was not added.");
    }
  }, [active, inOrder, latestRevision, refresh]);

  const removeFigure = useCallback(async (figureId: string): Promise<InvestigationOutcome> => {
    if (!active || active.revision === null) return { ok: false, message: "Choose an investigation first." };
    const { id, revision } = active;
    try {
      refresh(await inOrder(() => removeInvestigationFigureOnHost(id, latestRevision(id, revision), figureId)));
      return { ok: true, message: "Removed the figure." };
    } catch (error) {
      return refusal(error, "The figure was not removed.");
    }
  }, [active, inOrder, latestRevision, refresh]);

  const saveNotes = useCallback(async (id: string, notes: string): Promise<InvestigationOutcome> => {
    if (modeRef.current !== "host") {
      if (!local.getInvestigations(owner).investigations.some((entry) => entry.id === id)) {
        return { ok: false, message: "The host's investigations are not available, so the notes were not saved." };
      }
      local.setInvestigationNotes(owner, id, notes);
      return unsavedOutcome("");
    }
    return inOrder(async () => {
      for (let attempt = 1; ; attempt += 1) {
        const item = hostItemsRef.current.find((entry) => entry.id === id);
        if (!item || item.revision === null) return { ok: false, message: "That investigation no longer exists." };
        if (item.notes === notes) return { ok: true, message: "" };
        try {
          refresh(await updateInvestigation(id, { expectedRevision: item.revision, notes }));
          return { ok: true, message: "" };
        } catch (error) {
          const stale = investigationProblem(error)?.code === "stale_revision";
          if (!stale || attempt === NOTES_SAVE_ATTEMPTS) return refusal(error, "The notes were not saved.");
        }
        // Another tab or device changed it. Read the current revision and send these notes again:
        // the last notes typed are the ones kept, and the other change's pages are not touched.
        try {
          const current = (await listInvestigations()).find((entry) => entry.investigationId === id);
          if (!current) return { ok: false, message: "That investigation no longer exists." };
          refresh(current);
        } catch (error) {
          return refusal(error, "The notes were not saved.");
        }
      }
    });
  }, [inOrder, owner, refresh, unsavedOutcome]);

  const close = useCallback(async (id: string): Promise<InvestigationOutcome> => {
    if (modeRef.current !== "host") {
      local.deleteInvestigation(owner, id);
    } else {
      const item = hostItemsRef.current.find((entry) => entry.id === id);
      if (!item || item.revision === null) return { ok: false, message: "That investigation no longer exists." };
      const { revision } = item;
      try {
        await inOrder(() => deleteInvestigationOnHost(id, latestRevision(id, revision)));
        updateHostItems((current) => current.filter((entry) => entry.id !== id));
      } catch (error) {
        return refusal(error, "The investigation was not closed.");
      }
      if (hostActive === id) setActive(null);
    }
    return { ok: true, message: "Investigation closed. No records were changed." };
  }, [hostActive, inOrder, latestRevision, owner, setActive, updateHostItems]);

  const checkFreshness = useCallback(async () => {
    if (!active || active.revision === null) return;
    setFreshnessError(null);
    try {
      setFreshness(await getInvestigationFreshness(active.id));
    } catch (error) {
      setFreshness(null);
      setFreshnessError(describeApiError(error, "Changes could not be checked.").summary);
    }
  }, [active]);

  const moveLocalToHost = useCallback(async (): Promise<InvestigationOutcome> => {
    const pending = local.getInvestigations(owner).investigations.map((item) => item.id);
    let moved = 0;
    for (const id of pending) {
      // Read again in turn: an earlier move still running may have finished this one.
      const item = () => local.getInvestigations(owner).investigations.find((entry) => entry.id === id);
      const question = item()?.question;
      try {
        await inOrder(async () => {
          const current = item();
          if (!current) return;
          await copyToHost(owner, current, replace);
          local.deleteInvestigation(owner, id);
        });
        moved += 1;
      } catch (error) {
        const reason = error instanceof NotesDoNotFitError ? error.message : refusal(error, "The host refused it.").message;
        const resume = item()?.hostCopy ? " Move it again to finish; no second copy is made." : "";
        return { ok: false, message: `Moved ${moved} of ${pending.length}. "${question}" stays in this browser: ${reason}${resume}` };
      }
    }
    return { ok: true, message: `Moved ${moved} ${moved === 1 ? "investigation" : "investigations"} to the host.` };
  }, [inOrder, owner, replace]);

  return useMemo(() => ({
    owner, mode, hostInvestigations: mode === "host" ? hostItems : [], activeId, active, freshness, freshnessError,
    hostUnavailableReason, signInRequired: localOperator, start, addPage, removePage, addFigure, removeFigure, saveNotes, close, setActive, checkFreshness, moveLocalToHost
  }), [owner, mode, hostItems, activeId, active, freshness, freshnessError, hostUnavailableReason,
    localOperator, start, addPage, removePage, addFigure, removeFigure, saveNotes, close, setActive, checkFreshness, moveLocalToHost]);
}

/** What the amount passport needs to offer "Add to investigation" for the amount it shows. */
export interface InvestigationFigurePin {
  /** Why no figure can be added now, or null when one can. */
  unavailableReason: string | null;
  has: (source: AmountPassportIdentity) => boolean;
  add: (source: AmountPassportIdentity) => Promise<InvestigationOutcome>;
}

export function useInvestigationFigurePin({ active, addFigure, mode }: InvestigationsSource): InvestigationFigurePin {
  return useMemo(() => {
    const kept = new Set((active?.figures ?? []).map((figure) => amountPassportKey(figure.source)));
    return {
      unavailableReason: mode === "loading" ? "Checking where investigations are kept."
        : mode === "local" ? FIGURES_NEED_HOST
          : active ? null : "Open Investigations and start or choose one first.",
      has: (source) => kept.has(amountPassportKey(source)),
      add: addFigure
    };
  }, [active, addFigure, mode]);
}

/**
 * The full investigations, notes included, for the dialog only. Reads this browser's store for the
 * owner, so investigations kept only here can be listed and moved to the host.
 */
export function useInvestigationsList(source: InvestigationsSource) {
  const localState = local.useInvestigations(source.owner);
  const localUnsaved = local.useInvestigationsUnsaved(source.owner);
  const investigations = source.mode === "host" ? source.hostInvestigations : localState.investigations.map(fromLocal);
  return {
    investigations,
    active: investigations.find((item) => item.id === source.activeId) ?? null,
    /** Investigations still kept only in this browser while the host offers them. */
    localOnlyCount: source.mode === "host" ? localState.investigations.length : 0,
    unsaved: source.mode !== "host" && localUnsaved
  };
}
