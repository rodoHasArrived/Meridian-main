import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getStrategyBuilderPublication, publishStrategyBuilderEvidence } from "@/lib/api";
import type { StrategyBuilderPublication, StrategyBuilderPublicationFacts } from "@/types";
import { describeTrials, StrategyBuilderHistoryPanel } from "./strategy-builder-history";
import { describeWindowUse } from "./strategy-builder-window-use";

vi.mock("@/lib/api", () => ({ getStrategyBuilderPublication: vi.fn(), publishStrategyBuilderEvidence: vi.fn() }));

const facts: StrategyBuilderPublicationFacts = {
  dataset: "Stored daily bars from every source, not sealed", from: "2024-01-01", to: "2024-12-31", symbols: ["SPY"],
  initialCapital: 100000, slippageBasisPoints: 5, commissionPerShare: 0.005, commissionMinimum: 1, corporateActions: "CashEventsOnly",
  fillCount: 4, trialCount: 12, providerAgreement: "Not established: no comparison of data sources is recorded with these settings.",
  reproduction: "NotRunAgain", notRetained: ["No daily equity curve."], promotionNote: "It cannot be promoted to paper or live."
};
const ready: StrategyBuilderPublication = { status: "Ready", evidenceId: "e-1", facts };

const onAdded = vi.fn();

function panel(onChecked: () => void, version: unknown, waitingReason: string | null = null) {
  return (
    <MemoryRouter>
      <StrategyBuilderHistoryPanel definitionId="dip" evidenceId="e-1" recordedAt="2026-03-02T14:00:00Z" waitingReason={waitingReason}
        version={version} onChecked={onChecked} onAdded={onAdded} />
    </MemoryRouter>
  );
}

function show(waitingReason: string | null = null) {
  const onChecked = vi.fn();
  render(panel(onChecked, 1, waitingReason));
  return onChecked;
}

/** Reads the research file again after every request, as the evidence panel does. */
function ReloadingPanel() {
  const [version, setVersion] = useState(1);
  return panel(() => setVersion((value) => value + 1), version);
}

