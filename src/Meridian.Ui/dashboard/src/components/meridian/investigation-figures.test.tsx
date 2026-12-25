import { act, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { AmountPassportProvider, AmountPassportTrigger } from "@/components/meridian/amount-passport";
import { InvestigationsDialog } from "@/components/meridian/investigations-dialog";
import "./amount-passport-drawer";
import { getAmountPassport } from "@/lib/amount-passport-api";
import { ApiError } from "@/lib/api-errors";
import { resetInvestigationsCache, startInvestigation } from "@/lib/investigations";
import { useInvestigationFigurePin, useInvestigationsSource } from "@/lib/investigations-source";
import { createAmountPassport, passportIdentity } from "@/test/amount-passport-fixtures";
import { TestMemoryRouter } from "@/test/render";
import type { HostInvestigation, InvestigationFigure, InvestigationFigureFreshness } from "@/types/investigations";

const api = vi.hoisted(() => ({
  listInvestigations: vi.fn(), addInvestigationFigureOnHost: vi.fn(), removeInvestigationFigureOnHost: vi.fn(), getInvestigationFreshness: vi.fn()
}));
vi.mock("@/lib/api/investigations.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/investigations.api")>()), ...api
}));
vi.mock("@/lib/amount-passport-api", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/lib/amount-passport-api")>(), getAmountPassport: vi.fn()
}));

const OWNER = '["alice","company-a"]';
const figure = (figureId: string, label: string): InvestigationFigure => ({
  figureId, label, source: passportIdentity({ subjectId: figureId }), exactValue: "125.50", currency: "USD", addedAt: "2026-12-24T10:00:00Z"
});
const kept = (figures?: InvestigationFigure[], revision = 1): HostInvestigation => ({
  investigationId: "inv-1", question: "Why did cash move?", notes: "", revision, createdAt: "2026-12-24T10:00:00Z",
  updatedAt: "2026-12-24T10:00:00Z", pages: [], ...(figures ? { figures } : {})
});
const check = (figureId: string, status: string, currentValue: string | null = null): InvestigationFigureFreshness => ({
  figureId, status, detail: `${status} detail`, capturedValue: "125.50", currentValue, currency: "USD", currentSource: null
});

function Shell() {
  const source = useInvestigationsSource(OWNER);
  const figurePin = useInvestigationFigurePin(source);
  const [open, setOpen] = useState(false);
  const proof = createAmountPassport();
  return <AmountPassportProvider enabled scopeKey="scope" session="operator" figurePin={figurePin}>
    <button type="button" onClick={() => setOpen(true)}>Investigations</button>
    <AmountPassportTrigger selection={{ label: "Cash", displayValue: "$125.50", reference: proof.reference }} />
    <InvestigationsDialog open={open} onOpenChange={setOpen} currentPage={null} source={source} />
  </AmountPassportProvider>;
}

