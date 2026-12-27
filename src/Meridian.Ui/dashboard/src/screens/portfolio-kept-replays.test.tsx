import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { compareHoldingsReplaySince, deleteHoldingsReplayRecord, keepHoldingsReplay, listHoldingsReplayRecords, readHoldingsReplayRecord, replayHoldingsPeriod } from "@/lib/api/holdings-period-replay.api";
import { describeReplay } from "@/screens/portfolio-kept-replays";
import { PortfolioPeriodReplayPanel } from "@/screens/portfolio-period-replay";
import type { HoldingsPeriodReplay, HoldingsPeriodReplayRequest, HoldingsReplayMeasure, HoldingsReplayRecord, HoldingsReplayRecordSummary, HoldingsReplaySince } from "@/types/holdings-period-replay";

vi.mock("@/lib/api/holdings-period-replay.api", () => ({
  replayHoldingsPeriod: vi.fn(), keepHoldingsReplay: vi.fn(), listHoldingsReplayRecords: vi.fn(), readHoldingsReplayRecord: vi.fn(), compareHoldingsReplaySince: vi.fn(), deleteHoldingsReplayRecord: vi.fn()
}));
const run = vi.mocked(replayHoldingsPeriod);
const keep = vi.mocked(keepHoldingsReplay);
const list = vi.mocked(listHoldingsReplayRecords);
const read = vi.mocked(readHoldingsReplayRecord);
const since = vi.mocked(compareHoldingsReplaySince);
const erase = vi.mocked(deleteHoldingsReplayRecord);

const ID = "b".repeat(32);
const assumptions: HoldingsPeriodReplayRequest = { from: null, to: null, stretchSessions: 21, searchSessions: 1000, priceBasis: "adjusted", barSource: null, volatilityChangePoints: 0, optionRatePercent: 4, optionDividendYieldPercent: 0, standIns: [], trades: [] };
const measure = (endChange: number, worstChange: number, worstDate: string | null): HoldingsReplayMeasure => ({
  endChange, endOfPortfolio: endChange / 100000, worstChange, worstOfPortfolio: worstChange / 100000, worstDate, largestFall: -worstChange, fallFrom: "2020-02-19", fallTo: worstDate, recoveredOn: null
});
const stretch = (from: string, to: string) => ({ from, to, change: -4100, ofPortfolio: -0.041, proposedChange: null, mainSymbol: "AAA", mainChange: -4000 });
const result: HoldingsPeriodReplay = {
  status: "replayed", summary: "The costliest 21 sessions in a row were 2020-02-19 to 2020-03-19.", modelVersion: "holdings-period-replay/1", asOf: "2026-11-24T21:00:00Z", currency: "USD", portfolioValue: 100000, assumptions,
  from: "2020-02-19", to: "2020-03-19", sessions: 21, skippedSessions: 0, coveredGrossShare: 1, current: measure(-4100, -8000, "2020-03-12"), proposed: null, proposalUnavailable: null,
  path: [{ date: "2020-02-19", change: 0, proposedChange: null }, { date: "2020-03-12", change: -8000, proposedChange: null }, { date: "2020-03-19", change: -4100, proposedChange: null }], holdings: [],
  search: { stretchSessions: 21, from: "2016-11-24", to: "2026-11-24", compared: 900, worst: [stretch("2020-02-19", "2020-03-19"), stretch("2018-12-01", "2018-12-24")], worstAfterTrades: null },
  checks: [], methodology: [], limitations: [], inputDigest: null
};
const summary: HoldingsReplayRecordSummary = { recordId: ID, name: "Costliest month", note: null, keptAt: "2026-11-24T21:00:05Z", keptBy: "ops", source: "paper", assumptions, from: "2020-02-19", to: "2020-03-19", currency: "USD", endChange: -4100, worstChange: -8000, leftOut: 1 };
const record: HoldingsReplayRecord = { recordId: ID, name: "Costliest month", note: null, keptAt: summary.keptAt, keptBy: "ops", source: "paper", result, contentDigest: "d".repeat(64) };
const compared: HoldingsReplaySince = {
  recordId: ID, name: "Costliest month", keptAt: summary.keptAt, asOf: "2026-12-24T14:00:03Z", summary: "That is 600.00 USD worse.", modelVersion: "holdings-period-replay/1", keptModelVersion: "holdings-period-replay/1", reproduced: true, reproductionNote: null,
  currencyThen: "USD", currency: "USD", assumptions: { ...assumptions, from: "2020-02-19", to: "2020-03-19", stretchSessions: null }, from: "2020-02-19", to: "2020-03-19",
  then: measure(-4100, -8000, "2020-03-12"), now: measure(-4700, 0, null), difference: { total: -600, fromHoldings: -1800, fromMarket: 800, fromBoth: 400, fromCoverage: 0 },
  rows: [{ symbol: "AAA", status: "held", quantityThen: 100, quantityNow: 150, changeThen: -4000, changeNow: -4800, difference: { total: -800, fromHoldings: -2000, fromMarket: 800, fromBoth: 400, fromCoverage: 0 }, reason: null }],
  checks: ["Stored closes for AAA have changed since."], methodology: ["The closes are the kept ones."]
};

