// One view of the operator's investigations for the shell, the dialog and the command palette.
// When the host offers investigations they are kept there, where the desktop workstation and the MCP
// tools can read them, and the host checks whether each page's record changed since it was added.
// When it does not (HTTP 501/404), they stay in this browser exactly as before. Either way they are
// personal working state, never a record.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  addInvestigationPageOnHost,
  createInvestigation,
  deleteInvestigationOnHost,
  getInvestigationFreshness,
  investigationProblem,
  isInvestigationsUnsupported,
  listInvestigations,
  removeInvestigationPageOnHost,
  updateInvestigation
} from "@/lib/api/investigations.api";
import { describeApiError } from "@/lib/api-errors";
import * as local from "@/lib/investigations";
import { getLocalStorage } from "@/lib/theme";
import type { HostInvestigation, InvestigationFreshness, InvestigationPage } from "@/types/investigations";

export type InvestigationsMode = "loading" | "host" | "local";

export interface InvestigationView {
  id: string;
  question: string;
  notes: string;
  /** Host revision; null for an investigation kept in this browser. */
  revision: number | null;
  createdAt: string;
  pages: InvestigationPage[];
}

export interface InvestigationOutcome {
  ok: boolean;
  message: string;
}

export interface InvestigationsSource {
  mode: InvestigationsMode;
  investigations: InvestigationView[];
  activeId: string | null;
  active: InvestigationView | null;
  /** Investigations still kept only in this browser while the host offers them. */
  localOnlyCount: number;
  freshness: InvestigationFreshness | null;
  freshnessError: string | null;
  /** Why the host's investigations could not be read, when it offers them but failed; null otherwise. */
  hostUnavailableReason: string | null;
  start: (question: string, firstPage: { route: string; label: string } | null) => Promise<InvestigationOutcome>;
  addPage: (page: { route: string; label: string }) => Promise<InvestigationOutcome>;
  removePage: (route: string) => Promise<InvestigationOutcome>;
  saveNotes: (notes: string) => Promise<InvestigationOutcome>;
  close: (id: string) => Promise<InvestigationOutcome>;
  setActive: (id: string | null) => void;
  checkFreshness: () => Promise<void>;
  moveLocalToHost: () => Promise<InvestigationOutcome>;
}

const HOST_ACTIVE_KEY = "meridian.workstation.investigations.host-active.v1";

function readHostActive(): string | null {
  try {
    return getLocalStorage()?.getItem(HOST_ACTIVE_KEY) ?? null;
  } catch {
    return null;
  }
}

function writeHostActive(id: string | null) {
  try {
    const storage = getLocalStorage();
    if (id) storage?.setItem(HOST_ACTIVE_KEY, id);
    else storage?.removeItem(HOST_ACTIVE_KEY);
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
    pages: item.pages
  };
}

function fromLocal(item: local.Investigation): InvestigationView {
  return { id: item.id, question: item.question, notes: item.notes, revision: null, createdAt: item.createdAt, pages: item.pages };
}

function refusal(error: unknown, fallback: string): InvestigationOutcome {
  const problem = investigationProblem(error);
  if (problem) return { ok: false, message: problem.message };
  return { ok: false, message: describeApiError(error, fallback).summary };
}

const LOCAL_ADD_TEXT: Record<local.AddInvestigationPageOutcome, string> = {
  added: "Added this page.",
  "already-present": "This page is already in the investigation.",
  full: `An investigation holds at most ${local.INVESTIGATION_PAGE_LIMIT} pages. Remove one first.`,
  "not-found": "That investigation no longer exists.",
  invalid: "This page cannot be added."
};