describe("figures kept with an investigation", () => {
  beforeEach(() => {
    localStorage.clear();
    resetInvestigationsCache();
    Object.values(api).forEach(mock => mock.mockReset());
    vi.mocked(getAmountPassport).mockReset().mockResolvedValue(createAmountPassport());
    localStorage.setItem(`meridian.workstation.investigations.host-active.v1:${OWNER}`, "inv-1");
  });

  it("adds the amount's address from its passport once, and never states a value to the host", async () => {
    const identity = createAmountPassport().reference.identity;
    api.listInvestigations.mockResolvedValue([kept()]);
    api.addInvestigationFigureOnHost.mockResolvedValue(kept([{ ...figure("fig-1", "Cash"), source: identity }], 2));
    render(<TestMemoryRouter><Shell /></TestMemoryRouter>);
    await userEvent.click(screen.getByRole("button", { name: /Inspect Cash/ }));
    const rail = within(await screen.findByRole("dialog", { name: "Amount passport" }));
    const add = await rail.findByRole("button", { name: "Add to investigation" });
    await waitFor(() => expect(add).toBeEnabled());
    await userEvent.click(add);
    expect(api.addInvestigationFigureOnHost).toHaveBeenCalledExactlyOnceWith("inv-1", 1, identity);
    expect(await rail.findByText('Added to "Why did cash move?".')).toBeVisible();
    expect(rail.getByRole("button", { name: "In investigation" })).toBeDisabled();
  });

  it("cannot add a figure where only this browser keeps investigations", async () => {
    api.listInvestigations.mockRejectedValue(new ApiError({ path: "/investigations", status: 501 }));
    startInvestigation(OWNER, "Kept here");
    render(<TestMemoryRouter><Shell /></TestMemoryRouter>);
    await userEvent.click(screen.getByRole("button", { name: /Inspect Cash/ }));
    const add = await screen.findByRole("button", { name: "Add to investigation" });
    expect(add).toBeDisabled();
    expect(api.addInvestigationFigureOnHost).not.toHaveBeenCalled();
  });

  it("shows was and now, and never lets an unchecked figure read as unchanged", async () => {
    const names = ["Changed", "Unchanged", "NoLongerAvailable", "NotCheckable", "Unavailable", "Missing"];
    api.listInvestigations.mockResolvedValue([kept(names.map(name => figure(name, `${name} figure`)))]);
    api.getInvestigationFreshness.mockResolvedValue({ investigationId: "inv-1", revision: 1, checkedAt: "2026-12-24T11:00:00Z", pages: [],
      figures: [check("Changed", "Changed", "175.25"), check("Unchanged", "Unchanged", "125.50"), check("NoLongerAvailable", "NoLongerAvailable"),
        check("NotCheckable", "NotCheckable"), check("Unavailable", "Unavailable")] });
    api.removeInvestigationFigureOnHost.mockResolvedValue(kept([], 2));
    render(<TestMemoryRouter><Shell /></TestMemoryRouter>);
    await userEvent.click(screen.getByRole("button", { name: "Investigations" }));
    const list = within(await screen.findByRole("list", { name: "Figures in this investigation" }));
    await waitFor(() => expect(list.queryByText("Checking…")).toBeNull());
    const row = (name: string) => list.getByRole("link", { name: `${name} figure` }).closest("li")!;
    expect(row("Changed")).toHaveTextContent(/Was\s*125\.50 USD.*now\s*175\.25 USD/);
    expect(row("Unchanged")).toHaveTextContent("Unchanged");
    expect(row("NoLongerAvailable")).toHaveTextContent("No longer available");
    expect(row("NotCheckable")).toHaveTextContent("Not checkable");
    expect(row("Unavailable")).toHaveTextContent("Could not check");
    expect(row("Missing")).toHaveTextContent("Could not check");
    for (const name of ["NoLongerAvailable", "NotCheckable", "Unavailable", "Missing"]) {
      expect(row(name).textContent).not.toMatch(/unchanged|now/i);
    }
    expect(list.getByRole("link", { name: "Changed figure" }).getAttribute("href")).not.toContain("/workstation");
    await act(async () => { await userEvent.click(list.getByRole("button", { name: "Remove figure Changed figure from this investigation" })); });
    expect(api.removeInvestigationFigureOnHost).toHaveBeenCalledWith("inv-1", 1, "Changed");
  });

  it.each([
    ["an unread figure", [check("one", "Unavailable")], [], /^1 figure was not checked, so whether anything changed is not known · /],
    ["a changed figure beside unchanged pages", [check("one", "Changed", "250.00")], ["Unchanged", "Unchanged"],
      /^No page's record has changed\. 1 figure needs a second look · /],
    ["an unchanged figure", [check("one", "Unchanged", "125.50")], [], /^No figure has changed · /]
  ] as const)("announces %s in the summary", async (_, figures, pageStatuses, expected) => {
    const pages = pageStatuses.map((status, index) => ({ route: `/page-${index}`, label: `Page ${index}`, addedAt: "2026-12-24T10:00:00Z", status, detail: "" }));
    api.listInvestigations.mockResolvedValue([{ ...kept([figure("one", "Cash")]), pages }]);
    api.getInvestigationFreshness.mockResolvedValue({ investigationId: "inv-1", revision: 1, checkedAt: "2026-12-24T11:00:00Z", pages, figures });
    render(<TestMemoryRouter><Shell /></TestMemoryRouter>);
    await userEvent.click(screen.getByRole("button", { name: "Investigations" }));
    const summary = await screen.findByText(/· last check/);
    expect(summary).toHaveAttribute("aria-live", "polite");
    expect(summary.textContent).toMatch(expected);
  });

  it("does not claim a result when the check itself fails", async () => {
    api.listInvestigations.mockResolvedValue([kept([figure("one", "Cash")])]);
    api.getInvestigationFreshness.mockRejectedValue(new ApiError({ path: "/freshness", status: 503 }));
    render(<TestMemoryRouter><Shell /></TestMemoryRouter>);
    await userEvent.click(screen.getByRole("button", { name: "Investigations" }));
    const list = await screen.findByRole("list", { name: "Figures in this investigation" });
    await waitFor(() => expect(list).toHaveTextContent("Could not check"));
    expect(list).not.toHaveTextContent("Unchanged");
  });
});