const open = (path = "/portfolio") => render(<MemoryRouter initialEntries={[path]}><PortfolioPeriodReplayPanel /></MemoryRouter>);

beforeEach(() => {
  vi.resetAllMocks();
  run.mockResolvedValue(result);
  list.mockResolvedValue({ records: [summary], unreadable: 0, notShown: 0 });
  read.mockResolvedValue(record);
  keep.mockResolvedValue(record);
  since.mockResolvedValue(compared);
});

describe("kept replays", () => {
  it("keeps the replay on screen and shows it as kept, without offering stretches that were not kept", async () => {
    open("/portfolio?fundAccountId=abc&replayMode=worst");
    const form = await screen.findByRole("form", { name: "Keep this replay" });
    expect(screen.getByRole("button", { name: "Replay 2018-12-01 to 2018-12-24" })).toBeInTheDocument();
    fireEvent.change(within(form).getByLabelText("Name"), { target: { value: "Costliest month" } });
    fireEvent.click(within(form).getByRole("button", { name: "Keep this replay" }));

    const kept = await screen.findByRole("region", { name: "Costliest month as kept" });
    expect(keep).toHaveBeenCalledWith({ replay: assumptions, name: "Costliest month", note: null }, "abc", expect.anything());
    expect(within(kept).getByRole("table", { name: "Costliest stretches for these holdings" })).toHaveTextContent("Not kept");
    expect(within(kept).queryByRole("button", { name: /^Replay / })).not.toBeInTheDocument();
    expect(within(kept).getByRole("table", { name: "Replay figures" })).toHaveTextContent("-8,000.00 USD");
    expect(within(kept).getByRole("table", { name: "Replay figures" })).toHaveTextContent("Holdings then");
    expect(within(kept).queryByText("Holdings now")).not.toBeInTheDocument();
  });

  it("compares the same period on today's holdings, low point included, and explains the difference", async () => {
    const { container } = open();
    const row = within(await screen.findByRole("table", { name: "Kept replays" })).getByRole("row", { name: /Costliest month/ });
    expect(row).toHaveTextContent("2020-02-19 to 2020-03-19, costliest 21 days");
    expect(row).toHaveTextContent("1 left out");
    fireEvent.click(within(row).getByRole("button", { name: "Compare Costliest month with today" }));

    const view = await screen.findByRole("region", { name: "Costliest month against today" });
    const sides = within(view).getByRole("table", { name: "Kept holdings against today's" });
    expect(within(sides).getByRole("row", { name: /Change by the end/ })).toHaveTextContent("-4,100.00 USD-4,700.00 USD");
    expect(within(sides).getByRole("row", { name: /Day of the lowest point/ })).toHaveTextContent("2020-03-12Never below the start");
    expect(view).toHaveTextContent("Why the change by the end differs by -600.00 USD");
    expect(view).toHaveTextContent("Stored closes for AAA have changed since.");
    expect(run).not.toHaveBeenCalled();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("runs one again on today's holdings and deletes one after confirming", async () => {
    erase.mockResolvedValue(null);
    open("/portfolio?fundAccountId=abc");
    fireEvent.click(await screen.findByRole("button", { name: "Run Costliest month on today's holdings" }));
    await waitFor(() => expect(run).toHaveBeenCalledTimes(1));
    expect(run.mock.calls[0][0]).toEqual(assumptions);

    fireEvent.click(screen.getByRole("button", { name: "Delete Costliest month" }));
    fireEvent.click(within(await screen.findByRole("dialog", { name: "Delete Costliest month?" })).getByRole("button", { name: "Delete for good" }));
    await waitFor(() => expect(erase).toHaveBeenCalledExactlyOnceWith(ID, "abc", expect.anything()));
    await waitFor(() => expect(list).toHaveBeenCalledTimes(2));
  });

  it("describes only what is not the default", () => {
    const from = "2020-02-19";
    const to = "2020-03-23";
    expect(describeReplay({ from, to, assumptions: { ...assumptions, stretchSessions: null } })).toBe("2020-02-19 to 2020-03-23");
    expect(describeReplay({ from, to, assumptions: { ...assumptions, stretchSessions: null, priceBasis: "as-traded", barSource: "alpha", optionRatePercent: 5, optionDividendYieldPercent: 1.5 } }))
      .toBe("2020-02-19 to 2020-03-23, closes as traded, from alpha, option rate 5%, option dividend yield 1.5%");
    expect(describeReplay({ from, to, assumptions: { ...assumptions, stretchSessions: null, volatilityChangePoints: 15, standIns: [{ symbol: "ABNB", movesLike: "QQQ" }], trades: [{ symbol: "AAPL", quantity: 1 }] } }))
      .toBe("2020-02-19 to 2020-03-23, volatility +15 points, ABNB moved like QQQ, 1 trade tried");
  });
});
