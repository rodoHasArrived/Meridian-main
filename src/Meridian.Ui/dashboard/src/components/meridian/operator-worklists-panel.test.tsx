import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { actionLabelForOperatorWorkItem, routeForOperatorWorkItem } from "@/app-shell.workflow-routing";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  createOperatorWorklist,
  deleteOperatorWorklist,
  getOperatorWorklistItems,
  getOperatorWorklists,
  previewOperatorWorklist,
  updateOperatorWorklist
} from "@/lib/api/operator-worklists.api";
import { OperatorWorklistsPanel } from "@/components/meridian/operator-worklists-panel";
import {
  SELECTED_WORKLIST_STORAGE_KEY,
  criteriaFromDraft,
  draftFromWorklist,
  validateDraft
} from "@/components/meridian/operator-worklists-panel.form";
import type { OperatorWorklist, OperatorWorklistCatalog, OperatorWorklistResult } from "@/types/operator-worklists";

vi.mock("@/lib/api/operator-worklists.api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/api/operator-worklists.api")>();
  return {
    ...actual,
    getOperatorWorklists: vi.fn(),
    getOperatorWorklistItems: vi.fn(),
    createOperatorWorklist: vi.fn(),
    updateOperatorWorklist: vi.fn(),
    deleteOperatorWorklist: vi.fn(),
    previewOperatorWorklist: vi.fn()
  };
});

const options: OperatorWorklistCatalog["options"] = {
  kinds: ["ReconciliationBreak", "LedgerPeriodClose", "PromotionReview"],
  tones: ["Info", "Success", "Warning", "Critical"],
  sorts: ["Priority", "Newest", "Oldest"],
  maxWorklists: 25,
  maxAgeHoursLimit: 2160,
  maxTextLength: 100,
  authority: "Personal view over the inbox your permissions admit."
};

const builtIn: OperatorWorklist = {
  worklistId: "builtin-needs-attention", name: "Needs attention", description: "Critical and warning items.",
  criteria: { kinds: [], minimumTone: "Warning", workspaces: [], sort: "Priority" },
  revision: 0, schemaVersion: 1, isBuiltIn: true, createdAt: null, updatedAt: null, compatibility: []
};

const mine: OperatorWorklist = {
  worklistId: "wl-desk", name: "Desk breaks", description: null,
  criteria: { kinds: ["ReconciliationBreak"], minimumTone: null, workspaces: ["Accounting"], maxAgeHours: 48, sort: "Oldest" },
  revision: 3, schemaVersion: 1, isBuiltIn: false, createdAt: "2026-12-01T09:00:00Z", updatedAt: "2026-12-10T09:00:00Z",
  compatibility: []
};

function result(worklist: OperatorWorklist, overrides: Partial<OperatorWorklistResult> = {}): OperatorWorklistResult {
  return {
    worklistId: worklist.worklistId, name: worklist.name, revision: worklist.revision, asOf: "2026-12-14T09:00:00Z",
    items: [{
      workItemId: "break-1", kind: "ReconciliationBreak", label: "Cash break on fund A", detail: "Differs by 120.00",
      tone: "Critical", createdAt: "2026-12-14T08:00:00Z", runId: null, fundAccountId: null, auditReference: null,
      workspace: "Accounting", targetRoute: "/accounting/reconciliation"
    }],
    visibleInboxCount: 4, matchedCount: 1,
    criteria: [{ criterion: "Kinds", description: "Kind is ReconciliationBreak", excludedCount: 3 }],
    compatibility: [], authority: options.authority, ...overrides
  };
}

function renderPanel(refreshKey: string | null = null) {
  return render(<MemoryRouter><OperatorWorklistsPanel fundAccountId="fund-1" refreshKey={refreshKey} /></MemoryRouter>);
}

beforeEach(() => {
  vi.resetAllMocks();
  window.localStorage.clear();
  vi.mocked(getOperatorWorklists).mockResolvedValue({ worklists: [builtIn, mine], options });
  vi.mocked(getOperatorWorklistItems).mockImplementation(async (worklistId) =>
    result(worklistId === mine.worklistId ? mine : builtIn));
});

