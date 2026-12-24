import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { useState } from "react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { InvestigationsDialog } from "@/components/meridian/investigations-dialog";
import { ApiError } from "@/lib/api-errors";
import {
  getActiveInvestigation,
  getInvestigations,
  resetInvestigationsCache,
  setActiveInvestigation,
  startInvestigation
} from "@/lib/investigations";
import { useInvestigationsSource } from "@/lib/investigations-source";
import type { HostInvestigation, InvestigationFreshness } from "@/types/investigations";

const api = vi.hoisted(() => ({
  listInvestigations: vi.fn(),
  createInvestigation: vi.fn(),
  updateInvestigation: vi.fn(),
  deleteInvestigationOnHost: vi.fn(),
  addInvestigationPageOnHost: vi.fn(),
  removeInvestigationPageOnHost: vi.fn(),
  getInvestigationFreshness: vi.fn()
}));

vi.mock("@/lib/api/investigations.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/investigations.api")>()),
  ...api
}));

const OWNER = '["alice","company-a"]';
const active = () => getActiveInvestigation(getInvestigations(OWNER));
const currentPage = { route: "/accounting/reconciliation?reconciliationBreak=brk-1", label: "Reconciliation" };
const unsupported = new ApiError({ path: "/api/workstation/operator/investigations", status: 501 });

function Harness({ page = currentPage, owner = OWNER, controlled = false }: {
  page?: typeof currentPage | null; owner?: string | null; controlled?: boolean;
}) {
  const source = useInvestigationsSource(owner);
  const [open, setOpen] = useState(true);
  return <InvestigationsDialog open={controlled ? open : true} onOpenChange={controlled ? setOpen : vi.fn()} currentPage={page} source={source} />;
}

function renderDialog(page: typeof currentPage | null = currentPage, owner: string | null = OWNER, controlled = false) {
  return render(<MemoryRouter><Harness page={page} owner={owner} controlled={controlled} /></MemoryRouter>);
}

function hostInvestigation(overrides: Partial<HostInvestigation> = {}): HostInvestigation {
  return {
    investigationId: "inv-1",
    question: "Why is break brk-1 open?",
    notes: "",
    revision: 1,
    createdAt: "2026-12-24T10:00:00Z",
    updatedAt: "2026-12-24T10:00:00Z",
    pages: [{ ...currentPage, addedAt: "2026-12-24T10:00:00Z", record: { recordType: "ReconciliationCase", recordId: "brk-1" }, fingerprint: "v1|Open" }],
    ...overrides
  };
}

function hostFreshness(pages: InvestigationFreshness["pages"] = []): InvestigationFreshness {
  return { investigationId: "inv-1", revision: 1, checkedAt: "2026-12-24T11:00:00Z", pages };
}

