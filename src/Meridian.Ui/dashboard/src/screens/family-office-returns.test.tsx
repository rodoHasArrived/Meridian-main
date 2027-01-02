import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { FamilyOfficeReturns } from "@/screens/family-office-returns";
import type { PerformanceReturnFigure } from "@/types";
import type { FamilyReturns, FamilyReturnScope } from "@/types/family-office.types";

const fetchMock = vi.fn<typeof fetch>();
const figure = (convention: string, value: number | null, reasons: string[] = []): PerformanceReturnFigure => ({
  convention, status: value === null ? "ReviewRequired" : "Reported", currency: "USD", periodStart: "2026-07-01", periodEnd: "2026-07-31",
  value, subPeriodCount: 1, candidateRates: [], source: "household-balance-snapshots", reasons
});
const scope = (change: Partial<FamilyReturnScope>): FamilyReturnScope => ({
  scopeKind: "Account", scopeId: "a-1", displayName: "Synthetic one", accountCount: 1, currency: "USD",
  periodStart: "2026-07-01", periodEnd: "2026-07-31", openingValue: 1000, closingValue: 600, netPaidIn: -500,
  figures: [figure("LinkedModifiedDietz", 0.1538), figure("MoneyWeighted", 0.16)], missingHistory: [], notes: [], ...change
});
const returns = (scopes: FamilyReturnScope[], notes: string[] = []): FamilyReturns =>
  ({ familyOfficeId: "f-1", displayName: "Household", baseCurrency: "USD", scopes, notes, generatedAtUtc: "2026-08-01T00:00:00Z" });
const response = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

beforeEach(() => { fetchMock.mockReset(); vi.stubGlobal("fetch", fetchMock); });
afterEach(() => vi.unstubAllGlobals());

const measure = () => userEvent.click(screen.getByRole("button", { name: "Measure returns" }));

describe("FamilyOfficeReturns", () => {
  it("measures on request and shows each level with its own period", async () => {
    fetchMock.mockResolvedValueOnce(response(returns([
      scope({ scopeKind: "Total", scopeId: "f-1", displayName: "Household", accountCount: 2, openingValue: 2000, closingValue: 2100, netPaidIn: 0,
        figures: [figure("TimeWeighted", 0.05), figure("MoneyWeighted", 0.05)] }),
      scope({})
    ], ["Bank accounts are not measured."])));
    const { container } = render(<FamilyOfficeReturns familyOfficeId="f-1" />);
    expect(fetchMock).not.toHaveBeenCalled();
    await measure();

    const table = await screen.findByRole("table", { name: "Household returns" });
    const total = within(table).getByRole("rowheader", { name: "Total" }).closest("tr")!;
    expect(within(total).getAllByText("+5.00%")).toHaveLength(2);
    expect(within(total).getByText("2026-07-01 to 2026-07-31")).toBeInTheDocument();
    expect(within(table).getByText("+15.38% (approximate)")).toBeInTheDocument();
    expect(screen.getByText("Bank accounts are not measured.")).toBeInTheDocument();
    expect(fetchMock.mock.calls[0][0]).toBe("/api/workstation/family-office/returns?familyOfficeId=f-1");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("withholds a return and says why, once", async () => {
    const reason = "Synthetic one moved 500.00 USD out by transfer on 2026-07-10, and no other account shows the other side.";
    fetchMock.mockResolvedValueOnce(response(returns([
      scope({ scopeKind: "Total", scopeId: "f-1", figures: [figure("TimeWeighted", null, [reason]), figure("MoneyWeighted", null, [reason])] }),
      scope({ periodStart: null, periodEnd: null, openingValue: null, closingValue: null, netPaidIn: null, figures: [], missingHistory: ["No recorded balance."] })
    ])));
    render(<FamilyOfficeReturns familyOfficeId="f-1" />);
    await measure();

    expect(await screen.findAllByText("Withheld")).toHaveLength(4);
    expect(screen.getByText("Not measurable")).toBeInTheDocument();
    expect(screen.getAllByText(reason)).toHaveLength(1);
    expect(screen.getByText(reason)).toBeVisible();
    expect(screen.getByText("No recorded balance.")).toBeVisible();
  });

  it("summarizes blocked activity once per scope and keeps review guidance accessible", async () => {
    const transactionId = "R".repeat(64);
    const reasons = [`Reserves, 2026-07-15, ${transactionId}: verify the posted journal.`];
    fetchMock.mockResolvedValueOnce(response(returns([scope({
      scopeKind: "Total", netPaidIn: null,
      transferReview: [
        { reason: "SearchLimit", count: 600, firstDate: "2026-07-10", lastDate: "2026-07-11" },
        { reason: "DisputedJournal", count: 1, firstDate: "2026-07-15", lastDate: "2026-07-15" }
      ],
      figures: [figure("TimeWeighted", null, reasons), figure("MoneyWeighted", null, reasons)]
    })])));
    const { container } = render(<FamilyOfficeReturns familyOfficeId="f-1" />);
    await measure();
    expect(await screen.findByText("600 rows")).toBeVisible();
    expect(screen.getByText(/2026-07-10 to 2026-07-11.*Too many possible matches/)).toBeVisible();
    expect(screen.getByText(/Verify both sides/)).toBeVisible();
    expect(screen.getAllByText(reasons[0])).toHaveLength(1);
    expect((await axe(container)).violations).toEqual([]);
  });

  it("sends the chosen dates and clears an old result when they change", async () => {
    fetchMock.mockImplementation(async () => response(returns([scope({})])));
    render(<FamilyOfficeReturns familyOfficeId="f-1" />);
    await userEvent.type(screen.getByLabelText("From (optional)"), "2026-07-01");
    await userEvent.type(screen.getByLabelText("To (optional)"), "2026-07-31");
    await measure();
    await screen.findByRole("table", { name: "Household returns" });
    expect(fetchMock.mock.calls[0][0]).toBe("/api/workstation/family-office/returns?familyOfficeId=f-1&from=2026-07-01&to=2026-07-31");

    await userEvent.clear(screen.getByLabelText("To (optional)"));
    expect(screen.queryByRole("table", { name: "Household returns" })).not.toBeInTheDocument();
    await userEvent.type(screen.getByLabelText("To (optional)"), "2026-06-30");
    expect(screen.getByRole("button", { name: "Measure returns" })).toBeDisabled();
  });

  it.each([
    [403, returns([]), "You do not have access to the history of every account in this household."],
    [200, { ...returns([]), familyOfficeId: "other" }, "Returns could not be measured. Try again."]
  ])("reports a refused or mismatched answer (%i)", async (status, body, text) => {
    fetchMock.mockResolvedValueOnce(response(body, status));
    render(<FamilyOfficeReturns familyOfficeId="f-1" />);
    await measure();
    expect(await screen.findByRole("alert")).toHaveTextContent(text);
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });
});