export function useInvestigationsSource(enabled = true): InvestigationsSource {
  const localState = local.useInvestigations();
  const [mode, setMode] = useState<InvestigationsMode>("loading");
  const [hostItems, setHostItems] = useState<InvestigationView[]>([]);
  const [hostActive, setHostActiveState] = useState<string | null>(() => readHostActive());
  const [freshness, setFreshness] = useState<InvestigationFreshness | null>(null);
  const [freshnessError, setFreshnessError] = useState<string | null>(null);
  const [hostUnavailableReason, setHostUnavailableReason] = useState<string | null>(null);
  const modeRef = useRef(mode);
  modeRef.current = mode;

  const reload = useCallback(async () => {
    try {
      const items = await listInvestigations();
      setHostItems(items.map(fromHost));
      setMode("host");
    } catch (error) {
      // An unsupported host keeps investigations in this browser. Any other failure also falls back,
      // so the operator keeps working, and says why; the dialog states where investigations are kept.
      setHostUnavailableReason(isInvestigationsUnsupported(error)
        ? null
        : describeApiError(error, "Investigations on the host could not be read.").summary);
      setMode("local");
    }
  }, []);

  useEffect(() => {
    if (enabled) void reload();
  }, [enabled, reload]);

  const replace = useCallback((item: HostInvestigation) => {
    const view = fromHost(item);
    setHostItems((current) => [view, ...current.filter((entry) => entry.id !== view.id)]);
    return view;
  }, []);

  const setActive = useCallback((id: string | null) => {
    setFreshness(null);
    setFreshnessError(null);
    if (modeRef.current === "host") {
      setHostActiveState(id);
      writeHostActive(id);
    } else {
      local.setActiveInvestigation(id);
    }
  }, []);

  const investigations = useMemo(
    () => mode === "host" ? hostItems : localState.investigations.map(fromLocal),
    [hostItems, localState.investigations, mode]
  );
  const activeId = mode === "host"
    ? (hostItems.some((item) => item.id === hostActive) ? hostActive : null)
    : localState.activeId;
  const active = investigations.find((item) => item.id === activeId) ?? null;

  const withActive = useCallback(async (
    run: (item: InvestigationView) => Promise<InvestigationOutcome>
  ): Promise<InvestigationOutcome> => {
    if (!active) return { ok: false, message: "Choose an investigation first." };
    return run(active);
  }, [active]);

  const start = useCallback(async (question: string, firstPage: { route: string; label: string } | null): Promise<InvestigationOutcome> => {
    if (!question.trim()) return { ok: false, message: "Enter the question you are investigating." };
    if (modeRef.current !== "host") {
      const created = local.startInvestigation(question, firstPage);
      return created
        ? { ok: true, message: firstPage ? `Started, with ${firstPage.label} as its first page.` : "Started." }
        : { ok: false, message: `You can keep at most ${local.INVESTIGATION_LIMIT} investigations. Close one first.` };
    }
    try {
      const view = replace(await createInvestigation(question.trim(), firstPage));
      setActive(view.id);
      return { ok: true, message: firstPage ? `Started, with ${firstPage.label} as its first page.` : "Started." };
    } catch (error) {
      return refusal(error, "The investigation was not started.");
    }
  }, [replace, setActive]);

  const addPage = useCallback((page: { route: string; label: string }) => withActive(async (item) => {
    if (item.revision === null) return { ok: true, message: LOCAL_ADD_TEXT[local.addInvestigationPage(item.id, page)] };
    try {
      replace(await addInvestigationPageOnHost(item.id, item.revision, page));
      setFreshness(null);
      return { ok: true, message: "Added this page." };
    } catch (error) {
      return refusal(error, "The page was not added.");
    }
  }), [replace, withActive]);

  const removePage = useCallback((route: string) => withActive(async (item) => {
    if (item.revision === null) {
      local.removeInvestigationPage(item.id, route);
      return { ok: true, message: "Removed the page." };
    }
    try {
      replace(await removeInvestigationPageOnHost(item.id, item.revision, route));
      return { ok: true, message: "Removed the page." };
    } catch (error) {
      return refusal(error, "The page was not removed.");
    }
  }), [replace, withActive]);

  const saveNotes = useCallback((notes: string) => withActive(async (item) => {
    if (notes === item.notes) return { ok: true, message: "" };
    if (item.revision === null) {
      local.setInvestigationNotes(item.id, notes);
      return { ok: true, message: "Notes saved." };
    }
    try {
      replace(await updateInvestigation(item.id, { expectedRevision: item.revision, notes }));
      return { ok: true, message: "Notes saved." };
    } catch (error) {
      return refusal(error, "The notes were not saved.");
    }
  }), [replace, withActive]);

  const close = useCallback(async (id: string): Promise<InvestigationOutcome> => {
    const item = investigations.find((entry) => entry.id === id);
    if (!item) return { ok: false, message: "That investigation no longer exists." };
    if (item.revision === null) {
      local.deleteInvestigation(id);
    } else {
      try {
        await deleteInvestigationOnHost(id, item.revision);
        setHostItems((current) => current.filter((entry) => entry.id !== id));
      } catch (error) {
        return refusal(error, "The investigation was not closed.");
      }
    }
    if (activeId === id) setActive(null);
    return { ok: true, message: "Investigation closed. No records were changed." };
  }, [activeId, investigations, setActive]);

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
    const pending = localState.investigations;
    let moved = 0;
    for (const item of pending) {
      try {
        const [first, ...rest] = item.pages;
        let created = await createInvestigation(item.question, first ? { route: first.route, label: first.label } : null);
        for (const page of rest) {
          created = await addInvestigationPageOnHost(created.investigationId, created.revision, { route: page.route, label: page.label });
        }
        if (item.notes) {
          created = await updateInvestigation(created.investigationId, { expectedRevision: created.revision, notes: item.notes });
        }
        replace(created);
        local.deleteInvestigation(item.id);
        moved += 1;
      } catch (error) {
        const reason = refusal(error, "The host refused it.").message;
        return { ok: false, message: `Moved ${moved} of ${pending.length}. "${item.question}" stays in this browser: ${reason}` };
      }
    }
    return { ok: true, message: `Moved ${moved} ${moved === 1 ? "investigation" : "investigations"} to the host.` };
  }, [localState.investigations, replace]);

  const localOnlyCount = mode === "host" ? localState.investigations.length : 0;

  return useMemo(() => ({
    mode, investigations, activeId, active, localOnlyCount, freshness, freshnessError, hostUnavailableReason,
    start, addPage, removePage, saveNotes, close, setActive, checkFreshness, moveLocalToHost
  }), [mode, investigations, activeId, active, localOnlyCount, freshness, freshnessError, hostUnavailableReason,
    start, addPage, removePage, saveNotes, close, setActive, checkFreshness, moveLocalToHost]);
}
