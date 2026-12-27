import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api/execution-audit.api";
import { ExecutionJourneyPanel } from "@/screens/execution-journey";
import { isRiskEvidenceKey, readRiskChecks, refusingRules } from "@/screens/execution-journey.risk-checks";
import { buildExecutionJourney } from "@/screens/execution-journey.view-model";
import type { AuditTrailExplorerResult, AuditTrailTimelineEntry } from "@/types/execution-audit.types";

vi.mock("@/lib/api/execution-audit.api", () => ({ searchExecutionAuditTrail: vi.fn() }));
const search = vi.mocked(api.searchExecutionAuditTrail);
afterEach(() => vi.resetAllMocks());

/** A $10,000 buy admitted against a $25,000 notional band, an unconfigured exposure ceiling and a collar that reports no figure. */
const admitted = {
  orderOrigin: "Strategy",
  "risk.decision": "Approved",
  "risk.rules.evaluated": "3",
  "risk.rule.0.name": "OrderNotional",
  "risk.rule.0.outcome": "Passed",
  "risk.rule.0.observed": "10000",
  "risk.rule.0.limit": "25000",
  "risk.rule.0.measure": "order notional",
  "risk.rule.1.name": "GrossExposure",
  "risk.rule.1.outcome": "NotApplicable",
  "risk.rule.2.name": "PriceCollar",
  "risk.rule.2.outcome": "Passed"
};
const submitted = (metadata: Record<string, string>): AuditTrailTimelineEntry => ({
  auditId: "a-1", occurredAt: "2026-06-01T12:01:00Z", objectKind: "Order", objectId: "order-1", category: "Order",
  action: "OrderSubmitted", outcome: "Accepted", actor: "strategy", actionLedgerSequence: 91, currentActionHash: "hash",
  actionLedgerStatus: "WalRetained", metadata
});
const result = (entries: AuditTrailTimelineEntry[]): AuditTrailExplorerResult => ({
  asOf: "2026-06-01T12:05:00Z", totalMatched: entries.length, returned: entries.length, entries,
  sourceAvailability: { executionAudit: true, operationsContinuity: false }
});

describe("pre-trade risk checks on an admitted order", () => {
  it("reads each rule in evaluation order and keeps a missing figure apart from zero", () => {
    const checks = readRiskChecks(admitted)!;
    expect(checks.decision).toBe("Approved");
    expect(checks.rulesReported).toBe(true);
    expect(checks.rules.map((rule) => [rule.name, rule.outcome, rule.observed, rule.limit])).toEqual([
      ["OrderNotional", "Passed", 10000, 25000],
      ["GrossExposure", "NotApplicable", null, null],
      ["PriceCollar", "Passed", null, null]
    ]);
    expect(checks.summary).toBe(
      "3 rules evaluated when this order was admitted: 1 rule reported a figure, 1 rule decided without reporting one, 1 rule had no limit configured or did not apply. Figures are as measured at that moment."
    );
    expect(readRiskChecks({ "risk.decision": "Approved", "risk.rules.evaluated": "1", "risk.rule.0.name": "Position", "risk.rule.0.outcome": "Passed", "risk.rule.0.observed": "0", "risk.rule.0.limit": "100" })!
      .rules[0].observed).toBe(0);
  });

  it("says outright when no validator ran or the validator named no rules", () => {
    const none = readRiskChecks({ "risk.decision": "NotEvaluated" })!;
    expect(none.evaluated).toBe(false);
    expect(none.summary).toMatch(/No pre-trade risk validator ran/);

    const opaque = readRiskChecks({ "risk.decision": "Approved", "risk.rules.evaluated": "NotReported" })!;
    expect(opaque.evaluated).toBe(true);
    expect(opaque.rulesReported).toBe(false);
    expect(opaque.summary).toMatch(/did not report which rules it ran/);

    expect(readRiskChecks({ orderOrigin: "Strategy" })).toBeNull();
    expect(readRiskChecks(null)).toBeNull();
    expect(isRiskEvidenceKey("risk.rule.0.name")).toBe(true);
    expect(isRiskEvidenceKey("violation.0.rule")).toBe(true);
    expect(isRiskEvidenceKey("fundAccountId")).toBe(false);
  });

  it("counts retained rule outcomes as control evidence, and an unvalidated admission as none", () => {
    expect(buildExecutionJourney("order-1", [result([submitted(admitted)])], []).hasControlEvidence).toBe(true);
    const unvalidated = buildExecutionJourney("order-1", [result([submitted({ "risk.decision": "NotEvaluated" })])], []);
    expect(unvalidated.hasControlEvidence).toBe(false);
    expect(unvalidated.riskNotEvaluated).toBe(true);
  });

  it("shows the rules as a table in the order's journey instead of raw keys", async () => {
    search.mockResolvedValue(result([submitted(admitted)]));
    const user = userEvent.setup();
    render(<ExecutionJourneyPanel orderId="order-1" />);
    await user.click(await screen.findByText(/Submission: Order submitted/));

    const table = screen.getByRole("table", { name: "Risk rules evaluated for order-1" });
    const rows = within(table).getAllByRole("row").slice(1).map((row) => within(row).getAllByRole("cell").map((cell) => cell.textContent));
    expect(rows).toEqual([
      ["Order notional", "Passed", "10,000", "25,000", "order notional"],
      ["Gross exposure", "Not applicable", "n/a", "n/a", "No limit configured, or the rule does not apply"],
      ["Price collar", "Passed", "not reported", "not reported", "not reported"]
    ]);
    expect(screen.queryByText(/Control outcomes are unknown/)).not.toBeInTheDocument();
    expect(screen.queryByText("risk.rule.0.name:")).not.toBeInTheDocument();
    expect(screen.getByText("Strategy")).toBeVisible();
  });

  it("warns on the journey when the order was admitted without any risk validator", async () => {
    search.mockResolvedValue(result([submitted({ "risk.decision": "NotEvaluated" })]));
    render(<ExecutionJourneyPanel orderId="order-1" />);
    expect(await screen.findByText(/admitted with no pre-trade risk validator configured/)).toBeInTheDocument();
    expect(screen.getByText(/Control outcomes are unknown/)).toBeInTheDocument();
  });
});

