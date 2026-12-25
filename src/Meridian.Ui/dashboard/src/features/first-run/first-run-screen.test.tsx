import { act, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { WORKSTATION_API_ENDPOINTS } from "@/lib/workstation-endpoints";
import { renderWithRouter } from "@/test/render";
import { FirstRunScreen } from "./first-run-screen";
import type { FirstRunStatus } from "./types";

vi.mock("@/lib/api", () => ({ apiGetJson: vi.fn(), apiPostJson: vi.fn() }));

const status: FirstRunStatus = {
  isComplete: false,
  goal: null,
  starterKitId: null,
  dataChoice: null,
  workspace: { id: "setup", name: "Workspace", isSample: false, badge: "", safetyMessage: "", samplePackVersion: "" },
  starterKits: [],
  outcomes: [],
  recommendedActions: [],
  sampleWorkspace: null
};

beforeEach(() => vi.resetAllMocks());

describe("FirstRunScreen status loading", () => {
  it("shows an accessible failure and retries into the welcome screen", async () => {
    const user = userEvent.setup();
    vi.mocked(apiGetJson).mockRejectedValueOnce(new Error("Host unavailable")).mockResolvedValueOnce(status);
    const { container } = renderWithRouter(<FirstRunScreen />);

    expect(await screen.findByRole("alert")).toHaveTextContent("Host unavailable");
    expect(screen.queryByText("Preparing Meridian…")).not.toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
    await user.click(screen.getByRole("button", { name: "Retry" }));

    expect(await screen.findByRole("heading", { name: "Welcome to Meridian" })).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(apiGetJson).toHaveBeenCalledTimes(2);
    expect(apiGetJson).toHaveBeenLastCalledWith(WORKSTATION_API_ENDPOINTS.firstRunStatus, { signal: expect.any(AbortSignal) });
  });

  it("shows progress during retry and permits another retry after a repeated failure", async () => {
    const user = userEvent.setup();
    let rejectRetry!: (reason: Error) => void;
    vi.mocked(apiGetJson)
      .mockRejectedValueOnce(new Error("First failure"))
      .mockImplementationOnce(() => new Promise((_resolve, reject) => { rejectRetry = reject; }));
    renderWithRouter(<FirstRunScreen />);

    await user.click(await screen.findByRole("button", { name: "Retry" }));
    expect(screen.getByRole("status")).toHaveTextContent("Loading workspace setup");
    expect(screen.queryByRole("button", { name: "Retry" })).not.toBeInTheDocument();
    await act(async () => rejectRetry(new Error("Second failure")));
    expect(await screen.findByRole("alert")).toHaveTextContent("Second failure");
    expect(screen.getByRole("button", { name: "Retry" })).toBeEnabled();
    expect(apiGetJson).toHaveBeenCalledTimes(2);
  });

  it("uses supplied status without making another status request", () => {
    renderWithRouter(<FirstRunScreen initialStatus={status} />);
    expect(screen.getByRole("heading", { name: "Welcome to Meridian" })).toBeInTheDocument();
    expect(apiGetJson).not.toHaveBeenCalled();
  });

  it("ignores the abort rejection when navigation unmounts the screen", async () => {
    let rejectRead!: (reason: unknown) => void;
    vi.mocked(apiGetJson).mockReturnValue(new Promise((_, reject) => { rejectRead = reject; }));
    const { unmount } = renderWithRouter(<FirstRunScreen />);
    expect(screen.getByText("Preparing Meridian…")).toBeVisible();
    const options = vi.mocked(apiGetJson).mock.calls[0][1];
    expect(options?.signal).toBeInstanceOf(AbortSignal);
    expect(options?.signal?.aborted).toBe(false);

    unmount();

    expect(options?.signal?.aborted).toBe(true);
    await act(async () => rejectRead(new DOMException("Navigation cancelled", "AbortError")));
  });

  it("aborts a pending status read on unmount", async () => {
    vi.mocked(apiGetJson).mockImplementation(() => new Promise(() => {}));
    const { unmount } = renderWithRouter(<FirstRunScreen />);
    await waitFor(() => expect(apiGetJson).toHaveBeenCalledTimes(1));
    const options = vi.mocked(apiGetJson).mock.calls[0][1];
    expect(options?.signal?.aborted).toBe(false);
    unmount();
    expect(options?.signal?.aborted).toBe(true);
  });
});

describe("saved workspace setup", () => {
  const artifact = { name: "Sample", status: "Illustrative", detail: "", route: "/reporting/run" };
  const saved: FirstRunStatus = {
    ...status, isComplete: true, goal: "research-strategies", starterKitId: "strategy-research", dataChoice: "sample",
    workspace: { ...status.workspace, isSample: true, badge: "SAMPLE · PAPER" },
    starterKits: [{ id: "strategy-research", goal: "research-strategies", name: "Research desk", description: "Research", defaultRoute: "/strategy" }],
    sampleWorkspace: {
      headline: "Sample workspace", summary: "Illustrative portfolio", provenance: "Seeded",
      portfolioName: "Demo", portfolioValue: 120, cash: 20, unrealizedPnl: 5,
      holdings: [], watchlist: [], reconciliationBreaks: [], report: artifact, strategy: artifact,
      marketHistory: { symbols: [], sessions: 0, route: "/data" }, highlights: []
    }
  };

  it("reopens a saved setup read-only, explains missing evidence and retries with the saved choices", async () => {
    const user = userEvent.setup();
    vi.mocked(apiGetJson).mockResolvedValueOnce(saved);
    vi.mocked(apiPostJson).mockResolvedValueOnce({
      ...saved, sampleWorkspace: { ...saved.sampleWorkspace, highlights: [{ label: "Strategy", value: "1 paper run", detail: "Loaded", route: "/strategy" }] }
    });
    renderWithRouter(<FirstRunScreen />);
    expect(await screen.findByRole("heading", { name: "Sample workspace" })).toBeVisible();
    expect(screen.getByText(/no saved setup confirmation/)).toHaveTextContent("sample reconciliation cases or the paper strategy run");
    expect(apiPostJson).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: "Review setup choices" }));
    expect(screen.getByRole("button", { name: /Research and test strategies/ })).toHaveAttribute("aria-pressed", "true");
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(screen.getByRole("button", { name: /Use sample data/ })).toHaveAttribute("aria-pressed", "true");
    await user.click(screen.getByRole("button", { name: "Continue" }));
    expect(screen.getByText(/stores shared by this host/)).toBeVisible();
    expect(apiPostJson).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: "Apply setup choices" }));
    expect(apiPostJson).toHaveBeenCalledWith(WORKSTATION_API_ENDPOINTS.firstRunComplete, {
      goal: saved.goal, starterKitId: saved.starterKitId, dataChoice: "sample", useSampleData: true
    });
    expect(await screen.findByText("1 paper run")).toBeVisible();
    expect(screen.getByText(/no saved setup confirmation/)).not.toHaveTextContent("paper strategy run");
  });
});

describe("FirstRunScreen connection choices", () => {
  it("asks for a broker and market data separately", async () => {
    const user = userEvent.setup();
    renderWithRouter(<FirstRunScreen initialStatus={{ ...status, isComplete: true, dataChoice: "provider", goal: "collect-market-data" }} />);
    await user.click(screen.getByRole("button", { name: "Review setup choices" }));
    await user.click(screen.getByRole("button", { name: /Continue/ }));
    expect(screen.getByRole("button", { name: /^Connect a broker/ })).toHaveAttribute("aria-pressed", "false");
    expect(screen.getByRole("button", { name: /^Connect market data/ })).toHaveAttribute("aria-pressed", "true");
    expect(screen.queryByRole("button", { name: /Connect a provider/ })).not.toBeInTheDocument();
  });
});
