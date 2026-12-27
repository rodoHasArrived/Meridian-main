import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { MemoryRouter, useNavigate } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { compareHoldingsScenarioSince, deleteHoldingsScenarioRecord, evaluateHoldingsScenario, keepHoldingsScenario, listHoldingsScenarioRecords, readHoldingsScenarioRecord } from "@/lib/api/holdings-scenario.api";
import { describeAssumptions } from "@/screens/portfolio-kept-scenarios";
import { PortfolioScenarioPanel } from "@/screens/portfolio-scenario";
import type { HoldingsScenario, HoldingsScenarioMeasure, HoldingsScenarioRecord, HoldingsScenarioRecordSummary, HoldingsScenarioRequest, HoldingsScenarioSince } from "@/types/holdings-scenario";

vi.mock("@/lib/api/holdings-scenario.api", () => ({
  evaluateHoldingsScenario: vi.fn(), keepHoldingsScenario: vi.fn(), listHoldingsScenarioRecords: vi.fn(), readHoldingsScenarioRecord: vi.fn(), compareHoldingsScenarioSince: vi.fn(), deleteHoldingsScenarioRecord: vi.fn(), compareHoldingsChoices: vi.fn()
}));
const evaluate = vi.mocked(evaluateHoldingsScenario);
const keep = vi.mocked(keepHoldingsScenario);
const list = vi.mocked(listHoldingsScenarioRecords);
const read = vi.mocked(readHoldingsScenarioRecord);
const erase = vi.mocked(deleteHoldingsScenarioRecord);
const since = vi.mocked(compareHoldingsScenarioSince);

const ID = "a".repeat(32);
const assumptions: HoldingsScenarioRequest = { priceChangePercent: -20, symbolMoves: [], volatilityChangePoints: 0, rateChangeBasisPoints: 0, daysLater: 0, optionRatePercent: 4, optionDividendYieldPercent: 0, lossLimitPercent: 30, trades: [] };
const measure = (change: number, ofPortfolio: number): HoldingsScenarioMeasure => ({ change, ofPortfolio, priceEffect: change, volatilityEffect: 0, rateEffect: 0, timeEffect: 0, interaction: 0, straightLineChange: change });
const scenario: HoldingsScenario = {
  status: "evaluated", summary: "If prices fell 20%, today's holdings would lose 30,400.00 USD.", modelVersion: "holdings-scenario/1", asOf: "2026-11-24T21:00:00Z", currency: "USD", portfolioValue: 100000, assumptions, pricesFrom: null, pricesTo: null,
  coveredGrossShare: 1, current: measure(-30400, -0.304), proposed: null, proposalUnavailable: null, holdings: [], grid: null, lossLimit: null, lossLimitUnavailable: null, checks: [], methodology: [], limitations: [], inputDigest: null
};
const summary: HoldingsScenarioRecordSummary = { recordId: ID, name: "Before earnings", note: "Quarter end", keptAt: "2026-11-24T21:00:05Z", keptBy: "ops", source: "paper", assumptions, currency: "USD", change: -30400, ofPortfolio: -0.304, leftOut: 0 };
const record: HoldingsScenarioRecord = { recordId: ID, name: "Before earnings", note: "Quarter end", keptAt: summary.keptAt, keptBy: "ops", source: "paper", result: scenario, contentDigest: "d".repeat(64) };
const compared: HoldingsScenarioSince = {
  recordId: ID, name: "Before earnings", keptAt: summary.keptAt, asOf: "2026-12-24T14:00:03Z", summary: "That is 5,400.00 USD better.", modelVersion: "holdings-scenario/1", keptModelVersion: "holdings-scenario/1", reproduced: true, reproductionNote: null, currencyThen: "USD", currency: "USD", assumptions,
  then: measure(-30400, -0.304), now: measure(-25000, -0.3125), difference: { total: 5400, fromHoldings: 9400, fromMarket: -6000, fromBoth: 2000, fromCoverage: 0 },
  lossPercent: 30, fallThen: { status: "reached", priceChangePercent: -19.74 }, fallNow: { status: "not-reached", priceChangePercent: null },
  rows: [
    { symbol: "AAA", status: "held", quantityThen: 1500, quantityNow: 1000, changeThen: -30000, changeNow: -24000, difference: { total: 6000, fromHoldings: 10000, fromMarket: -6000, fromBoth: 2000, fromCoverage: 0 }, reason: null },
    { symbol: "NONE", status: "coverage", quantityThen: 1, quantityNow: 1, changeThen: null, changeNow: null, difference: null, reason: "It has no current price on this page." }
  ],
  checks: ["Left out now: NONE."], methodology: ["The parts add up."]
};

