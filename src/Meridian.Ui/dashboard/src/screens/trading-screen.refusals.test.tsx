import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { renderWithRouter as render } from "@/test/render";
import { ApiError } from "@/lib/api-errors";
import { ExecutionAuditTrailPanel } from "@/screens/trading-screen.audit-trail";
import { summarizeRefusals } from "@/screens/trading-screen.audit-refusals";
import { readRiskRefusal } from "@/screens/trading-screen.order-refusal";
import { describeRefusal, RefusedOrdersPanel, refusedOrderNote } from "@/screens/trading-screen.refused-orders";
import type { JournalOrder } from "@/lib/api/execution-workflows.api";
import type { AuditTrailExplorerResult, AuditTrailTimelineEntry } from "@/types/execution-audit.types";

const api = vi.hoisted(() => ({ getJournal: vi.fn() }));
const audit = vi.hoisted(() => ({ searchExecutionAuditTrail: vi.fn() }));
vi.mock("@/lib/api/execution-workflows.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/execution-workflows.api")>()), ...api
}));
vi.mock("@/lib/api/execution-audit.api", () => audit);

const entry = (id: string, at: string, rules: string[], overrides: Partial<AuditTrailTimelineEntry> = {}): AuditTrailTimelineEntry => ({
  auditId: `a-${id}-${at}`, occurredAt: at, objectKind: "Order", objectId: id, orderId: id, category: "Order", action: "OrderRejected", outcome: "Rejected",
  metadata: Object.fromEntries(rules.flatMap((rule, index) => [[`violation.${index}.rule`, rule], [`violation.${index}.severity`, "Error"]])), ...overrides
});
const result = (entries: AuditTrailTimelineEntry[], totalMatched = entries.length): AuditTrailExplorerResult => ({
  asOf: "2026-12-24T15:00:00Z", totalMatched, returned: entries.length, entries, sourceAvailability: { executionAudit: true, operationsContinuity: false }
});
const refusals = [
  entry("o-1", "2026-12-24T14:00:00Z", ["OrderNotional", "GrossExposure"]),
  entry("o-2", "2026-12-24T13:00:00Z", ["OrderNotional"]),
  entry("o-2", "2026-12-24T12:00:00Z", ["OrderNotional"]),
  entry("o-3", "2026-12-24T11:00:00Z", []),
  entry("o-4", "2026-12-24T10:00:00Z", [], { action: "OrderSubmitted", outcome: "Accepted" })
];

beforeEach(() => { vi.resetAllMocks(); });

describe("refusals by rule", () => {
  it("counts orders, not entries, and states exactly what the counts cover", () => {
    expect(summarizeRefusals(result(refusals, 40))).toEqual({
      counts: [{ rule: "OrderNotional", label: "Order notional", orders: 2, changes: 0 }, { rule: "GrossExposure", label: "Gross exposure", orders: 1, changes: 0 }],
      orders: 2, changes: 0, withoutRule: 1, from: "2026-12-24T11:00:00Z", to: "2026-12-24T14:00:00Z", partial: true
    });
  });

  it("counts a refused change apart from refused orders, and a parked order as neither", () => {
    const summary = summarizeRefusals(result([
      ...refusals,
      entry("o-5", "2026-12-24T14:30:00Z", ["FatFinger"], { action: "OrderModifyRejected" }),
      entry("o-6", "2026-12-24T14:40:00Z", ["OrderNotional"], { action: "OrderParkedForApproval", outcome: "Parked" })
    ]));
    expect(summary.counts).toContainEqual({ rule: "FatFinger", label: "Fat finger", orders: 0, changes: 1 });
    expect(summary.counts[0]).toMatchObject({ rule: "OrderNotional", orders: 2 });
    expect(summary).toMatchObject({ orders: 2, changes: 1, withoutRule: 1 });
  });

  it("filters the audit trail by outcome on the server and by rule in the entries loaded", async () => {
    audit.searchExecutionAuditTrail.mockResolvedValue(result(refusals));
    const user = userEvent.setup();
    render(<ExecutionAuditTrailPanel />);
    const counts = await screen.findByRole("region", { name: "Refusals by rule" });
    expect(counts).toHaveTextContent("in the entries loaded below");
    expect(counts).toHaveTextContent("1 more order refused with no rule named.");

    await user.selectOptions(screen.getByLabelText("Outcome filter"), "Rejected");
    await waitFor(() => expect(audit.searchExecutionAuditTrail).toHaveBeenLastCalledWith(
      { searchText: undefined, outcome: "Rejected", limit: 500 }, expect.anything()));
    await screen.findByRole("region", { name: "Refusals by rule" });
    await user.selectOptions(screen.getByLabelText("Rule that refused"), "GrossExposure");
    const table = screen.getByLabelText("Execution audit trail entries");
    expect(within(table).getByText("Order o-1")).toBeInTheDocument();
    expect(within(table).queryByText("Order o-2")).not.toBeInTheDocument();
  });
});

