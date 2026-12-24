import { fireEvent, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ActionReasonForm, takesReason } from "@/screens/trading-screen.action-reason";
import { BrokerNotes } from "@/screens/trading-screen.broker-notes";
import type { TradingBrokerageOrderAwaitingEvidence } from "@/types";

const api = vi.hoisted(() => ({ recordActionReason: vi.fn(), getBrokerNotes: vi.fn(), recordBrokerNote: vi.fn() }));
vi.mock("@/lib/api/execution-operator-notes.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/execution-operator-notes.api")>()), ...api
}));

const order = { orderId: "lost-1", symbol: "AAPL", side: "Buy" } as TradingBrokerageOrderAwaitingEvidence;
const notes = { accountId: "acct", asOf: "2026-12-24T15:00:00Z", hasMore: false, notes: [
  { auditId: "n-1", orderId: "lost-1", source: "Phone", observedAt: "2026-12-24T14:30:00Z", text: "They show it open.", actor: "ops-user", recordedAt: "2026-12-24T14:31:00Z" }
] };

describe("reason after an action", () => {
  beforeEach(() => { vi.resetAllMocks(); });

  it("is optional, and saves against the action already taken", async () => {
    api.recordActionReason.mockResolvedValue({});
    const user = userEvent.setup();
    render(<ActionReasonForm actionId="act-1" status="Completed" />);
    expect(screen.getByRole("button", { name: "Save reason" })).toBeDisabled();
    await user.type(screen.getByLabelText("Why did you do this? (optional)"), "  Bad prices. ");
    await user.click(screen.getByRole("button", { name: "Save reason" }));
    expect(await screen.findByText("Reason added to the audit trail.")).toBeInTheDocument();
    expect(api.recordActionReason).toHaveBeenCalledWith("act-1", "Bad prices.");
  });

  it("keeps the text and says the action stands when saving fails", async () => {
    api.recordActionReason.mockRejectedValue(new Error("offline"));
    const user = userEvent.setup();
    render(<ActionReasonForm actionId="act-1" status="Completed" />);
    await user.type(screen.getByLabelText("Why did you do this? (optional)"), "Bad prices.");
    await user.click(screen.getByRole("button", { name: "Save reason" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The action itself is not affected.");
    expect(screen.getByLabelText("Why did you do this? (optional)")).toHaveValue("Bad prices.");
  });
});

describe("what the reason form claims", () => {
  it.each([
    ["Completed", "The action is already done."],
    ["PendingApproval", "waiting for approval and nothing has been sent"],
    ["Unknown", "does not change the action or its result"]
  ] as const)("for %s", (status, text) => {
    render(<ActionReasonForm actionId="act-1" status={status} />);
    expect(screen.getByText(new RegExp(text))).toBeInTheDocument();
    if (status !== "Completed") expect(screen.queryByText(/already done/)).not.toBeInTheDocument();
  });

  it("is not asked when nothing was done", () => {
    expect([takesReason("Rejected"), takesReason("Failed"), takesReason("PendingApproval")]).toEqual([false, false, true]);
  });
});

describe("broker notes", () => {
  beforeEach(() => { vi.resetAllMocks(); api.getBrokerNotes.mockResolvedValue(notes); });

  it("lists who noted what and when, and says a note settles nothing", async () => {
    render(<BrokerNotes accountId="acct" orders={[order]} />);
    const table = await screen.findByRole("table", { name: "Broker notes" });
    expect(within(table).getByText("They show it open.")).toBeInTheDocument();
    expect(within(table).getByText("By phone")).toBeInTheDocument();
    expect(within(table).getByText(/ops-user/)).toBeInTheDocument();
    expect(screen.getByText(/does not settle the order or lift the trading block/)).toBeInTheDocument();
  });

  it("sends the time as UTC and reports the order as still unresolved", async () => {
    api.recordBrokerNote.mockResolvedValue({});
    const user = userEvent.setup();
    render(<BrokerNotes accountId="acct" orders={[order]} />);
    await user.selectOptions(screen.getByLabelText("How you heard"), "Portal");
    fireEvent.change(screen.getByLabelText("When (UTC)"), { target: { value: "2026-12-24T14:30" } });
    await user.type(screen.getByLabelText("What the broker said"), "Shows filled.");
    await user.click(screen.getByRole("button", { name: "Add note" }));
    expect(await screen.findByText("Note added to lost-1. The order is still unresolved.")).toBeInTheDocument();
    expect(api.recordBrokerNote).toHaveBeenCalledWith({ accountId: "acct", orderId: "lost-1", source: "Portal", observedAt: "2026-12-24T14:30:00.000Z", text: "Shows filled." });
  });

  it("does not present a failed read as no notes", async () => {
    api.getBrokerNotes.mockRejectedValue(new Error("down"));
    render(<BrokerNotes accountId="acct" orders={[]} />);
    expect(await screen.findByRole("alert")).toBeInTheDocument();
    expect(screen.queryByText("No notes are kept for this account.")).not.toBeInTheDocument();
  });
});
