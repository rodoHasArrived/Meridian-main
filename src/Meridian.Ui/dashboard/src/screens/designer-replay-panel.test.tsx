import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { DesignerReplayPanel } from "./designer-replay-panel";

vi.mock("@/lib/api", () => ({ apiGetJson: vi.fn(), apiPostJson: vi.fn() }));

it("edits the server document in place, inspects the trace and clears stale results", async () => {
  const user = userEvent.setup();
  vi.mocked(apiGetJson).mockResolvedValue([{
    templateId: "staged-rotation",
    document: {
      documentId: "server-id", universe: ["AAA", "BBB"],
      cells: [{ cellId: "enter", kind: "entry-rule", label: "Breakout", source: "PRICE > HIGH_5D" }]
    }
  }]);
  vi.mocked(apiPostJson).mockResolvedValue({
    revision: "revision-1", inputHash: "hash-1",
    rows: [{ date: "2026-01-05", cash: 10000, equity: 10000, orders: [], holdings: {},
      decisions: [{ symbol: "AAA", cellId: "enter", outcome: "fail" }] }]
  });
  render(<DesignerReplayPanel />);
  await user.click(screen.getByText(/Historical replay ·/));
  await user.click(screen.getByRole("button", { name: "Load staged rotation" }));
  const entry = await screen.findByLabelText("Breakout");
  await user.type(entry, " * 1.02");
  await user.click(screen.getByRole("button", { name: "Replay observations" }));
  expect(apiPostJson).toHaveBeenCalledWith("/api/workstation/strategy/designer/replay", expect.objectContaining({
    document: expect.objectContaining({
      documentId: "server-id",
      cells: [expect.objectContaining({ source: "PRICE > HIGH_5D * 1.02" })]
    }),
    sessions: expect.arrayContaining([{ date: "2026-01-05", marks: { AAA: 100, BBB: 50 } }])
  }), { allowDevelopmentFallback: false });
  await user.click(await screen.findByText("Trace (1)"));
  expect(screen.getByText("AAA · enter · fail")).toBeVisible();
  await user.click(screen.getByRole("button", { name: "Pin as baseline" }));
  expect(screen.getByText(/Identical inputs/)).toBeVisible();
  const download = screen.getByRole("link", { name: "Download replay inputs" });
  expect(decodeURIComponent(download.getAttribute("href")!)).toContain("PRICE > HIGH_5D * 1.02");
  await user.clear(entry);
  expect(screen.queryByRole("table")).toBeNull();
});
