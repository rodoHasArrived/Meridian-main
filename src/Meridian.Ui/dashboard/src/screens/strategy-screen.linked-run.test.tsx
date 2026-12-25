import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Route, Routes } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import { StrategyBuilderHistoryPanel } from "@/screens/strategy-builder-history";
import { StrategyScreen } from "@/screens/strategy-screen";
import { renderWithRouter } from "@/test/render";
import type { StrategyRunRecord, StrategyWorkspaceResponse } from "@/types";

vi.mock("@/lib/api", async (original) => ({
  ...await original<typeof import("@/lib/api")>(),
  getStrategyRunRecord: vi.fn(), getRunReviewPacket: vi.fn(), getStrategyBuilderPublication: vi.fn()
}));

function run(id: string, strategyName: string): StrategyRunRecord {
  return {
    id, strategyName, engine: "MeridianNative", mode: "backtest", status: "Completed", dataset: "Stored daily bars", window: "90d",
    pnl: "Unavailable", sharpe: "Unavailable", lastUpdated: "2m ago", notes: ""
  };
}

const library: StrategyWorkspaceResponse = { metrics: [], runs: [run("run-1", "Recent run")] };

describe("a link to a run the strategy library does not list", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    // The dialog's own evidence is not under test; it must open without it.
    vi.mocked(api.getRunReviewPacket).mockRejectedValue(new Error("not under test"));
  });

  it("opens from the Strategy Builder link and can be picked for comparison", async () => {
    vi.mocked(api.getStrategyBuilderPublication).mockResolvedValue({ status: "Published", evidenceId: "e-1", runId: "builder-1" });
    vi.mocked(api.getStrategyRunRecord).mockResolvedValue(run("builder-1", "Buy the dip"));
    renderWithRouter(
      <Routes>
        <Route path="/strategy/builder" element={<StrategyBuilderHistoryPanel definitionId="dip" evidenceId="e-1"
          recordedAt="2026-03-02T14:00:00Z" waitingReason={null} onChecked={vi.fn()} />} />
        <Route path="/strategy/promotions" element={<StrategyScreen data={library} />} />
      </Routes>, { initialEntries: ["/strategy/builder"] });
    await userEvent.click(await screen.findByRole("link", { name: "Open the run in strategy history" }));

    const dialog = await screen.findByRole("dialog");
    expect(within(dialog).getByRole("heading", { name: /Buy the dip/ })).toBeInTheDocument();
    expect(api.getStrategyRunRecord).toHaveBeenCalledWith("builder-1", expect.anything());
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    expect(screen.getByText(/was not among the recent runs/)).toHaveTextContent("builder-1");
    const pick = screen.getByRole("checkbox", { name: /Buy the dip/ });
    await userEvent.click(pick);
    expect(pick).toBeChecked();
  });

  it("says so when the run does not exist or cannot be read, and reads it again on request", async () => {
    vi.mocked(api.getStrategyRunRecord)
      .mockRejectedValueOnce(new Error("offline"))
      .mockRejectedValueOnce(new ApiError({ path: "/run", status: 404 }));
    renderWithRouter(<StrategyScreen data={library} />, { initialEntries: ["/strategy/promotions?runId=gone"] });
    expect(await screen.findByText(/could not be read/)).toHaveTextContent("gone");
    await userEvent.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByText(/was not found, or you do not have access/)).toBeInTheDocument();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("asks for nothing when the library already lists the run", async () => {
    renderWithRouter(<StrategyScreen data={library} />, { initialEntries: ["/strategy/promotions?runId=run-1"] });
    expect(await screen.findByRole("dialog")).toBeInTheDocument();
    expect(api.getStrategyRunRecord).not.toHaveBeenCalled();
  });
});