/** The keys a refusal keeps: only rules that raised something, one of which could not measure the order. */
const refused = {
  decisionSource: "risk", decision: "Rejected", "violation.count": "3",
  "violation.0.rule": "OrderNotional", "violation.0.code": "ORDER_NOTIONAL_EXCEEDED", "violation.0.severity": "Error",
  "violation.0.message": "Order notional 30000 exceeds 25000.", "violation.0.observed": "30000", "violation.0.limit": "25000", "violation.0.measure": "order notional",
  "violation.1.rule": "PriceCollar", "violation.1.code": "PRICE_COLLAR_UNMEASURABLE", "violation.1.severity": "Error", "violation.1.message": "No price.",
  "violation.2.rule": "FatFinger", "violation.2.code": "FAT_FINGER_QUANTITY_EXCEEDED", "violation.2.severity": "Warning", "violation.2.message": "Large order."
};

describe("pre-trade risk checks on a refused order", () => {
  it("reads the refusal keys, keeping a missing figure and an unmeasured rule apart from a breach", () => {
    const checks = readRiskChecks(refused)!;
    expect(checks.refused).toBe(true);
    expect(checks.rules.map((rule) => [rule.name, rule.outcome, rule.observed, rule.limit])).toEqual([
      ["OrderNotional", "Refused", 30000, 25000], ["PriceCollar", "NotMeasured", null, null], ["FatFinger", "Flagged", null, null]
    ]);
    expect(checks.summary).toBe("2 rules stopped this order, and 1 more raised a warning. Figures are as measured at that moment. Rules that passed are not listed.");
    expect(refusingRules(refused)).toEqual(["OrderNotional", "PriceCollar"]);
    expect(readRiskChecks({ ...refused, decision: "Escalated" })!.rules[0]!.outcome).toBe("Escalated");
    expect(buildExecutionJourney("order-1", [result([submitted(refused)])], []).hasControlEvidence).toBe(true);
  });

  it("shows rule, measured, limit and unit as a table instead of raw keys", async () => {
    search.mockResolvedValue(result([{ ...submitted(refused), action: "OrderRejected", outcome: "Rejected" }]));
    const user = userEvent.setup();
    render(<ExecutionJourneyPanel orderId="order-1" />);
    await user.click(await screen.findByText(/Order rejected/));

    const table = screen.getByRole("table", { name: "Risk rules that stopped order-1" });
    expect(within(within(table).getAllByRole("row")[1]!).getAllByRole("cell").map((cell) => cell.textContent)).toEqual(
      ["Order notional", "Refused", "30,000", "25,000", "order notional", "Order notional 30000 exceeds 25000."]);
    expect(within(within(table).getAllByRole("row")[2]!).getAllByRole("cell")[2]).toHaveTextContent("not reported");
    expect(screen.queryByText(/violation\.0/)).not.toBeInTheDocument();
  });
});
