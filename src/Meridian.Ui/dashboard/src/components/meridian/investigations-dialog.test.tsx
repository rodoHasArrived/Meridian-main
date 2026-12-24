import { fireEvent, render, screen, within } from "@testing-library/react";
import { useState } from "react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { InvestigationsDialog } from "@/components/meridian/investigations-dialog";
import {
  getActiveInvestigation,
  getInvestigations,
  resetInvestigationsCache,
  setActiveInvestigation,
  startInvestigation
} from "@/lib/investigations";

const OWNER = '["alice","company-a"]';
const active = () => getActiveInvestigation(getInvestigations(OWNER));
const currentPage = { route: "/accounting/reconciliation?reconciliationBreak=brk-1", label: "Reconciliation" };

function renderDialog(page: typeof currentPage | null = currentPage, owner: string | null = OWNER) {
  return render(
    <MemoryRouter>
      <InvestigationsDialog owner={owner} open onOpenChange={vi.fn()} currentPage={page} />
    </MemoryRouter>
  );
}

describe("InvestigationsDialog", () => {
  beforeEach(() => { localStorage.clear(); resetInvestigationsCache(); });
  afterEach(() => { vi.restoreAllMocks(); localStorage.clear(); resetInvestigationsCache(); });

  it("says it is personal and that reopened pages show current records", () => {
    renderDialog();
    expect(screen.getByRole("dialog", { name: "Investigations" })).toBeTruthy();
    expect(screen.getByText(/Saved in this browser for you only/)).toBeTruthy();
    expect(screen.getByText(/shows the record as it is now/)).toBeTruthy();
    expect(screen.getByText(/No investigations yet/)).toBeTruthy();
  });

  it("starts an investigation with the current page and lists it for reopening", () => {
    renderDialog();
    fireEvent.change(screen.getByLabelText("Question"), { target: { value: "Why is break brk-1 open?" } });
    fireEvent.click(screen.getByRole("button", { name: "Start" }));

    expect(screen.getByRole("status").textContent).toContain("with Reconciliation as its first page");
    const reopen = screen.getByRole("link", { name: /Reopen Reconciliation, added/ });
    expect(reopen.getAttribute("href")).toBe(currentPage.route);
    expect(active()?.question).toBe("Why is break brk-1 open?");
  });

  it("asks for a question instead of starting an empty investigation", () => {
    renderDialog();
    fireEvent.click(screen.getByRole("button", { name: "Start" }));
    expect(screen.getByRole("status").textContent).toBe("Enter the question you are investigating.");
    expect(active()).toBeNull();
  });

  it("adds the current page once and closes only after confirmation", () => {
    startInvestigation(OWNER, "Mark difference");
    renderDialog();
    fireEvent.click(screen.getByRole("button", { name: "Add Reconciliation" }));
    expect(screen.getByRole("status").textContent).toBe("Added this page.");
    expect(active()?.pages).toHaveLength(1);
    expect((screen.getByRole("button", { name: /Add Reconciliation/ }) as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Close investigation…" }));
    expect(active()).not.toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Confirm close" }));
    expect(active()).toBeNull();
    expect(screen.getByRole("status").textContent).toContain("No records were changed");
  });

  it.each([
    ["Escape", () => fireEvent.keyDown(document, { key: "Escape" })],
    ["a click outside", () => fireEvent.mouseDown(screen.getByRole("dialog").parentElement!)]
  ])("keeps typed notes when the dialog is closed with %s", (_name, dismiss) => {
    startInvestigation(OWNER, "Mark difference");
    function Host() {
      const [open, setOpen] = useState(true);
      return <InvestigationsDialog owner={OWNER} open={open} onOpenChange={setOpen} currentPage={null} />;
    }
    render(<MemoryRouter><Host /></MemoryRouter>);
    fireEvent.change(screen.getByLabelText(/Your notes/), { target: { value: "Provider B reported late." } });
    dismiss();

    expect(screen.queryByRole("dialog")).toBeNull();
    resetInvestigationsCache();
    expect(active()?.notes).toBe("Provider B reported late.");
  });

  it("keeps each investigation's notes and list position while switching between them", () => {
    const first = startInvestigation(OWNER, "First")!;
    startInvestigation(OWNER, "Second");
    setActiveInvestigation(OWNER, first.id);
    renderDialog();
    fireEvent.change(screen.getByLabelText(/Your notes/), { target: { value: "About the first" } });
    const rows = within(screen.getByRole("region", { name: "Your investigations" })).getAllByRole("button");
    expect(rows.map((row) => row.textContent)).toEqual(["Second", "First"]);

    fireEvent.click(rows[0]!);
    expect(screen.getByLabelText(/Your notes/)).toHaveValue("");
    fireEvent.click(rows[1]!);
    expect(screen.getByLabelText(/Your notes/)).toHaveValue("About the first");
  });

  it("says so when the browser refuses to store a change", () => {
    startInvestigation(OWNER, "Mark difference");
    renderDialog();
    expect(screen.queryByRole("alert")).toBeNull();
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => { throw new Error("quota"); });
    fireEvent.change(screen.getByLabelText(/Your notes/), { target: { value: "Provider B reported late." } });

    expect(screen.getByRole("alert").textContent).toContain("Not saved");
    expect(screen.queryByText(/Saved in this browser for you only/)).toBeNull();
    expect(screen.getByLabelText(/Your notes/)).toHaveValue("Provider B reported late.");
  });

  it("says that nothing is saved when nobody is signed in", () => {
    renderDialog(currentPage, null);
    expect(screen.getByText(/You are not signed in, so these are not saved/)).toBeTruthy();
    expect(screen.queryByText(/Saved in this browser for you only/)).toBeNull();
  });
});
