import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { InvestigationsDialog } from "@/components/meridian/investigations-dialog";
import { ApiError } from "@/lib/api-errors";
import { getActiveInvestigation, resetInvestigationsCache, startInvestigation } from "@/lib/investigations";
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

const currentPage = { route: "/accounting/reconciliation?reconciliationBreak=brk-1", label: "Reconciliation" };

function Harness({ page = currentPage }: { page?: typeof currentPage | null }) {
  const source = useInvestigationsSource();
  return <InvestigationsDialog open onOpenChange={vi.fn()} currentPage={page} source={source} />;
}

function renderDialog(page: typeof currentPage | null = currentPage) {
  return render(<MemoryRouter><Harness page={page} /></MemoryRouter>);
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

const unsupported = new ApiError({ path: "/api/workstation/operator/investigations", status: 501 });

describe("InvestigationsDialog", () => {
  beforeEach(() => {
    localStorage.clear();
    resetInvestigationsCache();
    Object.values(api).forEach((mock) => mock.mockReset());
  });
  afterEach(() => { localStorage.clear(); resetInvestigationsCache(); });

  describe("on a host without investigations", () => {
    // A function returned from beforeEach runs as teardown, so this hook must not return the mock.
    beforeEach(() => {
      api.listInvestigations.mockRejectedValue(unsupported);
    });

    it("keeps them in this browser and says so", async () => {
      renderDialog();
      expect(await screen.findByText(/Saved in this browser for you only, because this host does not keep investigations/)).toBeTruthy();
      expect(screen.getByText(/shows the record as it is now/)).toBeTruthy();
      expect(screen.getByText(/No investigations yet/)).toBeTruthy();
    });

    it("starts one with the current page, adds it once and closes only after confirmation", async () => {
      renderDialog();
      await screen.findByText(/Saved in this browser/);
      fireEvent.change(screen.getByLabelText("Question"), { target: { value: "Why is break brk-1 open?" } });
      fireEvent.click(screen.getByRole("button", { name: "Start" }));
      expect((await screen.findByRole("status")).textContent).toContain("with Reconciliation as its first page");
      expect(screen.getByRole("link", { name: /Reopen Reconciliation, added/ }).getAttribute("href")).toBe(currentPage.route);
      expect((screen.getByRole("button", { name: /Add Reconciliation/ }) as HTMLButtonElement).disabled).toBe(true);

      fireEvent.click(screen.getByRole("button", { name: "Close investigation…" }));
      expect(getActiveInvestigation()).not.toBeNull();
      fireEvent.click(screen.getByRole("button", { name: "Confirm close" }));
      await waitFor(() => expect(getActiveInvestigation()).toBeNull());
      expect(screen.getByRole("status").textContent).toContain("No records were changed");
      expect(api.createInvestigation).not.toHaveBeenCalled();
    });

    it("asks for a question instead of starting an empty investigation", async () => {
      renderDialog();
      await screen.findByText(/Saved in this browser/);
      fireEvent.click(screen.getByRole("button", { name: "Start" }));
      expect((await screen.findByRole("status")).textContent).toBe("Enter the question you are investigating.");
    });
  });

  describe("on a host that keeps investigations", () => {
    it("shows that a page's record changed since it was added", async () => {
      api.listInvestigations.mockResolvedValue([hostInvestigation()]);
      const freshness: InvestigationFreshness = {
        investigationId: "inv-1", revision: 1, checkedAt: "2026-12-24T11:00:00Z",
        pages: [{ route: currentPage.route, status: "Changed", detail: "The record changed since the page was added (Resolved, v2 now).", capturedFingerprint: "v1|Open", currentFingerprint: "v2|Resolved" }]
      };
      api.getInvestigationFreshness.mockResolvedValue(freshness);
      localStorage.setItem("meridian.workstation.investigations.host-active.v1", "inv-1");

      renderDialog();
      expect(await screen.findByText(/Saved on this host for you only/)).toBeTruthy();
      expect(await screen.findByText("Changed since added")).toBeTruthy();
      expect(screen.getByText(/1 page needs a second look/)).toBeTruthy();
      expect(screen.getByRole("link", { name: /Reopen Reconciliation, added .*, Changed since added/ })).toBeTruthy();
      expect(api.getInvestigationFreshness).toHaveBeenCalledWith("inv-1");
    });

    it("offers to move investigations kept only in this browser, and moves pages and notes", async () => {
      startInvestigation("Kept locally", { route: "/trading", label: "Trading" });
      api.listInvestigations.mockResolvedValue([]);
      api.createInvestigation.mockResolvedValue(hostInvestigation({ investigationId: "inv-9", question: "Kept locally", pages: [] }));
      api.getInvestigationFreshness.mockResolvedValue({ investigationId: "inv-9", revision: 1, checkedAt: "2026-12-24T11:00:00Z", pages: [] });

      renderDialog();
      expect(await screen.findByText(/1 investigation is still only in this browser/)).toBeTruthy();
      await act(async () => { fireEvent.click(screen.getByRole("button", { name: "Move to host" })); });

      expect(api.createInvestigation).toHaveBeenCalledWith("Kept locally", { route: "/trading", label: "Trading" });
      expect(await screen.findByText("Moved 1 investigation to the host.")).toBeTruthy();
      expect(screen.queryByText(/still only in this browser/)).toBeNull();
    });

    it("reports a host refusal instead of pretending the page was added", async () => {
      api.listInvestigations.mockResolvedValue([hostInvestigation({ pages: [] })]);
      api.getInvestigationFreshness.mockResolvedValue({ investigationId: "inv-1", revision: 1, checkedAt: "2026-12-24T11:00:00Z", pages: [] });
      api.addInvestigationPageOnHost.mockRejectedValue(new ApiError({
        path: "/api/workstation/operator/investigations/inv-1/pages", status: 409,
        responseBody: JSON.stringify({ code: "stale_revision", message: "This investigation changed to revision 2 since you loaded it. Reload and try again.", currentRevision: 2 })
      }));
      localStorage.setItem("meridian.workstation.investigations.host-active.v1", "inv-1");

      renderDialog();
      fireEvent.click(await screen.findByRole("button", { name: "Add Reconciliation" }));
      expect((await screen.findByRole("status")).textContent).toContain("changed to revision 2");
    });
  });
});