describe("OperatorWorklistsPanel", () => {
  it("applies the default worklist for the scoped account and explains the narrowing", async () => {
    renderPanel();

    expect(await screen.findByText("Showing 1 of 4 visible inbox items.")).toBeVisible();
    expect(getOperatorWorklistItems).toHaveBeenCalledWith("builtin-needs-attention", "fund-1", expect.anything());
    expect(screen.getByText("Kind is ReconciliationBreak (−3)")).toBeVisible();
    const item = result(builtIn).items[0]!;
    expect(within(screen.getByRole("list", { name: "Worklist items" })).getByRole("link", { name: actionLabelForOperatorWorkItem(item) }))
      .toHaveAttribute("href", routeForOperatorWorkItem(item));
    // Built-ins are read-only: no Edit or Delete.
    expect(screen.queryByRole("button", { name: "Edit" })).toBeNull();
  });

  it("restores the remembered worklist after a reload", async () => {
    window.localStorage.setItem(SELECTED_WORKLIST_STORAGE_KEY, "wl-desk");
    renderPanel();

    await waitFor(() => expect(getOperatorWorklistItems).toHaveBeenCalledWith("wl-desk", "fund-1", expect.anything()));
    expect(await screen.findByText(/Revision 3/)).toBeVisible();
  });

  it("falls back explicitly when the remembered worklist was deleted", async () => {
    window.localStorage.setItem(SELECTED_WORKLIST_STORAGE_KEY, "wl-gone");
    renderPanel();

    expect(await screen.findByText("Your last worklist no longer exists. Showing Needs attention.")).toBeVisible();
    await waitFor(() => expect(getOperatorWorklistItems).toHaveBeenCalledWith("builtin-needs-attention", "fund-1", expect.anything()));
  });

  it("previews without saving and then saves a copy of a built-in", async () => {
    vi.mocked(previewOperatorWorklist).mockResolvedValue(result(builtIn, { matchedCount: 2 }));
    vi.mocked(createOperatorWorklist).mockResolvedValue({ ...mine, worklistId: "wl-new", name: "Needs attention (copy)", revision: 1 });
    renderPanel();
    await screen.findByText("Showing 1 of 4 visible inbox items.");

    fireEvent.click(screen.getByRole("button", { name: "Save a copy" }));
    const form = screen.getByRole("form", { name: "New worklist" });
    fireEvent.click(within(form).getByRole("checkbox", { name: "Ledger period close" }));
    fireEvent.click(within(form).getByRole("button", { name: "Preview" }));

    expect(await within(form).findByText("Preview: 2 of 4 visible items match. Nothing was saved.")).toBeVisible();
    expect(previewOperatorWorklist).toHaveBeenCalledWith(
      expect.objectContaining({ kinds: ["LedgerPeriodClose"], minimumTone: "Warning" }), "fund-1");
    expect(createOperatorWorklist).not.toHaveBeenCalled();

    fireEvent.click(within(form).getByRole("button", { name: "Save worklist" }));

    await waitFor(() => expect(createOperatorWorklist).toHaveBeenCalledWith(expect.objectContaining({
      name: "Needs attention (copy)", expectedRevision: null
    })));
    expect(await screen.findByText("Saved Needs attention (copy) (revision 1).")).toBeVisible();
    expect(window.localStorage.getItem(SELECTED_WORKLIST_STORAGE_KEY)).toBe("wl-new");
  });

  it("reports a revision conflict and reloads the latest revision", async () => {
    window.localStorage.setItem(SELECTED_WORKLIST_STORAGE_KEY, "wl-desk");
    vi.mocked(updateOperatorWorklist).mockRejectedValue(new ApiError({
      path: "/api/workstation/operator/worklists/wl-desk",
      status: 409,
      responseBody: JSON.stringify({ code: "stale_revision", message: "This worklist changed to revision 4 since you loaded it. Reload before saving.", currentRevision: 4 })
    }));
    renderPanel();
    await screen.findByText(/Revision 3/);

    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    const form = screen.getByRole("form", { name: "Edit Desk breaks" });
    fireEvent.click(within(form).getByRole("button", { name: "Save revision 4" }));

    expect(await within(form).findByText(/changed to revision 4/)).toBeVisible();
    expect(updateOperatorWorklist).toHaveBeenCalledWith("wl-desk", expect.objectContaining({ expectedRevision: 3 }));

    vi.mocked(getOperatorWorklists).mockResolvedValue({ worklists: [builtIn, { ...mine, revision: 4, name: "Desk breaks" }], options });
    fireEvent.click(within(form).getByRole("button", { name: "Reload latest" }));
    expect(await screen.findByText("Reloaded revision 4. Reapply your change and save.")).toBeVisible();
    expect(screen.getByRole("button", { name: "Save revision 5" })).toBeVisible();
  });

  it("shows compatibility notices for parts of a retained worklist this host cannot apply", async () => {
    window.localStorage.setItem(SELECTED_WORKLIST_STORAGE_KEY, "wl-desk");
    vi.mocked(getOperatorWorklistItems).mockResolvedValue(result(mine, {
      matchedCount: 0, items: [],
      compatibility: [{ field: "kinds", value: "ManualJournalApproval", outcome: "KindRetired", detail: "Kind 'ManualJournalApproval' no longer exists on this host, so it matches no items." }]
    }));
    renderPanel();

    const notes = await screen.findByRole("note", { name: "Compatibility notices" });
    expect(within(notes).getByText(/ManualJournalApproval/)).toBeVisible();
    expect(screen.getByText("No visible inbox items match this worklist.")).toBeVisible();
  });

  it("deletes with the revision it read and returns to the default worklist", async () => {
    window.localStorage.setItem(SELECTED_WORKLIST_STORAGE_KEY, "wl-desk");
    vi.mocked(deleteOperatorWorklist).mockResolvedValue(null);
    renderPanel();
    await screen.findByText(/Revision 3/);
    vi.mocked(getOperatorWorklists).mockResolvedValue({ worklists: [builtIn], options });

    fireEvent.click(screen.getByRole("button", { name: "Delete" }));

    expect(await screen.findByText("Deleted Desk breaks. Showing Needs attention.")).toBeVisible();
    expect(deleteOperatorWorklist).toHaveBeenCalledWith("wl-desk", 3);
  });

  it("opens items through workstation routes, never the raw API target", async () => {
    const apiTarget = { ...result(builtIn).items[0]!, targetRoute: "/api/workstation/reconciliation/break-queue" };
    vi.mocked(getOperatorWorklistItems).mockResolvedValue(result(builtIn, { items: [apiTarget] }));
    renderPanel();

    const link = await within(await screen.findByRole("list", { name: "Worklist items" }))
      .findByRole("link", { name: actionLabelForOperatorWorkItem(apiTarget) });
    expect(link.getAttribute("href")).not.toContain("/api/");
    expect(link).toHaveAttribute("href", routeForOperatorWorkItem(apiTarget));
  });

  it("reloads the worklist when the console refreshes its inbox", async () => {
    const view = renderPanel("2026-12-14T09:00:00Z");
    await screen.findByText("Showing 1 of 4 visible inbox items.");
    const calls = vi.mocked(getOperatorWorklistItems).mock.calls.length;

    view.rerender(<MemoryRouter><OperatorWorklistsPanel fundAccountId="fund-1" refreshKey="2026-12-14T09:05:00Z" /></MemoryRouter>);

    await waitFor(() => expect(vi.mocked(getOperatorWorklistItems).mock.calls.length).toBe(calls + 1));
  });

  it("lets the operator clear a retired kind so a retained worklist can be saved", async () => {
    const legacy: OperatorWorklist = {
      ...mine,
      criteria: { ...mine.criteria, kinds: ["ReconciliationBreak", "ManualJournalApproval"] },
      compatibility: [{ field: "kinds", value: "ManualJournalApproval", outcome: "KindRetired", detail: "Retired." }]
    };
    vi.mocked(getOperatorWorklists).mockResolvedValue({ worklists: [builtIn, legacy], options });
    vi.mocked(updateOperatorWorklist).mockResolvedValue({ ...legacy, revision: 4, compatibility: [] });
    window.localStorage.setItem(SELECTED_WORKLIST_STORAGE_KEY, "wl-desk");
    renderPanel();
    await screen.findByText(/Revision 3/);

    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    const form = screen.getByRole("form", { name: "Edit Desk breaks" });
    const retired = within(form).getByRole("checkbox", { name: /Manual journal approval \(retired; clear to save\)/ });
    expect(retired).toBeChecked();
    fireEvent.click(retired);
    expect(within(form).queryByRole("checkbox", { name: /retired/ })).toBeNull();
    fireEvent.click(within(form).getByRole("button", { name: "Save revision 4" }));

    await waitFor(() => expect(updateOperatorWorklist).toHaveBeenCalledWith("wl-desk", expect.objectContaining({
      criteria: expect.objectContaining({ kinds: ["ReconciliationBreak"] })
    })));
  });

  it("reloads definitions with the inbox so an edit or delete made elsewhere shows", async () => {
    window.localStorage.setItem(SELECTED_WORKLIST_STORAGE_KEY, "wl-desk");
    const view = renderPanel("t1");
    await screen.findByText(/Revision 3/);

    vi.mocked(getOperatorWorklists).mockResolvedValue({ worklists: [builtIn, { ...mine, revision: 4 }], options });
    view.rerender(<MemoryRouter><OperatorWorklistsPanel fundAccountId="fund-1" refreshKey="t2" /></MemoryRouter>);
    expect(await screen.findByText(/Revision 4/)).toBeVisible();

    vi.mocked(getOperatorWorklists).mockResolvedValue({ worklists: [builtIn], options });
    view.rerender(<MemoryRouter><OperatorWorklistsPanel fundAccountId="fund-1" refreshKey="t3" /></MemoryRouter>);
    expect(await screen.findByText("Your last worklist no longer exists. Showing Needs attention.")).toBeVisible();
  });

  it("falls back when the selected worklist answers not_found", async () => {
    window.localStorage.setItem(SELECTED_WORKLIST_STORAGE_KEY, "wl-desk");
    vi.mocked(getOperatorWorklistItems).mockImplementation(async (worklistId) => {
      if (worklistId === "wl-desk") {
        throw new ApiError({ path: "/items", status: 404, responseBody: JSON.stringify({ code: "not_found", message: "This worklist no longer exists." }) });
      }
      return result(builtIn);
    });
    vi.mocked(getOperatorWorklists)
      .mockResolvedValueOnce({ worklists: [builtIn, mine], options })
      .mockResolvedValue({ worklists: [builtIn], options });
    renderPanel();

    expect(await screen.findByText("Your last worklist no longer exists. Showing Needs attention.")).toBeVisible();
    expect(getOperatorWorklists).toHaveBeenCalledTimes(2);
  });

  it("drops results and ignores a preview from the previous account when the scope changes", async () => {
    let answerPreview: (value: OperatorWorklistResult) => void = () => {};
    vi.mocked(previewOperatorWorklist).mockImplementation(() => new Promise((resolve) => { answerPreview = resolve; }));
    let answerItems: (value: OperatorWorklistResult) => void = () => {};
    const view = renderPanel();
    await screen.findByText("Showing 1 of 4 visible inbox items.");

    fireEvent.click(screen.getByRole("button", { name: "New worklist" }));
    const form = screen.getByRole("form", { name: "New worklist" });
    fireEvent.click(within(form).getByRole("button", { name: "Preview" }));
    vi.mocked(getOperatorWorklistItems).mockImplementation(() => new Promise((resolve) => { answerItems = resolve; }));

    view.rerender(<MemoryRouter><OperatorWorklistsPanel fundAccountId="fund-2" /></MemoryRouter>);

    await waitFor(() => expect(screen.queryByText("Showing 1 of 4 visible inbox items.")).toBeNull());
    answerPreview(result(builtIn, { matchedCount: 9 }));
    await waitFor(() => expect(previewOperatorWorklist).toHaveBeenCalledWith(expect.anything(), "fund-1"));
    expect(screen.queryByText(/Preview: 9 of/)).toBeNull();

    answerItems(result(builtIn, { visibleInboxCount: 7 }));
    expect(await screen.findByText("Showing 1 of 7 visible inbox items.")).toBeVisible();
    expect(getOperatorWorklistItems).toHaveBeenLastCalledWith("builtin-needs-attention", "fund-2", expect.anything());
  });

  it("hides the previous worklist's items while another worklist loads", async () => {
    renderPanel();
    await screen.findByText("Showing 1 of 4 visible inbox items.");
    vi.mocked(getOperatorWorklistItems).mockImplementation(() => new Promise(() => {}));

    fireEvent.change(screen.getByRole("combobox", { name: "Worklist" }), { target: { value: "wl-desk" } });

    await waitFor(() => expect(screen.queryByText("Showing 1 of 4 visible inbox items.")).toBeNull());
    expect(screen.queryByRole("list", { name: "Worklist items" })).toBeNull();
  });

  it("keeps the draft and conflict recovery when reloading the latest revision fails", async () => {
    window.localStorage.setItem(SELECTED_WORKLIST_STORAGE_KEY, "wl-desk");
    vi.mocked(updateOperatorWorklist).mockRejectedValue(new ApiError({
      path: "/api/workstation/operator/worklists/wl-desk", status: 409,
      responseBody: JSON.stringify({ code: "stale_revision", message: "This worklist changed to revision 4 since you loaded it. Reload before saving.", currentRevision: 4 })
    }));
    renderPanel();
    await screen.findByText(/Revision 3/);
    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    const form = screen.getByRole("form", { name: "Edit Desk breaks" });
    fireEvent.change(within(form).getByRole("textbox", { name: "Mentions" }), { target: { value: "November" } });
    fireEvent.click(within(form).getByRole("button", { name: "Save revision 4" }));
    await within(form).findByText(/changed to revision 4/);

    vi.mocked(getOperatorWorklists).mockRejectedValue(new Error("network down"));
    fireEvent.click(within(form).getByRole("button", { name: "Reload latest" }));

    expect(await within(form).findByText(/latest revision could not be loaded/)).toBeVisible();
    expect(screen.getByRole("form", { name: "Edit Desk breaks" })).toBeVisible();
    expect(within(form).getByRole("textbox", { name: "Mentions" })).toHaveValue("November");
    expect(screen.queryByText("This worklist was deleted elsewhere.")).toBeNull();
  });

  it("clears a preview when the criteria change and ignores one answering older criteria", async () => {
    let answer: (value: OperatorWorklistResult) => void = () => {};
    vi.mocked(previewOperatorWorklist).mockResolvedValueOnce(result(builtIn, { matchedCount: 2 }));
    renderPanel();
    await screen.findByText("Showing 1 of 4 visible inbox items.");
    fireEvent.click(screen.getByRole("button", { name: "New worklist" }));
    const form = screen.getByRole("form", { name: "New worklist" });

    fireEvent.click(within(form).getByRole("button", { name: "Preview" }));
    expect(await within(form).findByText(/Preview: 2 of 4/)).toBeVisible();
    fireEvent.click(within(form).getByRole("checkbox", { name: "Promotion review" }));
    expect(within(form).queryByText(/Preview: 2 of 4/)).toBeNull();

    // While a preview is pending the criteria cannot change, so its answer matches what is shown.
    vi.mocked(previewOperatorWorklist).mockImplementationOnce(() => new Promise((resolve) => { answer = resolve; }));
    fireEvent.click(within(form).getByRole("button", { name: "Preview" }));
    expect(within(form).getByRole("checkbox", { name: "Ledger period close" })).toBeDisabled();
    answer(result(builtIn, { matchedCount: 3 }));
    expect(await within(form).findByText(/Preview: 3 of 4/)).toBeVisible();
    expect(within(form).getByRole("checkbox", { name: "Ledger period close" })).toBeEnabled();
  });

  it("locks the draft while a save is pending so no edit is silently dropped", async () => {
    let finish: (value: OperatorWorklist) => void = () => {};
    vi.mocked(createOperatorWorklist).mockImplementation(() => new Promise((resolve) => { finish = resolve; }));
    renderPanel();
    await screen.findByText("Showing 1 of 4 visible inbox items.");
    fireEvent.click(screen.getByRole("button", { name: "New worklist" }));
    const form = screen.getByRole("form", { name: "New worklist" });
    fireEvent.change(within(form).getByRole("textbox", { name: "Name" }), { target: { value: "Desk" } });

    fireEvent.click(within(form).getByRole("button", { name: "Save worklist" }));

    expect(within(form).getByRole("textbox", { name: "Name" })).toBeDisabled();
    expect(within(form).getByRole("checkbox", { name: "Promotion review" })).toBeDisabled();
    finish({ ...mine, worklistId: "wl-new", name: "Desk", revision: 1 });
    expect(await screen.findByText("Saved Desk (revision 1).")).toBeVisible();
  });
});

describe("operator worklist form helpers", () => {
  it("round-trips a definition into criteria", () => {
    expect(criteriaFromDraft(draftFromWorklist(mine, false))).toEqual({
      kinds: ["ReconciliationBreak"], minimumTone: null, workspaces: ["Accounting"], textContains: null, maxAgeHours: 48, sort: "Oldest"
    });
  });

  it("refuses an age outside the host's range before sending", () => {
    const draft = { ...draftFromWorklist(mine, false), maxAgeHours: "0" };
    expect(validateDraft(draft, options, true)).toBe("Maximum age must be a whole number of hours from 1 to 2160.");
    expect(validateDraft({ ...draft, maxAgeHours: "1.5" }, options, true)).toMatch(/whole number/);
    expect(validateDraft({ ...draft, maxAgeHours: "24", name: " " }, options, true)).toBe("Name the worklist.");
  });
});
