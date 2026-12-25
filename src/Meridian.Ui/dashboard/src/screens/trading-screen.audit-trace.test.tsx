import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import { ExecutionAuditTrace } from "@/screens/trading-screen.audit-trace";
import type { AuditTrailExplorerResult, AuditTrailTimelineEntry } from "@/types/execution-audit.types";

const event = (auditId: string, overrides: Partial<AuditTrailTimelineEntry>): AuditTrailTimelineEntry => ({
  auditId, occurredAt: "2026-12-04T09:00:00Z", objectKind: "Order", objectId: "order-1",
  category: "Execution", action: "Submit", outcome: "Accepted", actor: "operator-1", ...overrides
});

const result: AuditTrailExplorerResult = {
  asOf: "2026-12-04T09:03:00Z", returned: 4, totalMatched: 8,
  entries: [
    event("audit-fill", { occurredAt: "2026-12-04T09:02:00Z", objectKind: "Fill", objectId: "fill-1", action: "RecordFill", correlationId: "correlation-1", relatedObjectIds: ["order-1"] }),
    event("audit-unrelated", { occurredAt: "2026-12-04T09:01:00Z", objectId: "unrelated-order", symbol: "SPY", correlationId: null }),
    event("audit-order", { correlationId: "correlation-1", symbol: "SPY", relatedObjectIds: ["outside-result"], reason: "Operator request" }),
    event("audit-undated", { occurredAt: "", objectId: "undated-order", correlationId: null })
  ]
};

afterEach(() => vi.unstubAllGlobals());