describe("refused orders list", () => {
  const order = (orderId: string, events: JournalOrder["events"], attemptId?: string): JournalOrder => ({
    orderId, attemptId, scope: "s", accountId: "acct", symbol: "SPY", side: "Buy", status: "Rejected", quantity: 100, filledQuantity: 0,
    createdAt: "2026-12-24T14:00:00Z", updatedAt: "2026-12-24T14:00:00Z", events
  });
  const local = order("o-1", [{ eventId: "e", kind: "Rejected", recordedAt: "2026-12-24T14:00:00Z", detail: "Order notional exceeds the limit." }]);
  const broker = order("o-2", [{ eventId: "e", kind: "Rejected", recordedAt: "2026-12-24T14:00:00Z", report: { filledQuantity: 0, rejectReason: "Insufficient buying power.", timestamp: "2026-12-24T14:00:00Z" } }]);

  it("opens a refused order, and separates Meridian's refusals from the broker's", async () => {
    api.getJournal.mockResolvedValue([local, broker]);
    const onSelect = vi.fn();
    const user = userEvent.setup();
    render(<RefusedOrdersPanel accountId="acct" selected={null} onSelect={onSelect} detailPanelId="detail" />);
    const region = screen.getByRole("region", { name: "Refused orders" });
    expect(await within(region).findByText(/2 refused in the last 7 days/)).toBeInTheDocument();
    expect(api.getJournal).toHaveBeenCalledWith("acct", { status: "Rejected", from: expect.any(String) }, expect.anything());

    await user.selectOptions(within(region).getByLabelText("Refused by filter"), "Broker");
    expect(within(region).queryByText("o-1")).not.toBeInTheDocument();
    expect(within(region).getByText("Insufficient buying power.")).toBeInTheDocument();
    await user.click(within(region).getByRole("row", { name: "Open refused order o-2, SPY" }));
    expect(onSelect).toHaveBeenCalledWith(expect.objectContaining({ order: broker, by: "Broker" }));
  });

  it("hands over the attempt that was refused, not only the order ID it shares with a working order", async () => {
    const duplicate = order("o-1", [{ eventId: "d", kind: "DuplicateSubmission", recordedAt: "2026-12-24T14:05:00Z", detail: "Duplicate client order id." }], "copy");
    api.getJournal.mockResolvedValue([duplicate, { ...local, attemptId: "first" }]);
    const onSelect = vi.fn();
    const user = userEvent.setup();
    render(<RefusedOrdersPanel accountId="acct" selected={describeRefusal(duplicate)} onSelect={onSelect} detailPanelId="detail" />);
    await user.click((await screen.findAllByRole("row", { name: "Open refused order o-1, SPY" }))[0]!);
    const chosen = onSelect.mock.calls[0]![0];
    expect(chosen).toMatchObject({ order: { attemptId: "copy" }, by: "Meridian", reason: "Duplicate client order id." });
    expect(refusedOrderNote(chosen)).toContain("is separate and may still be working");
    expect(screen.getAllByRole("row", { selected: true })).toHaveLength(1);
  });

  it("says so when no reason was kept", () => {
    expect(describeRefusal(order("o-3", [{ eventId: "e", kind: "Rejected", recordedAt: "2026-12-24T14:00:00Z" }])).reason).toBe("No reason recorded");
  });

  it("does not present a failed read as no refusals", async () => {
    api.getJournal.mockRejectedValue(new Error("down"));
    render(<RefusedOrdersPanel accountId="acct" selected={null} onSelect={vi.fn()} detailPanelId="detail" />);
    expect(await screen.findByRole("alert")).toHaveTextContent("Refused orders unavailable: down");
    expect(screen.queryByText(/0 refused/)).not.toBeInTheDocument();
  });
});

describe("structured refusal on the ticket", () => {
  const body = { success: false, errorMessage: "Too large.", riskDecision: { decision: "Rejected",
    violations: [{ ruleName: "OrderNotional", severity: "Error", code: "ORDER_NOTIONAL_EXCEEDED", message: "Too large.", observedValue: 30000, limitValue: 25000 }],
    evaluations: [{ ruleName: "OrderNotional", outcome: "Refused", observedValue: 30000, limitValue: 25000, measure: "order notional" }, { ruleName: "FatFinger", outcome: "Passed" }] } };

  it("reads the rules from the error a refused submission raises", () => {
    const refusal = readRiskRefusal(new ApiError({ path: "/api/execution/orders/submit", status: 400, responseBody: JSON.stringify(body) }))!;
    expect(refusal.rules).toEqual([expect.objectContaining({ name: "OrderNotional", outcome: "Refused", observed: 30000, limit: 25000, measure: "order notional", message: "Too large." })]);
    expect(readRiskRefusal(body)!.rules).toHaveLength(1);
  });

  it("falls back to the plain reason when there is nothing structured to read", () => {
    expect(readRiskRefusal(new ApiError({ path: "/x", status: 400, responseBody: "not json" }))).toBeNull();
    expect(readRiskRefusal({ success: false, errorMessage: "No route." })).toBeNull();
    expect(readRiskRefusal(null)).toBeNull();
  });
});
