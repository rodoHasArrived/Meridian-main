import { fireEvent, render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { InvestigationsDialog } from "@/components/meridian/investigations-dialog";
import { getActiveInvestigation, resetInvestigationsCache, startInvestigation } from "@/lib/investigations";

const currentPage = { route: "/accounting/reconciliation?reconciliationBreak=brk-1", label: "Reconciliation" };

function renderDialog(page: typeof currentPage | null = currentPage) {
  return render(
    <MemoryRouter>
      <InvestigationsDialog open onOpenChange={vi.fn()} currentPage={page} />
    </MemoryRouter>
  );
}

describe("InvestigationsDialog", () => {
  beforeEach(() => { localStorage.clear(); resetInvestigationsCache(); });
  afterEach(() => { localStorage.clear(); resetInvestigationsCache(); });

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
    expect(getActiveInvestigation()?.question).toBe("Why is break brk-1 open?");
  });

  it("asks for a question instead of starting an empty investigation", () => {
    renderDialog();
    fireEvent.click(screen.getByRole("button", { name: "Start" }));
    expect(screen.getByRole("status").textContent).toBe("Enter the question you are investigating.");
    expect(getActiveInvestigation()).toBeNull();
  });

  it("adds the current page once and closes only after confirmation", () => {
    startInvestigation("Mark difference");
    renderDialog();
    fireEvent.click(screen.getByRole("button", { name: "Add Reconciliation" }));
    expect(screen.getByRole("status").textContent).toBe("Added this page.");
    expect(getActiveInvestigation()?.pages).toHaveLength(1);
    expect((screen.getByRole("button", { name: /Add Reconciliation/ }) as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Close investigation…" }));
    expect(getActiveInvestigation()).not.toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Confirm close" }));
    expect(getActiveInvestigation()).toBeNull();
    expect(screen.getByRole("status").textContent).toContain("No records were changed");
  });
});
