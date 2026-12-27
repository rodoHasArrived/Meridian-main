import { render, screen, within } from "@testing-library/react";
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
    expect(api.getOrderTimeline).toHaveBeenCalledWith("acct-1", "ord-1", expect.anything());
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
});