describe("ExecutionAuditTrace", () => {
  it("orders recorded events chronologically, exposes incomplete data, and preserves exact event detail", () => {
    render(<ExecutionAuditTrace result={result} />);
    expect(screen.getAllByRole("button", { name: /Inspect event/ }).map((button) => button.getAttribute("aria-label"))).toEqual([
      expect.stringContaining("Submit on Order order-1"),
      expect.stringContaining("Submit on Order unrelated-order"),
      expect.stringContaining("Record fill on Fill fill-1"),
      expect.stringContaining("Submit on Order undated-order")
    ]);
    const inspector = screen.getByRole("region", { name: "Selected execution event" });
    expect(within(inspector).getByText("Dec 4, 2026, 09:00:00 UTC")).toBeInTheDocument();
    expect(within(inspector).getByText("Operator request")).toBeInTheDocument();
    expect(screen.getByText(/Partial trace: earlier matching events/)).toBeInTheDocument();
    expect(screen.getByText(/1 event\(s\) have no valid timestamp/)).toBeInTheDocument();
    expect(screen.getByText(/Referenced objects without a returned event: outside-result/)).toBeInTheDocument();
    expect(within(inspector).getAllByRole("button")).toHaveLength(1);
    expect(within(inspector).getByRole("button").getAttribute("aria-label")).toContain("audit-fill");
  });

  it("supports keyboard marker selection and follows only explicit recorded relationships", async () => {
    const user = userEvent.setup();
    render(<ExecutionAuditTrace result={result} />);
    const fill = screen.getByRole("button", { name: /Inspect event 3: Record fill/ });
    fill.focus();
    await user.keyboard("{Enter}");
    expect(fill).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("heading", { name: "Record fill · Fill fill-1" })).toBeInTheDocument();
    const related = screen.getByRole("button", { name: "Inspect related event audit-order: Shared correlation" });
    expect(related).toHaveAttribute("data-design-system-component", "Button");
    related.focus();
    await user.keyboard("{Enter}");
    expect(screen.getByRole("heading", { name: "Submit · Order order-1" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Inspect related event audit-unrelated/ })).not.toBeInTheDocument();
  });

  it("filters within returned records without implying missing correlation events are complete", async () => {
    const user = userEvent.setup();
    render(<ExecutionAuditTrace result={result} />);
    await user.selectOptions(screen.getByRole("combobox", { name: "Correlation in returned records" }), "correlation-1");
    expect(screen.getAllByRole("button", { name: /Inspect event/ })).toHaveLength(2);
    expect(screen.getByText(/Showing 2 of 4 returned events/)).toBeInTheDocument();
    expect(screen.getByText(/Partial trace/)).toBeInTheDocument();
    expect(screen.getByText(/absent stages are not inferred/)).toBeInTheDocument();
  });

  it("keeps an unlinked event unlinked and handles empty data", async () => {
    const user = userEvent.setup();
    const { rerender } = render(<ExecutionAuditTrace result={result} />);
    await user.click(screen.getByRole("button", { name: /Inspect event 2/ }));
    expect(screen.getByText("No correlated or explicitly related event is present in the returned records.")).toBeInTheDocument();
    rerender(<ExecutionAuditTrace result={{ ...result, entries: [], returned: 0, totalMatched: 0 }} />);
    expect(screen.getByText("No recorded events to visualize.")).toBeInTheDocument();
  });

  it("retains source coverage limits and suppresses relationship links for ambiguous order identities", () => {
    render(<ExecutionAuditTrace result={{ ...result, orderIdentityStatus: "Ambiguous", sourceAvailability: { executionAudit: false, operationsContinuity: true }, coverageNote: "Operations records only." }} />);
    expect(screen.getByText("Operations records only.")).toBeInTheDocument();
    expect(screen.getByText(/Execution audit source is unavailable/)).toBeInTheDocument();
    expect(screen.getByText(/Order identity is ambiguous across retained sources/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Inspect related event/ })).not.toBeInTheDocument();
  });

  it("keeps event controls and the selected inspector accessible", async () => {
    const { container } = render(<ExecutionAuditTrace result={result} />);
    expect((await axe(container)).violations).toEqual([]);
  });
  it("opens the decision timeline of the run an event belongs to", async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify({
      runId: "paper-7", mode: "Paper", traceRetained: true, totalDecisions: 0, offset: 0, limit: 25, decisions: [],
      truncated: false, truncationNote: null, unreadableLines: 0, coverageNote: "Retained evidence only."
    }), { status: 200, headers: { "Content-Type": "application/json" } }));
    vi.stubGlobal("fetch", fetchMock);
    const user = userEvent.setup();
    render(<ExecutionAuditTrace result={{ ...result, entries: [event("audit-run", { runId: "paper-7" })] }} />);

    const toggle = screen.getByRole("button", { name: "Show decision timeline for run paper-7" });
    expect(toggle).toHaveAttribute("aria-expanded", "false");
    expect(fetchMock).not.toHaveBeenCalled();
    await user.click(toggle);

    expect(await screen.findByRole("region", { name: "Decision timeline" })).toBeInTheDocument();
    expect(await screen.findByText("No decisions retained.")).toBeInTheDocument();
    expect(String(fetchMock.mock.calls[0]![0])).toContain("/api/workstation/runs/paper-7/decision-timeline");
    expect(screen.getByRole("button", { name: "Hide decision timeline for run paper-7" })).toHaveAttribute("aria-expanded", "true");
  });

  it("opens the decision behind the selected order event by its client order id", async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify({
      runId: "paper-7", mode: "Paper", traceRetained: true, totalDecisions: 0, offset: 0, limit: 25, decisions: [],
      truncated: false, truncationNote: null, unreadableLines: 0, coverageNote: "Retained evidence only."
    }), { status: 200, headers: { "Content-Type": "application/json" } }));
    vi.stubGlobal("fetch", fetchMock);
    const user = userEvent.setup();
    render(<ExecutionAuditTrace result={{ ...result, entries: [event("audit-run", { runId: "paper-7", orderId: "mlt-paper-7-order1" })] }} />);

    const toggle = screen.getByRole("button", { name: "Show decision behind order mlt-paper-7-order1" });
    expect(screen.getByRole("button", { name: "Show decision timeline for run paper-7" })).toBeInTheDocument();
    await user.click(toggle);

    expect(await screen.findByRole("heading", { name: "Decision behind order mlt-paper-7-order1" })).toBeInTheDocument();
    expect(await screen.findByText("No retained decision placed order mlt-paper-7-order1.")).toBeInTheDocument();
    expect(String(fetchMock.mock.calls[0]![0])).toContain("/api/workstation/runs/paper-7/decision-timeline?clientOrderId=mlt-paper-7-order1");
    expect(screen.getByRole("button", { name: "Hide decision behind order mlt-paper-7-order1" })).toHaveAttribute("aria-expanded", "true");
  });

  it("offers only the run timeline for a run event that names no order", () => {
    render(<ExecutionAuditTrace result={{ ...result, entries: [event("audit-run", { runId: "paper-7" })] }} />);
    expect(screen.getByRole("button", { name: "Show decision timeline for run paper-7" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /decision behind order/ })).not.toBeInTheDocument();
  });

  it("offers no decision timeline for an event without a run", () => {
    render(<ExecutionAuditTrace result={result} />);
    expect(screen.queryByRole("button", { name: /decision timeline/ })).not.toBeInTheDocument();
  });
});
