import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { ReconciliationCaseDiscussion, type CaseDiscussionServices } from "./accounting-screen.case-discussion";
import { ApiError } from "@/lib/api-errors";
import type { ReconciliationBreakQueueItem, ReconciliationCaseworkOperationResult } from "@/types";

function item(id = "case-a", version = 3): ReconciliationBreakQueueItem {
  return { breakId: id, version, comments: [], assignedTo: null } as unknown as ReconciliationBreakQueueItem;
}
function success(updated: ReconciliationBreakQueueItem): ReconciliationCaseworkOperationResult {
  return { item: updated, outcome: { state: "Succeeded", issues: [] } } as unknown as ReconciliationCaseworkOperationResult;
}
function services(): CaseDiscussionServices {
  return { read: vi.fn().mockResolvedValue(item()), comment: vi.fn().mockResolvedValue(success(item("case-a", 4))), assign: vi.fn().mockResolvedValue(success(item("case-a", 4))) };
}
async function open() {
  fireEvent.click(screen.getByText("Discussion and assignment"));
  await screen.findByText("No retained comments.");
}

it("routes to just a team and requires an explicit destination", async () => {
  const api = services();
  vi.mocked(api.read).mockResolvedValue({ ...item(), assignmentOperators: ["trader"],
    permittedCommands: [{ action: "Assign", enabled: true, disabledReason: null }] });
  render(<ReconciliationCaseDiscussion breakId="case-a" services={api} />);
  await open();
  fireEvent.change(screen.getByLabelText("Assignment reason"), { target: { value: "Settlement query" } });
  expect(screen.getByRole("button", { name: "Assign case" })).toBeDisabled();
  fireEvent.change(screen.getByLabelText("Team"), { target: { value: "Trading Ops" } });
  fireEvent.click(screen.getByRole("button", { name: "Assign case" }));
  await screen.findByText("Assignment retained in case history.");
  expect(api.assign).toHaveBeenCalledWith(expect.objectContaining({
    action: "Assign", assignee: null, expectedVersion: 3, handoff: { team: "Trading Ops", comment: null, followUpDueDate: null }
  }));
});

it("shows the server restriction and prevents assignment or comments on a read-only case", async () => {
  const api = services();
  vi.mocked(api.read).mockResolvedValue({ ...item(),
    permittedCommands: [{ action: "Assign", enabled: false, disabledReason: "Requires operations permission." }] });
  render(<ReconciliationCaseDiscussion breakId="case-a" services={api} />);
  await open();
  expect(screen.getByText("Requires operations permission.")).toBeInTheDocument();
  expect(screen.getByLabelText("Comment")).toBeDisabled();
  expect(screen.queryByRole("button", { name: "Assign case" })).not.toBeInTheDocument();
  expect(api.assign).not.toHaveBeenCalled();
});

it("submits retained case version and explicit mention IDs without resolving the case", async () => {
  const api = services(); const updated = vi.fn();
  render(<ReconciliationCaseDiscussion breakId="case-a" services={api} onUpdated={updated} />);
  await open();
  fireEvent.change(screen.getByLabelText("Comment"), { target: { value: "Reviewed retained variance evidence." } });
  fireEvent.change(screen.getByLabelText("Mention operator IDs (comma separated)"), { target: { value: "op-one, op-two, op-one" } });
  fireEvent.click(screen.getByRole("button", { name: "Add comment" }));
  await screen.findByText("Comment retained in case history.");
  expect(api.comment).toHaveBeenCalledWith(expect.objectContaining({ breakId: "case-a", action: "AddComment", expectedVersion: 3, note: "Reviewed retained variance evidence.", mentions: ["op-one", "op-two"] }));
  expect(updated).toHaveBeenCalledWith(expect.objectContaining({ version: 4 }));
  expect(api.assign).not.toHaveBeenCalled();
});

