import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api/strategy-builder.api";
import { ChangedBarsPanel, cutoffFromInput, DataCutoffField, RunDataCutoff } from "@/screens/strategy-builder-bar-versions";
import { buildBacktestRequest, createBacktestForm, type BacktestForm } from "@/screens/strategy-builder-screen.view-model";
import type { StrategyBuilderBarVersions, StrategyDefinition } from "@/types";

vi.mock("@/lib/api/strategy-builder.api", () => ({ getStrategyBuilderBarVersions: vi.fn() }));
const list = vi.mocked(api.getStrategyBuilderBarVersions);
afterEach(() => vi.clearAllMocks());

const CUTOFF = "2026-12-20T09:30:15.1234567+00:00";
const dated: BacktestForm = { ...createBacktestForm(), from: "2024-01-02", to: "2024-06-28" };
const listing: StrategyBuilderBarVersions = {
  changedSessions: 700,
  bars: [{
    symbol: "AAPL", session: "2024-01-02", source: "STOOQ", priceBasis: "Raw",
    versions: [
      { open: 184, high: 186, low: 183, close: 185, volume: 1000, receivedAtUtc: null, used: false, afterCutoff: false },
      { open: 184, high: 187, low: 183, close: 186.5, volume: 1200, receivedAtUtc: "2026-12-24T10:00:00Z", used: true, afterCutoff: false }
    ]
  }]
};

function CutoffHarness({ onChange }: { onChange: (form: BacktestForm) => void }) {
  const [form, setForm] = useState(dated);
  const change = (update: (form: BacktestForm) => BacktestForm) => setForm((current) => { const next = update(current); onChange(next); return next; });
  return (
    <>
      <DataCutoffField form={form} onFormChange={change} />
      <RunDataCutoff receivedThrough={CUTOFF} current={form.dataReceivedThrough} onFormChange={change} />
    </>
  );
}

describe("Strategy Builder data cutoff", () => {
  it("repeats a run on exactly the data it recorded, and can go back to all stored data", async () => {
    const changes: BacktestForm[] = [];
    render(<CutoffHarness onChange={(form) => changes.push(form)} />);
    await userEvent.click(screen.getByRole("button", { name: "Use this data for the next run" }));

    // The fraction of a second matters: a rounded cutoff could drop the last bars the run read.
    expect(changes.at(-1)?.dataReceivedThrough).toBe(CUTOFF);
    expect(screen.getByLabelText("Use data received up to (UTC)")).toHaveValue("2026-12-20T09:30:15");
    expect(screen.getByText("The next run uses the same data.")).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Use all stored data" }));
    expect(changes.at(-1)?.dataReceivedThrough).toBe("");
  });

  it("reads a typed time as UTC", () => {
    const changes: BacktestForm[] = [];
    render(<CutoffHarness onChange={(form) => changes.push(form)} />);
    fireEvent.change(screen.getByLabelText("Use data received up to (UTC)"), { target: { value: "2026-12-20T09:30" } });
    expect(changes.at(-1)?.dataReceivedThrough).toMatch(/^2026-12-20T09:30(:00)?(\.000)?Z$/);
    expect(cutoffFromInput("2026-12-20T09:30")).toBe("2026-12-20T09:30:00Z");
    expect(cutoffFromInput("")).toBe("");
  });

  it("sends the cutoff only when one is set, and rejects text that is not a time", () => {
    const definition = { name: "d", series: [], instruments: [] } as unknown as StrategyDefinition;
    const all = buildBacktestRequest(definition, dated);
    expect(all.ok && "dataReceivedThroughUtc" in all.request).toBe(false);
    const cut = buildBacktestRequest(definition, { ...dated, dataReceivedThrough: CUTOFF });
    expect(cut.ok && cut.request.dataReceivedThroughUtc).toBe(CUTOFF);
    expect(buildBacktestRequest(definition, { ...dated, dataReceivedThrough: "soon" })).toEqual({
      ok: false, errors: { dataReceivedThrough: "Enter a date and time, or leave it blank." }
    });
  });

  it("shows nothing for a result from a host that does not record a cutoff", () => {
    const { container } = render(<RunDataCutoff receivedThrough={undefined} current="" onFormChange={vi.fn()} />);
    expect(container).toBeEmptyDOMElement();
  });
});

