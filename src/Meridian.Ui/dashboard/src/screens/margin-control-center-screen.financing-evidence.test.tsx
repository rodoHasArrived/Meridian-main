import { screen, within, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { analyticalFinancingCosts } from "@/lib/dev-fixtures/margin-analytical-fixtures";
import { formatUtcTimestamp } from "@/lib/format";
import { renderWithRouter } from "@/test/render";
import { FinancingCostPanel } from "./margin-control-center-screen.financing-costs";

const endpoint = "/api/workstation/reconciliation/financing-costs";
const fetchStub = vi.fn<typeof fetch>();
const response = () => structuredClone(analyticalFinancingCosts);
const trigger = () => screen.findByRole("button", { name: /Inspect events for synthetic-statement DEMO-UNAVAILABLE USD/ });
const dialog = () => screen.getByRole("dialog", { name: "Financing events" });
const eventList = () => within(dialog()).getByRole("list", { name: "Statement events" });

describe("Financing statement investigation", () => {
  beforeEach(() => {
    fetchStub.mockReset().mockImplementation(async () => Response.json(response()));
    // TableWorkbench also asks for personal saved views on mount.
    vi.stubGlobal("fetch", (path: string, options?: RequestInit) =>
      path.startsWith(endpoint) ? fetchStub(path, options) : Promise.resolve(Response.json([])));
  });
  afterEach(() => vi.unstubAllGlobals());

  it("opens the same read by keyboard, filters excluded amounts without changing totals and returns to the row", async () => {
    const user = userEvent.setup();
    renderWithRouter(<FinancingCostPanel />);
    const open = await trigger();
    expect(fetchStub).toHaveBeenCalledWith(endpoint + "?includeEvents=true", expect.objectContaining({ signal: expect.any(AbortSignal) }));
    open.focus();
    await user.keyboard("{Enter}");
    await waitFor(() => expect(screen.getByRole("button", { name: "Close financing events" })).toHaveFocus());
    expect(dialog()).toHaveTextContent("-1,249.25 USD");
    expect(dialog()).toHaveTextContent("Accrued (2)");
    expect(dialog()).toHaveTextContent("-76.50 USD");
    expect(dialog()).toHaveTextContent("Basis unknown (0)Not reported");
    expect((await axe(dialog())).violations).toHaveLength(0);
    await user.selectOptions(screen.getByLabelText("Event group"), "Accrued");
    expect(within(eventList()).getAllByRole("listitem")).toHaveLength(2);
    await user.type(screen.getByLabelText("Find event"), "ac-29");
    expect(eventList()).not.toHaveTextContent("AC-30");
    await user.click(screen.getByText(/Statement source · AC-29/));
    expect(screen.getByText("synthetic/statements/DEMO-UNAVAILABLE/snapshot.json")).toBeVisible();
    for (const stamp of ["2026-06-29T16:00:00Z", "2026-06-30T21:00:00Z"]) {
      const time = within(eventList()).getByTitle(stamp);
      expect(time).toHaveAttribute("datetime", stamp);
      expect(time).toHaveTextContent(formatUtcTimestamp(new Date(stamp), { precision: "millisecond" }));
    }
    expect(dialog()).toHaveTextContent("-1,249.25 USD");
    await user.keyboard("{Escape}");
    expect(open).toHaveFocus();
    expect(fetchStub).toHaveBeenCalledTimes(1);
  });

  it("traces only the symbol's charged fees on the selected account's latest fee day, keeping their cash sign", async () => {
    const user = userEvent.setup();
    const data = response();
    const row = data.accounts[1].currencies[0];
    const events = row.evidence!.events;
    events.push({ ...events[0], symbol: "GME2", signedAmount: "0", eventId: "other" });
    row.chargedEventCount++;
    data.accounts[1].activityComplete = false;
    fetchStub.mockResolvedValueOnce(Response.json(data));
    renderWithRouter(<FinancingCostPanel />);
    await user.click(await screen.findByRole("button", { name: /Inspect fees .*GME USD/ }));
    expect(dialog()).toHaveTextContent("Provider activity is incomplete");
    expect(dialog()).toHaveTextContent("41.90 USD");
    expect(dialog()).toHaveTextContent("Tolerance 0.2105 USD");
    expect(eventList()).toHaveTextContent("-41.90 USD");
    expect(within(eventList()).getAllByRole("listitem")).toHaveLength(1);
    await user.selectOptions(screen.getByLabelText("Event group"), "all");
    expect(eventList()).toHaveTextContent("BF-29");
    expect(eventList()).toHaveTextContent("0.00 USD");
    expect(eventList()).not.toHaveTextContent("INT-30");
  });

  it("distinguishes missing proof in a bounded response from a missing charge and preserves precise totals", async () => {
    const user = userEvent.setup();
    const data = response();
    const row = data.accounts[1].currencies[0];
    const evidence = row.evidence!;
    evidence.chargedNet = "-0.000000000000000001";
    row.chargedNet = -1e-18;
    row.chargedEventCount = 51;
    row.accruedEventCount = 0;
    evidence.accruedNotCharged = null;
    evidence.events = Array.from({ length: 50 }, (_, i) => ({
      ...evidence.events[0], eventId: null, symbol: "ABC", signedAmount: i ? "0" : "-0.000000000000000001"
    }));
    fetchStub.mockResolvedValueOnce(Response.json(data));
    renderWithRouter(<FinancingCostPanel />);
    expect(await screen.findByText("-$0.000000000000000001")).toBeVisible();
    await user.click(await screen.findByRole("button", { name: /Inspect fees .*GME/ }));
    expect(dialog()).toHaveTextContent("latest 50 of 51");
    expect(dialog()).toHaveTextContent("No matching events in the loaded detail");
    expect(dialog()).toHaveTextContent("-0.000000000000000001 USD");
    await user.selectOptions(screen.getByLabelText("Event group"), "all");
    expect(within(eventList()).getAllByRole("listitem")).toHaveLength(50);
    expect(eventList()).toHaveTextContent("Event ID unavailable");
  });

  it("withholds unknown-unit sums, permits individual inspection and hides the last read on access denial", async () => {
    const user = userEvent.setup();
    const data = response();
    data.accounts[0].currencies[0].currency = null;
    data.currencyTotals[0].currency = null;
    delete data.accounts[1].currencies[0].evidence;
    fetchStub.mockResolvedValueOnce(Response.json(data));
    renderWithRouter(<FinancingCostPanel />);
    await user.click(await screen.findByRole("button", { name: /Inspect events .*currency not stated/ }));
    expect(dialog()).toHaveTextContent("Currency is unknown");
    expect(dialog()).not.toHaveTextContent("605.50");
    expect(eventList()).toHaveTextContent("-610.00");
    await user.keyboard("{Escape}");
    expect(screen.getAllByRole("button", { name: /Inspect events/ })).toHaveLength(1);
    expect(screen.queryByText(/1,854.75/)).not.toBeInTheDocument();
    fetchStub.mockResolvedValueOnce(Response.json({}, { status: 403 }));
    await user.type(screen.getByLabelText("From"), "2026-06-30");
    await user.click(screen.getByRole("button", { name: "Apply dates" }));
    await screen.findByRole("alert");
    expect(fetchStub).toHaveBeenLastCalledWith(endpoint + "?from=2026-06-30&includeEvents=true", expect.anything());
    expect(screen.queryByText("DEMO-USD")).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Retry loading financing costs" }));
    expect(await trigger()).toBeVisible();
  });
});
