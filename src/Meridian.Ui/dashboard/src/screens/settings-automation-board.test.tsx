import { render, screen, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getAutomationBoard } from "@/lib/api/operations-visibility.api";
import { AutomationBoardPanel } from "@/screens/settings-automation-board";
import type { AutomationBoard, AutomationSchedule } from "@/types/operations-visibility";

vi.mock("@/lib/api/operations-visibility.api", () => ({ getAutomationBoard: vi.fn() }));

const schedule = (overrides: Partial<AutomationSchedule>): AutomationSchedule => ({
  id: "nightly", name: "Nightly bars", kind: "Backfill", state: "OnSchedule", lastSuccessUtc: "2026-12-23T02:10:00Z",
  lastResult: "Completed", nextRunUtc: "2026-12-25T02:00:00Z", detail: null, ...overrides
});
const board = (overrides: Partial<AutomationBoard>): AutomationBoard => ({
  checkedAtUtc: "2026-12-24T12:00:00Z", schedules: [], notIncluded: ["Loan interest accruals"],
  sources: [{ id: "backfills", name: "Historical data backfills", state: "Read", scheduleCount: 0, missedRule: "Missed after 6 hours.", detail: null }], ...overrides
});
const show = () => render(<MemoryRouter><AutomationBoardPanel /></MemoryRouter>);

describe("AutomationBoardPanel", () => {
  beforeEach(() => { vi.mocked(getAutomationBoard).mockReset(); });

  it("puts missed schedules first, links each to its page and offers no controls", async () => {
    vi.mocked(getAutomationBoard).mockResolvedValue(board({ schedules: [
      schedule({}),
      schedule({ id: "fees", name: "Management fee", kind: "FundFeeJournal", state: "Missed", lastSuccessUtc: null, nextRunUtc: null, detail: "Due 2026-12-24 00:00 UTC. No run is recorded since then." })
    ] }));
    const { container } = show();
    const rows = within(await screen.findByRole("table", { name: "Scheduled work" })).getAllByRole("row").slice(1);
    expect(rows[0]).toHaveTextContent("Missed");
    expect(rows[0]).toHaveTextContent("No run is recorded since then");
    expect(rows[0]).toHaveTextContent("None recorded");
    expect(within(rows[0]).getByRole("link", { name: "Management fee" })).toHaveAttribute("href", "/accounting/fund-fees");
    expect(within(rows[1]).getByRole("link", { name: "Nightly bars" })).toHaveAttribute("href", "/data/backfills");
    expect(screen.getByRole("status")).toHaveTextContent("1 missed, blocked or failed");
    expect(screen.queryByRole("button")).not.toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("names a source that could not be read instead of saying there are no schedules", async () => {
    vi.mocked(getAutomationBoard).mockResolvedValue(board({ sources: [
      { id: "reports", name: "Scheduled reports", state: "Unavailable", scheduleCount: null, missedRule: "", detail: "These schedules could not be read." },
      { id: "maintenance", name: "Archive maintenance", state: "NotPermitted", scheduleCount: null, missedRule: "", detail: null }
    ] }));
    show();
    expect(await screen.findByText("Scheduled reports: These schedules could not be read.")).toBeInTheDocument();
    expect(screen.getByText(/do not have permission to see: Archive maintenance/)).toBeInTheDocument();
    expect(screen.queryByText("No schedules are set up.")).not.toBeInTheDocument();
  });

  it("reports a failed read without a list", async () => {
    vi.mocked(getAutomationBoard).mockRejectedValue(new Error("offline"));
    show();
    expect(await screen.findByText("Scheduled work could not be read.")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });
});
