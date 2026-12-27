import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { checkReconciliationMatch } from "@/lib/api/reconciliation-adjustment.api";
import { ApiError } from "@/lib/api-errors";
import type { ReconciliationBreakQueueItem } from "@/types";
import { ReconciliationMatchCheck } from "./reconciliation-match-check";

vi.mock("@/lib/api/reconciliation-adjustment.api", () => ({ checkReconciliationMatch: vi.fn() }));

const item = {
  breakId: "case-1", runId: "run-1", sourceImportId: "run-1", sourceType: "statement", status: "InReview", version: 4,
  adjustmentReview: { journalEntryId: "journal-1", status: "Posted", lines: [], currency: "USD" }, evidenceLinks: ["manual-journal://fund/journal-1"]
} as unknown as ReconciliationBreakQueueItem;
const link = "match-check://run-1?journal=journal-1&at=20261224T101500Z&matched=3&unmatched=1&same=no";

describe("ReconciliationMatchCheck", () => {
  // A function returned from beforeEach runs as teardown, so this hook must not return the mock.
  beforeEach(() => { vi.mocked(checkReconciliationMatch).mockReset(); });

  it("checks again after posting and hands back the case, which stays open", async () => {
    const updated = { ...item, version: 5, evidenceLinks: [...item.evidenceLinks!, link] };
    vi.mocked(checkReconciliationMatch).mockResolvedValue({ break: updated, matchCount: 3, breakCount: 1, agreesWithRetainedRun: false, checkedAtUtc: "2026-12-24T10:15:00Z" });
    const onUpdated = vi.fn();
    const view = render(<ReconciliationMatchCheck item={item} disabled={false} onUpdated={onUpdated} />);
    await userEvent.click(screen.getByRole("button", { name: "Check the match again" }));
    expect(checkReconciliationMatch).toHaveBeenCalledExactlyOnceWith("case-1", 4);
    expect(onUpdated).toHaveBeenCalledWith(updated);
    view.rerender(<ReconciliationMatchCheck item={updated} disabled={false} onUpdated={onUpdated} />);
    expect(screen.getByRole("list", { name: "Kept match checks" })).toHaveTextContent(/3 matched, 1 not matched · Different from the original comparison/);
  });

  it.each([
    ["the journal is not posted", { adjustmentReview: { ...item.adjustmentReview!, status: "Approved" } }],
    ["the case is closed", { status: "Resolved" }],
    ["the case did not come from a statement", { sourceType: "three-way" }]
  ])("is not offered when %s", (_name, change) => {
    render(<ReconciliationMatchCheck item={{ ...item, ...change } as ReconciliationBreakQueueItem} disabled={false} onUpdated={vi.fn()} />);
    expect(screen.queryByRole("button")).toBeNull();
  });

  it("says why nothing was recorded", async () => {
    vi.mocked(checkReconciliationMatch).mockRejectedValue(new ApiError({ path: "/match-check", status: 409,
      detail: "The statement could not be compared again." }));
    const onUpdated = vi.fn();
    render(<ReconciliationMatchCheck item={item} disabled={false} onUpdated={onUpdated} />);
    await userEvent.click(screen.getByRole("button", { name: "Check the match again" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The statement could not be compared again.");
    expect(onUpdated).not.toHaveBeenCalled();
    expect(screen.queryByRole("list")).toBeNull();
  });
});
