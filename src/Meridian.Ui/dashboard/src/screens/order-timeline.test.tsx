import { screen, waitFor, within } from "@testing-library/react";
import { renderWithRouter as render } from "@/test/render";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { OrderTimelinePanel } from "@/screens/order-timeline";
import type { OrderTimeline } from "@/types/order-timeline";

const api = vi.hoisted(() => ({ getOrderTimeline: vi.fn() }));
vi.mock("@/lib/api/execution-workflows.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/execution-workflows.api")>()),
  ...api
}));

function timeline(overrides: Partial<OrderTimeline> = {}): OrderTimeline {
  const stages = ["Intent", "Controls", "Approval", "Submission", "BrokerAcknowledgement", "Fills", "Booking"];
  return {
    orderId: "ord-1", accountId: "acct-1", symbol: "AAPL", side: "Buy", quantity: "100", filledQuantity: "0",
    status: "PendingNew", outcome: "PendingNew", outcomeDetail: "Last processed status: PendingNew.",
    steps: stages.map((stage) => ({ stage, status: "Recorded", at: "2026-12-24T14:02:11Z", detail: `${stage} detail`, eventIds: [] })),
    unresolved: [], asOf: "2026-12-24T14:07:00Z", ...overrides
  };
}

describe("OrderTimelinePanel", () => {
  beforeEach(() => {
    api.getOrderTimeline.mockReset();
  });

  it("states an unknown broker outcome as an alert, never as finished, and says not to resend", async () => {
    const value = timeline({ outcome: "OutcomeUnknown", outcomeDetail: "No acknowledgement has been retained." });
    value.steps[4] = { ...value.steps[4]!, status: "Unknown", at: null, detail: "Outcome unknown at broker. Last confirmed: submitted at 2026-12-24 14:02:12 UTC." };
    api.getOrderTimeline.mockResolvedValue(value);

    render(<OrderTimelinePanel accountId="acct-1" orderId="ord-1" />);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Outcome unknown at broker");
    expect(alert).toHaveTextContent("Do not resend this order");
    const stages = screen.getByRole("list", { name: "Stages for ord-1" });
    expect(within(stages).getAllByRole("listitem")).toHaveLength(7);
    expect(within(stages).getByText("Outcome unknown")).toBeInTheDocument();
    expect(screen.queryByText("Filled")).not.toBeInTheDocument();
    expect(api.getOrderTimeline).toHaveBeenCalledWith("acct-1", "ord-1", expect.anything(), undefined);
  });

  it("reads the attempt it was asked for, and reads again when only the attempt changes", async () => {
    api.getOrderTimeline.mockResolvedValue(timeline());
    const view = render(<OrderTimelinePanel accountId="acct-1" orderId="ord-1" attemptId="copy" />);
    await screen.findByRole("list", { name: "Stages for ord-1" });
    expect(api.getOrderTimeline).toHaveBeenLastCalledWith("acct-1", "ord-1", expect.anything(), "copy");
    view.rerender(<OrderTimelinePanel accountId="acct-1" orderId="ord-1" attemptId="first" />);
    await waitFor(() => expect(api.getOrderTimeline).toHaveBeenLastCalledWith("acct-1", "ord-1", expect.anything(), "first"));
  });

  it("lists what is still open, such as an unconfirmed cancellation", async () => {
    api.getOrderTimeline.mockResolvedValue(timeline({
      outcome: "OutcomeUnknown", outcomeDetail: "A cancellation was requested and the broker has not confirmed it.",
      unresolved: ["A cancellation was requested and the broker has not confirmed it. The order may still fill."]
    }));

    render(<OrderTimelinePanel accountId="acct-1" orderId="ord-1" />);

    const open = await screen.findByRole("region", { name: "Still open" });
    expect(open).toHaveTextContent("The order may still fill.");
  });

  it("says nothing is known when the timeline cannot be read", async () => {
    api.getOrderTimeline.mockRejectedValue(new Error("The workstation API is not reachable"));

    render(<OrderTimelinePanel accountId="acct-1" orderId="ord-1" />);

    expect(await screen.findByRole("alert")).toHaveTextContent("Nothing is known from this view about the order's outcome.");
  });

  it("shows each fill's booking with its entry, and an unknown remainder as unknown", async () => {
    const value = timeline({ filledQuantity: "100", outcome: "Filled", booking: {
      ledgerBookId: "book-1", bookedQuantity: "40", unbookedQuantity: null,
      fills: [
        { fillId: "f-1", quantity: "40", status: "Booked", detail: "Posted to the ledger.", entries: [{ journalEntryId: "je-1", periodId: "p-1", postedAt: "2026-12-24T14:03:00Z" }] },
        { fillId: "f-2", quantity: "35", status: "NotBooked", detail: "The posted entry was reversed.", entries: [{ journalEntryId: "je-2", periodId: "p-1", postedAt: "2026-12-24T14:03:00Z", reversedBy: "je-3" }] },
        { fillId: null, quantity: "25", status: "NotChecked", detail: "Could not be looked up.", entries: [] }
      ]
    } });
    value.steps[6] = { ...value.steps[6]!, status: "NotChecked", at: null, detail: "40 of 100 booked. The rest could not be checked." };
    api.getOrderTimeline.mockResolvedValue(value);

    render(<OrderTimelinePanel accountId="acct-1" orderId="ord-1" />);

    const table = await screen.findByRole("table", { name: "Fill booking for ord-1" });
    const rows = within(table).getAllByRole("row").slice(1);
    expect(rows[0]).toHaveTextContent("Booked");
    expect(within(rows[0]!).getByRole("link", { name: "je-1" })).toHaveAttribute("href", expect.stringContaining("journalEntryId=je-1"));
    expect(rows[1]).toHaveTextContent("Not booked");
    expect(rows[1]).toHaveTextContent("(reversed)");
    expect(rows[2]).toHaveTextContent("Not checked");
    expect(screen.getByRole("region", { name: "Fill booking" })).toHaveTextContent("40 booked · not booked: unknown");
  });
});