describe("StrategyBuilderHistoryPanel", () => {
  beforeEach(() => vi.resetAllMocks());

  it("shows what the run rests on and that it cannot be promoted before anything is added", async () => {
    vi.mocked(getStrategyBuilderPublication).mockResolvedValue(ready);
    show();
    expect(await screen.findByText("It cannot be promoted to paper or live.")).toBeInTheDocument();
    expect(screen.getByText("12 distinct, counted for this definition")).toBeInTheDocument();
    expect(screen.getByText("Stored daily bars from every source, not sealed")).toBeInTheDocument();
    expect(screen.getByText("No daily equity curve.")).toBeInTheDocument();
    expect(screen.getByText("Not run again yet. Adding the backtest runs it again first.")).toBeInTheDocument();
    expect(publishStrategyBuilderEvidence).not.toHaveBeenCalled();
  });

  it("adds the run on request and links to it", async () => {
    vi.mocked(getStrategyBuilderPublication).mockResolvedValue(ready);
    vi.mocked(publishStrategyBuilderEvidence).mockResolvedValue({
      status: "Published", evidenceId: "e-1", runId: "builder-1", facts: { ...facts, reproduction: "Reproduced" }
    });
    const onChecked = show();
    await userEvent.click(await screen.findByRole("button", { name: "Add to strategy history" }));
    expect(await screen.findByRole("status")).toHaveTextContent("Added to strategy history.");
    expect(screen.getByRole("link", { name: "Open the run in strategy history" })).toHaveAttribute("href", "/strategy/promotions?runId=builder-1");
    expect(screen.queryByRole("button", { name: "Add to strategy history" })).not.toBeInTheDocument();
    await waitFor(() => expect(onChecked).toHaveBeenCalledOnce());
    expect(onAdded).toHaveBeenCalledOnce();
  });

  it("keeps the facts and gives the reason when the backtest no longer matches", async () => {
    vi.mocked(getStrategyBuilderPublication).mockResolvedValue(ready);
    vi.mocked(publishStrategyBuilderEvidence).mockResolvedValue({ status: "Blocked", evidenceId: "e-1", error: "The backtest gives a different result now." });
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Add to strategy history" }));
    expect(await screen.findByText("The backtest gives a different result now.")).toBeInTheDocument();
    expect(screen.getByText("SPY")).toBeInTheDocument();
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
    expect(onAdded).not.toHaveBeenCalled();
  });

  it("asks again when the backtest is run again, so a cleared difference can be added", async () => {
    vi.mocked(getStrategyBuilderPublication)
      .mockResolvedValueOnce({ status: "Blocked", evidenceId: "e-1", facts: { ...facts, reproduction: "Diverged" }, error: "The latest re-run gave a different result." })
      .mockResolvedValueOnce({ ...ready, facts: { ...facts, reproduction: "Reproduced" } });
    const { rerender } = render(panel(vi.fn(), 1));
    expect(await screen.findByText(/The latest re-run gave a different result/)).toHaveTextContent("use Run again on its row");
    rerender(panel(vi.fn(), 2));
    expect(await screen.findByRole("button", { name: "Add to strategy history" })).toBeInTheDocument();
    expect(screen.queryByText(/The latest re-run gave a different result/)).not.toBeInTheDocument();
  });

  it("offers to check again when the backtest is blocked or could not be checked", async () => {
    vi.mocked(getStrategyBuilderPublication)
      .mockRejectedValueOnce(new Error("offline"))
      .mockResolvedValueOnce({ status: "Blocked", evidenceId: "e-1", facts, error: "The saved definition has changed." })
      .mockResolvedValueOnce(ready);
    show();
    expect(await screen.findByRole("alert")).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Check again" }));
    expect(await screen.findByText("The saved definition has changed.")).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Check again" }));
    expect(await screen.findByRole("button", { name: "Add to strategy history" })).toBeInTheDocument();
  });

  it("keeps the reason for a refusal the server does not remember, and lets it be tried again", async () => {
    vi.mocked(getStrategyBuilderPublication).mockResolvedValue(ready);
    vi.mocked(publishStrategyBuilderEvidence).mockResolvedValue({ status: "Blocked", evidenceId: "e-1", error: "It could not be checked." });
    render(<ReloadingPanel />);
    await userEvent.click(await screen.findByRole("button", { name: "Add to strategy history" }));
    await waitFor(() => expect(getStrategyBuilderPublication).toHaveBeenCalledTimes(2));
    expect(await screen.findByText("The last request to add it did not succeed")).toBeInTheDocument();
    expect(screen.getByText("It could not be checked.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Add to strategy history" })).toBeEnabled();
  });

  it("cannot be used while another request runs", async () => {
    vi.mocked(getStrategyBuilderPublication).mockResolvedValue(ready);
    show("Wait for the current request to finish.");
    const button = await screen.findByRole("button", { name: /Add to strategy history/ });
    await userEvent.click(button);
    expect(publishStrategyBuilderEvidence).not.toHaveBeenCalled();
  });

  it("says the record changed, and still links the run, when a run was added from it earlier", async () => {
    vi.mocked(getStrategyBuilderPublication).mockResolvedValue({
      status: "Published", evidenceId: "e-1", facts: null, runId: "builder-1", error: "The record has changed since its backtest was added."
    });
    show();
    expect(await screen.findByText("The record has changed")).toBeInTheDocument();
    expect(screen.queryByText("This backtest cannot be added")).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open the run in strategy history" })).toBeInTheDocument();
  });

  it("does not present an unreadable count as zero", () => {
    expect(describeTrials(null)).toBe("Not known: the count could not be read");
    expect(describeTrials(0)).toBe("0 distinct, counted for this definition");
  });
});

describe("describeWindowUse", () => {
  it("says nothing when no other definition is on record", () => {
    expect(describeWindowUse(null)).toEqual([]);
  });

  it("states how many definitions and variants used the window, and keeps unknown use apart", () => {
    const lines = describeWindowUse({ definitions: 2, variants: 14, definitionsWithoutWindow: 1, variantsWithoutWindow: 3, unreadableDefinitions: 1 });
    expect(lines[0]).toContain("already used by 2 other definitions / 14 variants");
    expect(lines[1]).toContain("3 earlier variants");
    expect(lines[1]).toContain("is not known");
    expect(lines[2]).toContain("could not be read");
  });
});