it("retries an uncertain comment with its original command identity", async () => {
  const api = services();
  vi.mocked(api.comment).mockRejectedValueOnce(new Error("Connection interrupted"));
  render(<ReconciliationCaseDiscussion breakId="case-a" services={api} />);
  await open();
  fireEvent.change(screen.getByLabelText("Comment"), { target: { value: "Retain this note once." } });
  fireEvent.click(screen.getByRole("button", { name: "Add comment" }));
  fireEvent.click(await screen.findByRole("button", { name: "Retry same casework command" }));
  await screen.findByText("Comment retained in case history.");
  const calls = vi.mocked(api.comment).mock.calls;
  expect(calls).toHaveLength(2);
  expect(calls[1][0]).toEqual(calls[0][0]);
});

it.each(["retained conflict", "HTTP conflict"])("reloads a definitively rejected comment after a %s without losing its draft", async (kind) => {
  const api = services();
  vi.mocked(api.read).mockResolvedValueOnce(item()).mockResolvedValueOnce(item("case-a", 5));
  vi.mocked(api.comment).mockResolvedValue(success(item("case-a", 6)));
  if (kind === "HTTP conflict") {
    vi.mocked(api.comment).mockRejectedValueOnce(new ApiError({ path: "/case-a/comments", status: 409 }));
  } else {
    vi.mocked(api.comment).mockResolvedValueOnce({
      transitionStatus: "Conflict", errorCode: "ConcurrencyConflict", error: "Case version conflict.",
      item: item("case-a", 5), outcome: { state: "Blocked", issues: [] }
    } as unknown as ReconciliationCaseworkOperationResult);
  }
  render(<ReconciliationCaseDiscussion breakId="case-a" services={api} />);
  await open();
  fireEvent.change(screen.getByLabelText("Comment"), { target: { value: "Preserve my reviewed note." } });
  fireEvent.click(screen.getByRole("button", { name: "Add comment" }));
  const reload = await screen.findByRole("button", { name: "Reload retained case" });
  expect(screen.queryByRole("button", { name: "Retry same casework command" })).not.toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Add comment" })).toBeDisabled();
  fireEvent.click(reload);
  await waitFor(() => expect(screen.getByRole("button", { name: "Add comment" })).toBeEnabled());
  expect(api.read).toHaveBeenCalledTimes(2);
  expect(screen.getByLabelText("Comment")).toHaveValue("Preserve my reviewed note.");
  fireEvent.click(screen.getByRole("button", { name: "Add comment" }));
  await screen.findByText("Comment retained in case history.");
  const calls = vi.mocked(api.comment).mock.calls;
  expect(calls).toHaveLength(2);
  expect(calls[0][0].expectedVersion).toBe(3);
  expect(calls[1][0]).toMatchObject({ expectedVersion: 5, note: "Preserve my reviewed note." });
  expect(calls[1][0].commandId).not.toBe(calls[0][0].commandId);
  expect(calls[1][0].correlationId).not.toBe(calls[0][0].correlationId);
});

it("ignores a late previous-case read and refuses unversioned changes", async () => {
  const api = services();
  let finish!: (row: ReconciliationBreakQueueItem) => void;
  vi.mocked(api.read).mockImplementationOnce(() => new Promise((resolve) => { finish = resolve; })).mockResolvedValue({ ...item("case-b"), version: undefined });
  const view = render(<ReconciliationCaseDiscussion breakId="case-a" services={api} />);
  fireEvent.click(screen.getByText("Discussion and assignment"));
  await waitFor(() => expect(api.read).toHaveBeenCalledWith("case-a"));
  view.rerender(<ReconciliationCaseDiscussion breakId="case-b" services={api} />);
  await screen.findByText("Case version unavailable; changes are disabled.");
  await act(async () => finish({ ...item(), comments: [{ commentId: "old", body: "Foreign note", createdAt: "2026-01-01T00:00:00Z", authorId: "old", authorDisplayName: "Old operator", evidenceLinks: [], visibility: "Internal" }] }));
  expect(screen.queryByText("Foreign note")).not.toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Add comment" })).toBeDisabled();
  expect(api.comment).not.toHaveBeenCalled();
});
