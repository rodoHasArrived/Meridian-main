import { fireEvent, render, screen, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getEntityOperation } from "@/lib/api/entity-operations.api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { CapitalPostingWorkpaperPanel } from "./accounting-screen.capital-posting-workpaper";
import { capitalBook } from "./private-capital.test-fixtures";

vi.mock("@/lib/api/entity-operations.api", () => ({ getEntityOperation: vi.fn() }));
const scoped = `?fundProfileId=${capitalBook.fundProfileId}&ledgerBookId=${capitalBook.ledgerBookId}`;
const amount = "125000.123456789012345678";
const formatted = "125,000.123456789012345678 USD";
function workpaper(posted: boolean) {
  return {
    fundProfileId: capitalBook.fundProfileId, ledgerBookId: capitalBook.ledgerBookId, isComplete: true,
    currencyTotals: [{ currency: "USD", pendingActivity: posted ? "0" : amount, postedActivity: posted ? amount : "0",
      postedLedgerAmount: posted ? amount : "0", difference: "0" }],
    rows: [{ draftId: "draft-a", fundEventId: "subscription-a", capitalAccountId: "capital-a", investorId: "investor-a",
      journalEntryId: posted ? "journal-a" : null, periodId: "period-a", status: posted ? "Posted" : "Pending",
      currency: "USD", activityAmount: amount, ledgerAmount: posted ? amount : null, issue: null }]
  };
}
function panel(search = scoped) {
  return <MemoryRouter><CapitalPostingWorkpaperPanel search={search} /></MemoryRouter>;
}

describe("Capital posting workpaper", () => {
  beforeEach(() => vi.resetAllMocks());

  it("shows the pending contribution, refreshes it into posted currency totals, and opens scoped journal evidence", async () => {
    vi.mocked(getEntityOperation).mockResolvedValueOnce([capitalBook]).mockResolvedValueOnce(workpaper(false)).mockResolvedValueOnce(workpaper(true));
    render(panel());
    fireEvent.click(screen.getByRole("button", { name: "Review posting workpaper" }));
    await screen.findByText("Pending", { exact: true });
    expect(getEntityOperation).toHaveBeenNthCalledWith(1, `${UI_API_ROUTES.LedgerBooks}?fundProfileId=${capitalBook.fundProfileId}`, { signal: expect.any(AbortSignal) });
    const totals = within(screen.getByRole("table", { name: "Capital posting totals by currency" }));
    expect(totals.getByText(formatted)).toBeInTheDocument();
    const draft = new URL(screen.getByRole("link", { name: "Draft draft-a" }).getAttribute("href")!, "https://local.test");
    expect(draft.pathname).toBe("/accounting/journal-entries/detail");
    expect(Object.fromEntries(draft.searchParams)).toEqual({ fundProfileId: capitalBook.fundProfileId, ledgerBookId: capitalBook.ledgerBookId, journalEntryId: "draft-a", periodId: "period-a" });
    fireEvent.click(screen.getByRole("button", { name: "Refresh posting evidence" }));
    await screen.findByText("Posted", { exact: true });
    expect(screen.queryByText("Pending", { exact: true })).toBeNull();
    const cells = within(screen.getByRole("table", { name: "Capital posting totals by currency" })).getAllByRole("cell");
    expect(cells.map(cell => cell.textContent)).toEqual(["0.00 USD", formatted, formatted, "0.00 USD"]);
    const href = new URL(screen.getByRole("link", { name: "Journal journal-a" }).getAttribute("href")!, "https://local.test");
    expect(href.pathname).toBe("/accounting/journal-entries/detail");
    expect(Object.fromEntries(href.searchParams)).toEqual({ fundProfileId: capitalBook.fundProfileId, ledgerBookId: capitalBook.ledgerBookId, journalEntryId: "journal-a", periodId: "period-a" });
    expect(getEntityOperation).toHaveBeenLastCalledWith(`${UI_API_ROUTES.LedgerPrivateCapitalPostingWorkpaper}?ledgerBookId=${capitalBook.ledgerBookId}`, { signal: expect.any(AbortSignal) });
  });

  it("retains the evidence identifiers without routing to an unscoped period", async () => {
    const result = workpaper(true);
    vi.mocked(getEntityOperation).mockResolvedValueOnce([capitalBook]).mockResolvedValueOnce({
      ...result, rows: [{ ...result.rows[0], periodId: null }]
    });
    render(panel());
    fireEvent.click(screen.getByRole("button", { name: "Review posting workpaper" }));
    const sources = within(await screen.findByRole("table", { name: "Capital posting sources" }));
    expect(sources.getByText("Draft draft-a")).toBeInTheDocument();
    expect(sources.getByText("Journal journal-a")).toBeInTheDocument();
    expect(sources.queryByRole("link")).toBeNull();
  });

  it("shows an incomplete ledger tie with its exception and preserves missing activity evidence", async () => {
    const result = workpaper(true);
    vi.mocked(getEntityOperation).mockResolvedValueOnce([capitalBook]).mockResolvedValueOnce({
      ...result, isComplete: false,
      currencyTotals: [{ currency: "EUR", pendingActivity: "0", postedActivity: "0", postedLedgerAmount: "37.50", difference: "37.50" }],
      rows: [{ ...result.rows[0], currency: "EUR", draftId: null, activityAmount: null,
        ledgerAmount: "37.50", status: "Exception", issue: "No matching draft" }]
    });
    render(panel());
    fireEvent.click(screen.getByRole("button", { name: "Review posting workpaper" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("workpaper is incomplete");
    const evidence = within(screen.getByRole("table", { name: "Capital posting sources" }));
    expect(evidence.getByText("No matching draft")).toBeInTheDocument();
    expect(evidence.getByText("Missing evidence")).toBeInTheDocument();
    expect(evidence.getByText("37.50 EUR")).toBeInTheDocument();
  });

  it("withholds a response for a different fund and offers an explicit book-wide view from an investor filter", async () => {
    vi.mocked(getEntityOperation).mockResolvedValueOnce([capitalBook]).mockResolvedValueOnce({ ...workpaper(true), fundProfileId: "other-fund" });
    const view = render(panel());
    fireEvent.click(screen.getByRole("button", { name: "Review posting workpaper" }));
    await screen.findByText("Returned evidence does not match the selected fund and ledger book.");
    expect(screen.queryByText("subscription-a")).toBeNull();
    view.rerender(panel(scoped + "&investorId=limited-investor"));
    expect(screen.getByRole("link", { name: "Open book-wide capital accounts" })).toHaveAttribute("href", "/accounting/capital-accounts" + scoped);
    expect(getEntityOperation).toHaveBeenCalledTimes(2);
  });
});
