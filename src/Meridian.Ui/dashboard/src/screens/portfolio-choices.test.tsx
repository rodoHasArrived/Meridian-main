import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { MemoryRouter, useLocation } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { compareHoldingsChoices } from "@/lib/api/holdings-scenario.api";
import { PortfolioChoicesPanel } from "@/screens/portfolio-choices";
import { EMPTY_CHOICES_FORM, readChoicesForm, writeChoicesForm } from "@/screens/portfolio-choices.form";
import type { HoldingsChoiceResult, HoldingsChoices } from "@/types/holdings-choices";

vi.mock("@/lib/api/holdings-scenario.api", () => ({ compareHoldingsChoices: vi.fn() }));
const api = vi.mocked(compareHoldingsChoices);

const condition = (name: string, priceChangePercent: number) => ({ name, priceChangePercent, volatilityChangePoints: 0, rateChangeBasisPoints: 0, daysLater: 0, symbolMoves: [] });
const choice = (overrides: Partial<HoldingsChoiceResult>): HoldingsChoiceResult => ({
  name: "Do nothing", trades: [], cashChange: 0, cashAfter: 10000, changes: [-100000, 50000], ofPortfolio: [-0.2, 0.1], worstCondition: 0, unavailable: null, ...overrides
});
const comparison = (overrides: Partial<HoldingsChoices> = {}): HoldingsChoices => ({
  status: "evaluated", summary: "Doing nothing loses most, 100,000.00 USD, in \"Fall\".", modelVersion: "holdings-choices/1", startedFrom: "2026-12-24T14:30:05Z", recordId: null, currency: "USD", portfolioValue: 500000, cash: 10000,
  pricesFrom: "2026-12-24T14:30:01Z", pricesTo: "2026-12-24T14:30:04Z", coveredGrossShare: 1,
  assumptions: { conditions: [condition("Fall", -20), condition("Rise", 10)], choices: [], optionRatePercent: 4, optionDividendYieldPercent: 0, recordId: null },
  doingNothing: choice({}),
  choices: [
    choice({ name: "Buy a put", trades: [{ symbol: "SPX270618P05000000", quantity: 1 }], cashChange: -23234.73, cashAfter: -13234.73, changes: [-31021.3, 35342.12], ofPortfolio: [-0.062, 0.07] }),
    choice({ name: "Unknown", trades: [{ symbol: "ZZZ", quantity: 1 }], cashChange: null, cashAfter: null, changes: null, ofPortfolio: null, worstCondition: null, unavailable: "ZZZ: It has no current price." })
  ],
  leftOut: [], checks: [], methodology: ["Every column starts from the same holdings."], limitations: ["Not ranked."], inputDigest: "c".repeat(64), ...overrides
});

let address = "";
function Address() {
  address = useLocation().search;
  return null;
}
const open = (path = "/portfolio") => render(<MemoryRouter initialEntries={[path]}><Address /><PortfolioChoicesPanel /></MemoryRouter>);

beforeEach(() => {
  vi.resetAllMocks();
  api.mockResolvedValue(comparison());
});

describe("PortfolioChoicesPanel", () => {
  it("sends the edited rows, then shows every outcome, the cash it takes and what could not be measured", async () => {
    const { container } = open();
    expect(api).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Remove condition 2" }));
    const first = screen.getByRole("group", { name: "Choice 1" });
    fireEvent.change(within(first).getByLabelText("Name"), { target: { value: "Buy a put" } });
    fireEvent.change(within(first).getByLabelText(/Symbol and quantity/), { target: { value: "SPX270618P05000000 1" } });
    fireEvent.click(screen.getByRole("button", { name: "Compare" }));

    const grid = await screen.findByRole("table", { name: "Change in value by condition and choice" });
    expect(api.mock.calls[0][0]).toMatchObject({ recordId: null, conditions: [{ priceChangePercent: -10 }, { priceChangePercent: 10 }], choices: [{ name: "Buy a put", trades: [{ quantity: 1 }] }] });
    expect(within(grid).getByRole("row", { name: /Fall/ })).toHaveTextContent("-100,000-31,021Not measured");
    const takes = screen.getByRole("table", { name: "What each choice takes" });
    const put = within(takes).getByRole("row", { name: /Buy a put/ });
    expect(put).toHaveTextContent("Better in 1, Worse in 1 of 2");
    expect(put).toHaveTextContent("-13,234.73 USDBorrowed");
    expect(within(takes).getByRole("row", { name: /Unknown/ })).toHaveTextContent("ZZZ: It has no current price.");
    expect(within(takes).getByRole("row", { name: /Unknown/ })).not.toHaveTextContent("0.00");
    expect(readChoicesForm(new URLSearchParams(address))?.choices[0].name).toBe("Buy a put");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("opens on a kept scenario and can go back to today's holdings", async () => {
    api.mockResolvedValue(comparison({ recordId: "a".repeat(32), status: "partial", leftOut: [{ symbol: "NOTE", reason: "It is a bond." }] }));
    open(`/portfolio?${writeChoicesForm(new URLSearchParams("fundAccountId=abc"), { ...EMPTY_CHOICES_FORM, recordId: "a".repeat(32) })}`);
    expect(await screen.findByText(/Starts from the kept holdings/)).toBeInTheDocument();
    expect(api.mock.calls[0][0].recordId).toBe("a".repeat(32));
    expect(api.mock.calls[0][1]).toBe("abc");
    expect(screen.getByText("1 left out")).toBeInTheDocument();
    expect(screen.getByText("NOTE").closest("li")).toHaveTextContent("It is a bond.");
    fireEvent.click(screen.getByRole("button", { name: "Use today's holdings instead" }));
    fireEvent.click(screen.getByRole("button", { name: "Compare" }));
    await waitFor(() => expect(api).toHaveBeenCalledTimes(2));
    expect(api.mock.calls[1][0].recordId).toBeNull();
  });

  it("lists what to fix without asking the host, and limits the rows", () => {
    open();
    for (let index = 0; index < 4; index++) fireEvent.click(screen.getByRole("button", { name: "Add a choice" }));
    expect(screen.getByRole("button", { name: "Add a choice" })).toBeDisabled();
    fireEvent.change(within(screen.getByRole("group", { name: "Condition 1" })).getByLabelText("Prices (%)"), { target: { value: "" } });
    fireEvent.click(screen.getByRole("button", { name: "Compare" }));
    expect(screen.getByRole("alert", { name: "Fix before comparing" })).toHaveTextContent("Enter a number for the price change in Prices fall 10%.");
    expect(api).not.toHaveBeenCalled();
  });

  it("gives the reason instead of a table when nothing could be measured", async () => {
    api.mockResolvedValue(comparison({ status: "unavailable", summary: "None of the holdings could be repriced.", doingNothing: null, choices: [], methodology: [], pricesFrom: null, pricesTo: null }));
    open();
    fireEvent.click(screen.getByRole("button", { name: "Compare" }));
    expect(await screen.findByText("No figure")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });
});
