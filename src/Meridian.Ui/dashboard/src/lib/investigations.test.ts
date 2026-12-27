import { act, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  INVESTIGATION_LIMIT,
  INVESTIGATION_PAGE_LIMIT,
  addInvestigationPage,
  areInvestigationsUnsaved,
  deleteInvestigation,
  getActiveInvestigation,
  getInvestigations,
  investigationsKey,
  removeInvestigationPage,
  resetInvestigationsCache,
  setActiveInvestigation,
  setInvestigationNotes,
  setInvestigationsClock,
  startInvestigation,
  useActiveInvestigationPages,
  useInvestigations
} from "@/lib/investigations";
import { strategyDraftOwner } from "@/lib/strategy-draft-storage";

const OWNER = strategyDraftOwner("alice", "company-a")!;
const STORAGE_KEY = investigationsKey(OWNER);
const breakPage = { route: "/accounting/reconciliation?reconciliationBreak=brk-1", label: "Reconciliation" };

function stored() {
  return JSON.parse(localStorage.getItem(STORAGE_KEY) ?? "null") as {
    investigations: { id: string; question: string; pages: { route: string }[]; notes: string }[];
    activeId: string | null;
  };
}

describe("investigations", () => {
  beforeEach(() => {
    localStorage.clear();
    resetInvestigationsCache();
    setInvestigationsClock(() => new Date("2026-12-24T10:00:00Z"));
  });
  afterEach(() => {
    vi.restoreAllMocks();
    localStorage.clear();
    resetInvestigationsCache();
    setInvestigationsClock(null);
  });

  it("starts an active investigation with its first page and survives a reload", () => {
    const created = startInvestigation(OWNER, "  Why does the AAPL mark differ?  ", breakPage);
    expect(created?.question).toBe("Why does the AAPL mark differ?");
    expect(created?.pages).toEqual([{ ...breakPage, addedAt: "2026-12-24T10:00:00.000Z" }]);

    resetInvestigationsCache();
    const active = getActiveInvestigation(getInvestigations(OWNER));
    expect(active?.id).toBe(created?.id);
    expect(active?.pages[0]?.route).toBe(breakPage.route);
  });

  it("refuses an empty question", () => {
    expect(startInvestigation(OWNER, "   ")).toBeNull();
    expect(localStorage.getItem(STORAGE_KEY)).toBeNull();
  });

  it("refuses to start beyond the limit instead of dropping an older investigation", () => {
    for (let index = 0; index < INVESTIGATION_LIMIT; index += 1) {
      expect(startInvestigation(OWNER, `Question ${index}`)).not.toBeNull();
    }
    expect(startInvestigation(OWNER, "One more")).toBeNull();
    expect(stored().investigations).toHaveLength(INVESTIGATION_LIMIT);
  });

  it("adds each route once, in the order added, and reports a full investigation", () => {
    const created = startInvestigation(OWNER, "Close blocker")!;
    expect(addInvestigationPage(OWNER, created.id, breakPage)).toBe("added");
    expect(addInvestigationPage(OWNER, created.id, breakPage)).toBe("already-present");
    expect(addInvestigationPage(OWNER, created.id, { route: "not-a-route", label: "X" })).toBe("invalid");
    expect(addInvestigationPage(OWNER, "missing", breakPage)).toBe("not-found");
    for (let index = 1; index < INVESTIGATION_PAGE_LIMIT; index += 1) {
      expect(addInvestigationPage(OWNER, created.id, { route: `/data/quotes?symbol=S${index}`, label: `Quotes ${index}` })).toBe("added");
    }
    expect(addInvestigationPage(OWNER, created.id, { route: "/trading", label: "Trading" })).toBe("full");
    expect(stored().investigations[0]?.pages[0]?.route).toBe(breakPage.route);
  });

  it("removes pages, keeps notes, and closes without touching other investigations", () => {
    const first = startInvestigation(OWNER, "First", breakPage)!;
    const second = startInvestigation(OWNER, "Second")!;
    setActiveInvestigation(OWNER, first.id);
    removeInvestigationPage(OWNER, first.id, breakPage.route);
    setInvestigationNotes(OWNER, first.id, "Provider B reported late.");
    expect(getActiveInvestigation(getInvestigations(OWNER))?.pages).toEqual([]);
    expect(getActiveInvestigation(getInvestigations(OWNER))?.notes).toBe("Provider B reported late.");

    deleteInvestigation(OWNER, first.id);
    expect(getActiveInvestigation(getInvestigations(OWNER))).toBeNull();
    expect(stored().investigations.map((item) => item.id)).toEqual([second.id]);
  });

  it("ignores malformed stored entries and an unknown active id", () => {
    localStorage.setItem(STORAGE_KEY, JSON.stringify({
      investigations: [
        { id: "a", question: "Kept", pages: [{ route: "/trading", label: "Trading", addedAt: "x" }, { route: "http://evil", label: "x", addedAt: "x" }] },
        { id: "b", question: "" },
        "junk"
      ],
      activeId: "missing"
    }));
    resetInvestigationsCache();
    setActiveInvestigation(OWNER, "a");
    const active = getActiveInvestigation(getInvestigations(OWNER));
    expect(active?.question).toBe("Kept");
    expect(active?.pages.map((page) => page.route)).toEqual(["/trading"]);
  });

  it("keeps working when storage throws", () => {
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => { throw new Error("quota"); });
    vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => { throw new Error("blocked"); });
    resetInvestigationsCache();
    const created = startInvestigation(OWNER, "Session only", breakPage);
    expect(created).not.toBeNull();
    expect(getActiveInvestigation(getInvestigations(OWNER))?.id).toBe(created?.id);
  });

  it("reports a change the browser refused to store until a later write succeeds", () => {
    const created = startInvestigation(OWNER, "Mine")!;
    expect(areInvestigationsUnsaved(OWNER)).toBe(false);
    const setItem = vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => { throw new Error("quota"); });
    setInvestigationNotes(OWNER, created.id, "Lost on reload");
    expect(areInvestigationsUnsaved(OWNER)).toBe(true);

    setItem.mockRestore();
    addInvestigationPage(OWNER, created.id, breakPage);
    expect(areInvestigationsUnsaved(OWNER)).toBe(false);
    expect(stored().investigations[0]).toMatchObject({ notes: "Lost on reload", pages: [{ route: breakPage.route }] });
  });

  /** Another tab writes the whole store without this module knowing. */
  function otherTabStores(change: (state: ReturnType<typeof stored>) => void) {
    const state = stored();
    change(state);
    localStorage.setItem(STORAGE_KEY, JSON.stringify(state));
  }

  it("keeps what another tab saved when this tab writes afterwards", () => {
    const mine = startInvestigation(OWNER, "Mine")!;
    otherTabStores((state) => { state.investigations.push({ id: "other", question: "Theirs", pages: [], notes: "Kept" }); });

    setInvestigationNotes(OWNER, mine.id, "Written here");

    expect(stored().investigations.map((item) => [item.question, item.notes])).toEqual([["Mine", "Written here"], ["Theirs", "Kept"]]);
  });

  it("shows another tab's changes when the browser reports them", () => {
    const mine = startInvestigation(OWNER, "Mine")!;
    const { result } = renderHook(() => useInvestigations(OWNER));
    otherTabStores((state) => { state.investigations[0]!.notes = "From the other tab"; });
    act(() => { window.dispatchEvent(new StorageEvent("storage", { key: STORAGE_KEY })); });
    expect(result.current.investigations.find((item) => item.id === mine.id)?.notes).toBe("From the other tab");

    localStorage.clear();
    act(() => { window.dispatchEvent(new StorageEvent("storage", { key: null })); });
    expect(result.current.investigations).toEqual([]);
  });

  it("never shows one operator or company another's investigations", () => {
    startInvestigation(OWNER, "Private question", breakPage);
    for (const other of [strategyDraftOwner("bob", "company-a"), strategyDraftOwner("alice", "company-b")]) {
      expect(getInvestigations(other)).toEqual({ investigations: [], activeId: null });
      startInvestigation(other, "Someone else's question");
    }
    expect(getInvestigations(OWNER).investigations.map((item) => item.question)).toEqual(["Private question"]);
  });

  it("stores nothing without a signed-in operator and drops it once someone signs in", () => {
    const { result, rerender } = renderHook(({ owner }) => useInvestigations(owner), { initialProps: { owner: null as string | null } });
    act(() => { startInvestigation(null, "Unsigned"); });
    expect(result.current.investigations).toHaveLength(1);
    expect(localStorage).toHaveLength(0);

    rerender({ owner: OWNER });
    expect(result.current.investigations).toEqual([]);
    rerender({ owner: null });
    expect(result.current.investigations).toEqual([]);
  });

  it("keeps the list order when notes are saved", () => {
    const first = startInvestigation(OWNER, "First")!;
    const second = startInvestigation(OWNER, "Second")!;
    setInvestigationNotes(OWNER, first.id, "A note");
    expect(stored().investigations.map((item) => item.id)).toEqual([second.id, first.id]);
  });

  it("does not re-render the shell's view while notes are typed", () => {
    const created = startInvestigation(OWNER, "Mine", breakPage)!;
    const { result } = renderHook(() => useActiveInvestigationPages(OWNER));
    const before = result.current;
    act(() => { setInvestigationNotes(OWNER, created.id, "typing"); });
    expect(result.current).toBe(before);
    act(() => { addInvestigationPage(OWNER, created.id, { route: "/trading", label: "Trading" }); });
    expect(result.current?.pages).toHaveLength(2);
  });
});