describe("InvestigationsDialog", () => {
  beforeEach(() => {
    localStorage.clear();
    resetInvestigationsCache();
    Object.values(api).forEach((mock) => mock.mockReset());
  });
  afterEach(() => { vi.restoreAllMocks(); localStorage.clear(); resetInvestigationsCache(); });

  describe("on a host that does not keep investigations", () => {
    // A function returned from beforeEach runs as teardown, so this hook must not return the mock.
    beforeEach(() => {
      api.listInvestigations.mockRejectedValue(unsupported);
    });

    it("says it is personal, kept in this browser, and that reopened pages show current records", async () => {
      renderDialog();
      expect(await screen.findByText(/Saved in this browser for you only, because this host does not keep investigations/)).toBeTruthy();
      expect(screen.getByText(/shows the record as it is now/)).toBeTruthy();
      expect(screen.getByText(/No investigations yet/)).toBeTruthy();
    });

    it("starts an investigation with the current page and lists it for reopening", async () => {
      renderDialog();
      await screen.findByText(/Saved in this browser/);
      fireEvent.change(screen.getByLabelText("Question"), { target: { value: "Why is break brk-1 open?" } });
      fireEvent.click(screen.getByRole("button", { name: "Start" }));

      expect((await screen.findByRole("status")).textContent).toContain("with Reconciliation as its first page");
      expect(screen.getByRole("link", { name: /Reopen Reconciliation, added/ }).getAttribute("href")).toBe(currentPage.route);
      expect(active()?.question).toBe("Why is break brk-1 open?");
      expect(api.createInvestigation).not.toHaveBeenCalled();
    });

    it("asks for a question instead of starting an empty investigation", async () => {
      renderDialog();
      await screen.findByText(/Saved in this browser/);
      fireEvent.click(screen.getByRole("button", { name: "Start" }));
      expect((await screen.findByRole("status")).textContent).toBe("Enter the question you are investigating.");
      expect(active()).toBeNull();
    });

    it("adds the current page once and closes only after confirmation", async () => {
      startInvestigation(OWNER, "Mark difference");
      renderDialog();
      await screen.findByText(/Saved in this browser/);
      fireEvent.click(screen.getByRole("button", { name: "Add Reconciliation" }));
      expect((await screen.findByRole("status")).textContent).toBe("Added this page.");
      expect(active()?.pages).toHaveLength(1);
      expect((screen.getByRole("button", { name: /Add Reconciliation/ }) as HTMLButtonElement).disabled).toBe(true);

      fireEvent.click(screen.getByRole("button", { name: "Close investigation…" }));
      expect(active()).not.toBeNull();
      fireEvent.click(screen.getByRole("button", { name: "Confirm close" }));
      await waitFor(() => expect(active()).toBeNull());
      expect(screen.getByRole("status").textContent).toContain("No records were changed");
    });

    it.each([
      ["Escape", () => fireEvent.keyDown(document, { key: "Escape" })],
      ["a click outside", () => fireEvent.mouseDown(screen.getByRole("dialog").parentElement!)]
    ])("keeps typed notes when the dialog is closed with %s", async (_name, dismiss) => {
      startInvestigation(OWNER, "Mark difference");
      renderDialog(null, OWNER, true);
      await screen.findByText(/Saved in this browser/);
      fireEvent.change(screen.getByLabelText(/Your notes/), { target: { value: "Provider B reported late." } });
      dismiss();

      expect(screen.queryByRole("dialog")).toBeNull();
      resetInvestigationsCache();
      expect(active()?.notes).toBe("Provider B reported late.");
    });

    it("keeps each investigation's notes and list position while switching between them", async () => {
      const first = startInvestigation(OWNER, "First")!;
      startInvestigation(OWNER, "Second");
      setActiveInvestigation(OWNER, first.id);
      renderDialog();
      await screen.findByText(/Saved in this browser/);
      fireEvent.change(screen.getByLabelText(/Your notes/), { target: { value: "About the first" } });
      const rows = within(screen.getByRole("region", { name: "Your investigations" })).getAllByRole("button");
      expect(rows.map((row) => row.textContent)).toEqual(["Second", "First"]);

      fireEvent.click(rows[0]!);
      expect(screen.getByLabelText(/Your notes/)).toHaveValue("");
      fireEvent.click(rows[1]!);
      expect(screen.getByLabelText(/Your notes/)).toHaveValue("About the first");
    });

    it("says so when the browser refuses to store a change", async () => {
      startInvestigation(OWNER, "Mark difference");
      renderDialog();
      await screen.findByText(/Saved in this browser/);
      expect(screen.queryByRole("alert")).toBeNull();
      vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => { throw new Error("quota"); });
      fireEvent.change(screen.getByLabelText(/Your notes/), { target: { value: "Provider B reported late." } });

      expect(screen.getByRole("alert").textContent).toContain("Not saved");
      expect(screen.queryByText(/Saved in this browser for you only/)).toBeNull();
      expect(screen.getByLabelText(/Your notes/)).toHaveValue("Provider B reported late.");
    });

    it("says that nothing is saved when nobody is signed in", async () => {
      renderDialog(currentPage, null);
      expect(await screen.findByText(/You are not signed in, so these are not saved/)).toBeTruthy();
      expect(screen.queryByText(/Saved in this browser for you only/)).toBeNull();
    });
  });

  describe("on a host that keeps investigations", () => {
    it("shows that a page's record changed since it was added", async () => {
      api.listInvestigations.mockResolvedValue([hostInvestigation()]);
      api.getInvestigationFreshness.mockResolvedValue(hostFreshness([{ route: currentPage.route, status: "Changed",
        detail: "The record changed since the page was added (Resolved, v2 now).", capturedFingerprint: "v1|Open", currentFingerprint: "v2|Resolved" }]));
      localStorage.setItem(`meridian.workstation.investigations.host-active.v1:${OWNER}`, "inv-1");

      renderDialog();
      expect(await screen.findByText(/Saved on this host for you only/)).toBeTruthy();
      expect(await screen.findByText("Changed since added")).toBeTruthy();
      expect(screen.getByText(/1 page needs a second look/)).toBeTruthy();
      expect(screen.getByRole("link", { name: /Reopen Reconciliation, added .*, Changed since added/ })).toBeTruthy();
      expect(api.getInvestigationFreshness).toHaveBeenCalledWith("inv-1");
    });

    it("saves notes to the host once typing stops, and again when the dialog closes", async () => {
      api.listInvestigations.mockResolvedValue([hostInvestigation()]);
      api.getInvestigationFreshness.mockResolvedValue(hostFreshness());
      api.updateInvestigation.mockImplementation(async (_id: string, request: { notes?: string }) =>
        hostInvestigation({ revision: 2, notes: request.notes ?? "" }));
      localStorage.setItem(`meridian.workstation.investigations.host-active.v1:${OWNER}`, "inv-1");

      renderDialog(null, OWNER, true);
      const notes = await screen.findByLabelText(/Your notes/);
      fireEvent.change(notes, { target: { value: "Provider B reported late." } });
      expect(api.updateInvestigation).not.toHaveBeenCalled();
      await act(async () => { fireEvent.keyDown(document, { key: "Escape" }); });

      expect(api.updateInvestigation).toHaveBeenCalledWith("inv-1", { expectedRevision: 1, notes: "Provider B reported late." });
    });

    const staleRevision = (currentRevision: number) => new ApiError({
      path: "/api/workstation/operator/investigations/inv-1", status: 409,
      responseBody: JSON.stringify({ code: "stale_revision", message: `This investigation changed to revision ${currentRevision} since you loaded it.`, currentRevision })
    });

    /** A host that keeps one investigation and refuses any revision but the current one. */
    function keepOnHost(initial = hostInvestigation()) {
      const host = { item: initial };
      api.listInvestigations.mockImplementation(async () => [host.item]);
      api.getInvestigationFreshness.mockResolvedValue(hostFreshness());
      api.updateInvestigation.mockImplementation(async (_id: string, request: { expectedRevision: number; notes: string }) => {
        if (request.expectedRevision !== host.item.revision) throw staleRevision(host.item.revision);
        host.item = { ...host.item, revision: host.item.revision + 1, notes: request.notes };
        return host.item;
      });
      localStorage.setItem(`meridian.workstation.investigations.host-active.v1:${OWNER}`, "inv-1");
      return host;
    }

    it("saves notes typed while an earlier save is still running, one save at a time", async () => {
      const host = keepOnHost();
      const save = api.updateInvestigation.getMockImplementation()!;
      let answerFirst = () => {};
      api.updateInvestigation.mockImplementationOnce(async (id: string, request: { expectedRevision: number; notes: string }) => {
        await new Promise<void>((resolve) => { answerFirst = resolve; });
        return save(id, request);
      });

      renderDialog(null, OWNER, true);
      const notes = await screen.findByLabelText(/Your notes/);
      fireEvent.change(notes, { target: { value: "First" } });
      await waitFor(() => expect(api.updateInvestigation).toHaveBeenCalledTimes(1), { timeout: 2000 });
      fireEvent.change(notes, { target: { value: "First and second" } });
      await act(async () => { fireEvent.keyDown(document, { key: "Escape" }); });
      expect(api.updateInvestigation).toHaveBeenCalledTimes(1);
      await act(async () => { answerFirst(); });

      await waitFor(() => expect(host.item.notes).toBe("First and second"));
      expect(api.updateInvestigation.mock.calls.map(([, request]) => request.expectedRevision)).toEqual([1, 2]);
    });

    it("reads the investigation again and resends the notes when another tab changed it", async () => {
      const host = keepOnHost();
      renderDialog(null, OWNER, true);
      const notes = await screen.findByLabelText(/Your notes/);
      host.item = { ...host.item, revision: 5, question: "Renamed elsewhere" };
      fireEvent.change(notes, { target: { value: "Provider B reported late." } });
      await act(async () => { fireEvent.keyDown(document, { key: "Escape" }); });

      await waitFor(() => expect(host.item.notes).toBe("Provider B reported late."));
      expect(host.item).toMatchObject({ revision: 6, question: "Renamed elsewhere" });
    });

    it("keeps notes the host could not save and sends them again when the dialog reopens", async () => {
      const host = keepOnHost();
      api.updateInvestigation.mockRejectedValueOnce(new ApiError({ path: "/api/workstation/operator/investigations/inv-1", status: 503 }));
      function Reopenable() {
        const source = useInvestigationsSource(OWNER);
        const [open, setOpen] = useState(true);
        return <><button type="button" onClick={() => setOpen(true)}>Reopen</button>
          <InvestigationsDialog open={open} onOpenChange={setOpen} currentPage={null} source={source} /></>;
      }
      render(<MemoryRouter><Reopenable /></MemoryRouter>);
      fireEvent.change(await screen.findByLabelText(/Your notes/), { target: { value: "Provider B reported late." } });
      await act(async () => { fireEvent.keyDown(document, { key: "Escape" }); });
      expect(host.item.notes).toBe("");

      await act(async () => { fireEvent.click(screen.getByRole("button", { name: "Reopen" })); });
      expect(screen.getByLabelText(/Your notes/)).toHaveValue("Provider B reported late.");
      await waitFor(() => expect(host.item.notes).toBe("Provider B reported late."));
    });

    it("sends unsaved notes when the dialog is removed from the page", async () => {
      const host = keepOnHost();
      const { unmount } = renderDialog(null);
      fireEvent.change(await screen.findByLabelText(/Your notes/), { target: { value: "Provider B reported late." } });
      await act(async () => { unmount(); });
      expect(host.item.notes).toBe("Provider B reported late.");
    });

    it("offers to move investigations kept only in this browser, and moves them", async () => {
      startInvestigation(OWNER, "Kept locally", { route: "/trading", label: "Trading" });
      api.listInvestigations.mockResolvedValue([]);
      api.createInvestigation.mockResolvedValue(hostInvestigation({ investigationId: "inv-9", question: "Kept locally", pages: [] }));

      renderDialog();
      expect(await screen.findByText(/1 investigation is still only in this browser/)).toBeTruthy();
      await act(async () => { fireEvent.click(screen.getByRole("button", { name: "Move to host" })); });

      expect(api.createInvestigation).toHaveBeenCalledWith("Kept locally", { route: "/trading", label: "Trading" });
      expect(await screen.findByText("Moved 1 investigation to the host.")).toBeTruthy();
      expect(screen.queryByText(/still only in this browser/)).toBeNull();
    });

    it("reports a host refusal instead of pretending the page was added", async () => {
      api.listInvestigations.mockResolvedValue([hostInvestigation({ pages: [] })]);
      api.getInvestigationFreshness.mockResolvedValue(hostFreshness());
      api.addInvestigationPageOnHost.mockRejectedValue(new ApiError({
        path: "/api/workstation/operator/investigations/inv-1/pages", status: 409,
        responseBody: JSON.stringify({ code: "stale_revision", message: "This investigation changed to revision 2 since you loaded it. Reload and try again.", currentRevision: 2 })
      }));
      localStorage.setItem(`meridian.workstation.investigations.host-active.v1:${OWNER}`, "inv-1");

      renderDialog();
      fireEvent.click(await screen.findByRole("button", { name: "Add Reconciliation" }));
      expect((await screen.findByRole("status")).textContent).toContain("changed to revision 2");
    });
  });
});