function OtherAccount() {
  const navigate = useNavigate();
  return <button type="button" onClick={() => navigate("/portfolio?fundAccountId=other")}>Other account</button>;
}
const open = (path = "/portfolio") => render(<MemoryRouter initialEntries={[path]}><OtherAccount /><PortfolioScenarioPanel /></MemoryRouter>);

beforeEach(() => {
  vi.resetAllMocks();
  evaluate.mockResolvedValue(scenario);
  list.mockResolvedValue({ records: [summary], unreadable: 0, notShown: 0 });
  read.mockResolvedValue(record);
  keep.mockResolvedValue(record);
  since.mockResolvedValue(compared);
});

describe("kept scenarios", () => {
  it("keeps the scenario on screen, not edits made after it, and lists it", async () => {
    open("/portfolio?fundAccountId=abc&scenarioPrice=-20&scenarioLoss=30");
    const form = await screen.findByRole("form", { name: "Keep this scenario" });
    const button = within(form).getByRole("button", { name: "Keep this scenario" });
    expect(button).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Price change (%)"), { target: { value: "-55" } });
    fireEvent.change(within(form).getByLabelText("Name"), { target: { value: " Before earnings " } });
    fireEvent.click(button);
    expect(await screen.findByRole("region", { name: "Before earnings as kept" })).toHaveTextContent("Today's prices do not change it");
    expect(keep).toHaveBeenCalledWith({ scenario: assumptions, name: "Before earnings", note: null }, "abc", expect.anything());
    expect(list).toHaveBeenCalledTimes(2);
  });

  it("explains what changed since, in parts, and never fills in what was not measured", async () => {
    const { container } = open();
    fireEvent.click(await screen.findByRole("button", { name: "Compare Before earnings with today" }));
    const view = await screen.findByRole("region", { name: "Before earnings against today" });
    expect(view).toHaveTextContent("Kept result reproduced");
    const sides = within(view).getByRole("table", { name: "Kept holdings against today's" });
    expect(within(sides).getByRole("row", { name: /Change in value/ })).toHaveTextContent("-30,400.00 USD-25,000.00 USD");
    expect(within(sides).getByRole("row", { name: /Fall that loses 30%/ })).toHaveTextContent("-19.74%Not reached");
    expect(within(view).getByText("Why it changed by +5,400.00 USD")).toBeInTheDocument();
    const rows = within(view).getByRole("table", { name: "Difference by holding" });
    expect(within(rows).getByRole("row", { name: /AAA/ })).toHaveTextContent("1,500 → 1,000");
    expect(within(rows).getByRole("row", { name: /NONE/ })).toHaveTextContent("Not measuredNot measuredNot measured");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("says when today's model no longer gives the kept result", async () => {
    since.mockResolvedValue({ ...compared, reproduced: false, currency: "EUR", difference: null, fallThen: null, checks: ["Today's model gives -2,000.00."] });
    open();
    fireEvent.click(await screen.findByRole("button", { name: "Compare Before earnings with today" }));
    expect(await screen.findByText("Kept result not reproduced")).toBeInTheDocument();
    expect(screen.queryByText(/Why it changed by/)).not.toBeInTheDocument();
    const sides = screen.getByRole("table", { name: "Kept holdings against today's" });
    expect(within(sides).getByRole("row", { name: /Change in value/ })).toHaveTextContent("-30,400.00 USD-25,000.00 EUR");
    expect(within(sides).getByRole("row", { name: /Fall that loses/ })).toHaveTextContent("Not measured");
  });

  it("holds the other actions while keeping, so a kept record is never lost from view", async () => {
    let finish: (value: HoldingsScenarioRecord) => void = () => {};
    keep.mockReturnValue(new Promise(resolve => { finish = resolve; }));
    open("/portfolio?scenarioPrice=-20");
    const form = await screen.findByRole("form", { name: "Keep this scenario" });
    fireEvent.change(within(form).getByLabelText("Name"), { target: { value: "x" } });
    fireEvent.click(within(form).getByRole("button", { name: "Keep this scenario" }));
    expect(screen.getByRole("button", { name: "Open Before earnings" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Compare Before earnings with today" })).toBeDisabled();
    finish(record);
    await waitFor(() => expect(list).toHaveBeenCalledTimes(2));
  });

  it("deletes one only after it is confirmed, and closes it if it was open", async () => {
    erase.mockResolvedValue(null);
    open("/portfolio?fundAccountId=abc");
    fireEvent.click(await screen.findByRole("button", { name: "Open Before earnings" }));
    await screen.findByRole("region", { name: "Before earnings as kept" });
    fireEvent.click(screen.getByRole("button", { name: "Delete Before earnings" }));
    const dialog = await screen.findByRole("dialog", { name: "Delete Before earnings?" });
    expect(dialog).toHaveTextContent("This cannot be undone");
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    expect(erase).not.toHaveBeenCalled();

    list.mockResolvedValue({ records: [], unreadable: 0, notShown: 0 });
    fireEvent.click(screen.getByRole("button", { name: "Delete Before earnings" }));
    fireEvent.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Delete for good" }));
    expect(await screen.findByText(/None kept for this account yet/)).toBeInTheDocument();
    expect(erase).toHaveBeenCalledExactlyOnceWith(ID, "abc", expect.anything());
    expect(screen.queryByRole("region", { name: "Before earnings as kept" })).not.toBeInTheDocument();
  });

  it("says when a scenario could not be deleted and keeps it listed", async () => {
    erase.mockRejectedValue(new Error("The host is unavailable."));
    open();
    fireEvent.click(await screen.findByRole("button", { name: "Delete Before earnings" }));
    fireEvent.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Delete for good" }));
    expect(await screen.findByText("That did not work.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Open Before earnings" })).toBeInTheDocument();
  });

  it("reopens one, runs it again on today's holdings and links to trades on it", async () => {
    open();
    fireEvent.click(await screen.findByRole("button", { name: "Open Before earnings" }));
    expect(await screen.findByRole("region", { name: "Before earnings as kept" })).toHaveTextContent("Quarter end");
    expect(evaluate).not.toHaveBeenCalled();
    expect(screen.getByRole("link", { name: "Try trades on Before earnings" })).toHaveAttribute("href", expect.stringContaining("#portfolio-choices"));
    fireEvent.click(screen.getByRole("button", { name: "Run Before earnings on today's holdings" }));
    await waitFor(() => expect(evaluate).toHaveBeenCalledTimes(1));
    expect(evaluate.mock.calls[0][0]).toEqual(assumptions);
  });

  it("clears one account's records when another is chosen, and reports failures", async () => {
    list.mockResolvedValueOnce({ records: [summary], unreadable: 1, notShown: 2 });
    open("/portfolio?fundAccountId=abc");
    expect(await screen.findByText(/1 kept file could not be read. 2 older ones are not listed/)).toBeInTheDocument();
    read.mockRejectedValueOnce(new Error("Kept scenario no longer matches what was kept."));
    fireEvent.click(screen.getByRole("button", { name: "Open Before earnings" }));
    expect(await screen.findByText("That did not work.")).toBeInTheDocument();
    list.mockRejectedValueOnce(new Error("Not available for this scope."));
    fireEvent.click(screen.getByRole("button", { name: "Other account" }));
    expect(await screen.findByText("Kept scenarios could not be listed.")).toBeInTheDocument();
    expect(screen.queryByText("Before earnings")).not.toBeInTheDocument();
    expect(list.mock.calls.at(-1)![0]).toBe("other");
  });

  it("describes only the assumptions that change something", () => {
    expect(describeAssumptions(assumptions)).toBe("Prices -20%");
    expect(describeAssumptions({ ...assumptions, volatilityChangePoints: 15, rateChangeBasisPoints: -50, daysLater: 7, symbolMoves: [{ symbol: "AAPL", priceChangePercent: -40 }], trades: [{ symbol: "AAPL", quantity: 1 }] }))
      .toBe("Prices -20%, AAPL -40%, volatility +15 points, rates -50 bp, 7 days later, 1 trade tried");
  });
});