describe("Revised daily bars", () => {
  const check = () => userEvent.click(screen.getByRole("button", { name: "Check for revised bars" }));

  it("lists each version, marks the one a run uses and says when the list is cut short", async () => {
    list.mockResolvedValue(listing);
    render(<ChangedBarsPanel form={{ ...dated, dataReceivedThrough: CUTOFF }} symbols={["AAPL", "AAPL", " "]} />);
    expect(list).not.toHaveBeenCalled();
    await check();

    const table = await screen.findByRole("table", { name: "Revised daily bars" });
    expect(list.mock.calls[0].slice(0, 4)).toEqual([["AAPL"], "2024-01-02", "2024-06-28", CUTOFF]);
    expect(screen.getByText(/700 daily bars changed\. The latest 1 are listed\./)).toBeInTheDocument();
    const [old, latest] = within(table).getAllByRole("listitem");
    expect(old).toHaveTextContent("Close 185.00");
    expect(old).toHaveTextContent("Volume 1,000");
    expect(old).not.toHaveTextContent("VWAP");
    expect(old).toHaveTextContent("Receipt time not recorded");
    expect(within(old).queryByText("Used")).not.toBeInTheDocument();
    expect(latest).toHaveTextContent("Close 186.50");
    expect(within(latest).getByText("Used")).toBeInTheDocument();
    expect(within(table).getByText("As traded")).toBeInTheDocument();
  });

  it("distinguishes missing, inapplicable, zero and exact fractional volume across revisions", async () => {
    const bar = listing.bars[0];
    const unmeasured = { ...bar.versions[0], volume: 0 };
    list.mockResolvedValueOnce({ changedSessions: 1, bars: [
      { ...bar, versions: [
        { ...unmeasured, volumeStatus: "Unavailable" },
        { ...unmeasured, volumeStatus: "NotApplicable" },
        { ...unmeasured, volumeStatus: "Available" },
        { ...bar.versions[1], exactVolume: "1200.0000000000000001" }
      ] }
    ] });
    render(<ChangedBarsPanel form={dated} symbols={["AAPL"]} />);
    await check();

    const [missing, inapplicable, zero, fractional] = within(await screen.findByRole("table")).getAllByRole("listitem");
    expect(missing).toHaveTextContent("Volume unavailable");
    expect(inapplicable).toHaveTextContent("Volume not applicable");
    expect(zero).toHaveTextContent("Volume 0");
    expect(fractional).toHaveTextContent("Volume 1200.0000000000000001");
  });

  it("keeps distinct feeds and decimal revisions when the displayed prices are unchanged", async () => {
    const first = listing.bars[0];
    const version = { ...first.versions[0], volume: 0 };
    const iex = { feed: "iex", tradeCount: 3 };
    const projectionProblem = "Different feeds supply bars for the same session.";
    list.mockResolvedValueOnce({ changedSessions: 2, bars: [
      { ...first, source: "ALPACA", projectionProblem, versions: [
        { ...version, exactVolume: "0.5", aggregateWindow: iex },
        { ...version, exactVolume: "0.5000000000000000000000000001", aggregateWindow: { ...iex, tradeCount: 4 }, selectedWithinSeries: true }
      ] },
      { ...first, source: "ALPACA", projectionProblem, versions: [
        { ...version, volume: 75, aggregateWindow: { feed: "sip", tradeCount: 9 }, selectedWithinSeries: true },
        { ...version, volume: 80, aggregateWindow: { feed: "sip", tradeCount: 10 }, afterCutoff: true }
      ] }
    ] });
    render(<ChangedBarsPanel form={dated} symbols={["AAPL"]} />);
    await check();
    const table = await screen.findByRole("table");
    expect(within(table).getByText("ALPACA · IEX")).toBeInTheDocument();
    expect(within(table).getByText("ALPACA · SIP")).toBeInTheDocument();
    const [early, revised, , later] = within(table).getAllByRole("listitem");
    expect(early).toHaveTextContent("Trades 3");
    expect(revised).toHaveTextContent("Trades 4");
    expect(revised).toHaveTextContent("Volume 0.5000000000000000000000000001");
    expect(revised).toHaveTextContent("Selected within series");
    expect(table).toHaveTextContent(projectionProblem);
    expect(within(table).queryByText("Used")).not.toBeInTheDocument();
    expect(later).toHaveTextContent("After the cutoff");
  });

  it("shows the price, VWAP and volume sessions and retains zero counts", async () => {
    const bar = listing.bars[0];
    list.mockResolvedValueOnce({ changedSessions: 1, bars: [
      { ...bar, source: "POLYGON", versions: [
        { ...bar.versions[0], exactVolume: "1000.5", vwapText: "185.000000000000000000000001",
          aggregateWindow: { delayed: true, priceSession: "regular", vwapSession: "regular", volumeSession: "full", tradeCount: 8 } },
        { ...bar.versions[1], aggregateWindow: { tradeCount: 0 } }
      ] }
    ] });
    render(<ChangedBarsPanel form={dated} symbols={["AAPL"]} />);
    await check();
    const [observed, empty] = within(await screen.findByRole("table")).getAllByRole("listitem");
    expect(observed).toHaveTextContent("Close 185.00 (regular session)");
    expect(observed).toHaveTextContent("Volume 1000.5 (full session)");
    expect(observed).toHaveTextContent("VWAP 185.000000000000000000000001 (regular session)");
    expect(observed).toHaveTextContent("Delayed");
    expect(empty).toHaveTextContent("Trades 0");
    expect(empty).not.toHaveTextContent("VWAP");
  });

  it("clears the list when the dates change, because another version may then be used", async () => {
    list.mockResolvedValue(listing);
    const { rerender } = render(<ChangedBarsPanel form={dated} symbols={["AAPL"]} />);
    await check();
    await screen.findByRole("table");
    rerender(<ChangedBarsPanel form={{ ...dated, from: "2024-02-01" }} symbols={["AAPL"]} />);
    await waitFor(() => expect(screen.queryByRole("table")).not.toBeInTheDocument());
  });

  it("says when nothing changed, and why a list could not be read", async () => {
    list.mockResolvedValueOnce({ changedSessions: 0, bars: [] }).mockResolvedValueOnce({ changedSessions: 0, bars: [], error: "The stored bars could not be read: damaged." })
      .mockRejectedValueOnce(new Error("offline"));
    render(<ChangedBarsPanel form={dated} symbols={["AAPL"]} />);
    await check();
    expect(await screen.findByText("No stored bars changed for these instruments and dates.")).toBeInTheDocument();
    await check();
    expect(await screen.findByText(/could not be listed\. The stored bars could not be read: damaged\./)).toBeInTheDocument();
    await check();
    expect(await screen.findByText(/could not be listed\. offline/)).toBeInTheDocument();
  });

  it("asks for dates before it can check", () => {
    render(<ChangedBarsPanel form={createBacktestForm()} symbols={["AAPL"]} />);
    expect(screen.getByRole("button", { name: "Check for revised bars" })).toBeDisabled();
    expect(screen.getAllByText("Choose the run's dates first.").length).toBeGreaterThan(0);
  });
});
