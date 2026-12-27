// @vitest-environment node
import { describe, expect, it } from "vitest";
import { compareAmountSize, knownBreakDifference, reconciliationBreakTitle } from "@/lib/reconciliation-break-headline";
import type { ReconciliationBreakMeasure, RetainedStatementCaseEvidence } from "@/types";

const measure = (overrides: Partial<ReconciliationBreakMeasure> = {}): ReconciliationBreakMeasure =>
  ({ kind: "Value", expected: 100, actual: 90, variance: -10, tolerance: null, unit: "USD", ...overrides });

describe("reconciliation break headline", () => {
  it("tells two breaks of one kind apart by their reason, or by case id when there is none", () => {
    const title = (reason: string) => reconciliationBreakTitle({ category: "CashMismatch", breakId: "case-7", reason });
    expect(title("Custodian cash is above the ledger.")).toBe("Cash difference: Custodian cash is above the ledger");
    expect(title("A fee is unmatched.")).toBe("Cash difference: A fee is unmatched");
    expect(title("  ")).toBe("Cash difference: case case-7");
    expect(title("word ".repeat(80)).length).toBeLessThan(150);
  });

  it("knows an amount only from a complete comparison in a declared currency", () => {
    expect(knownBreakDifference({ measures: [measure()] })).toEqual({ value: "-10", currency: "USD" });
    expect(knownBreakDifference({ measures: [measure({ varianceExact: "-10.00000001" })] })?.value).toBe("-10.00000001");
    expect(knownBreakDifference({ measures: [measure({ variance: 0, actual: 100 })] })).toEqual({ value: "0", currency: "USD" });
    for (const measures of [undefined, [], [measure({ unit: "currency" })], [measure({ expected: null, variance: null })],
      [measure({ unavailableReason: "Source incomplete." })], [measure(), measure({ unit: "EUR" })], [measure({ kind: "Quantity" })],
      [measure({ variance: 2 ** 60 })]]) {
      expect(knownBreakDifference({ measures })).toBeNull();
    }
  });

  it("reads the money row of a statement comparison that also compared units", () => {
    const row = (name: string, unit: string, residual: string) => ({ measure: name, unit, sourceTotal: "1100", ledgerTotal: "1000", residual, tolerance: null });
    const difference = (amountMeasure: string | null, ...residuals: ReturnType<typeof row>[]) => knownBreakDifference({
      statementEvidence: {
        runId: "run", matchArtifactSha256: "sha", tolerancePolicy: { profileId: "p", version: 1, effectiveDate: "2026-12-01", comparisonPolicyFingerprint: "f" },
        match: { tier: "Candidate", explanation: "", confidence: null, amountMeasure, ruleIds: [], sourceAllocations: [], ledgerAllocations: [], residuals }
      } satisfies RetainedStatementCaseEvidence
    });
    const units = row("Quantity", "units", "10");
    const value = row("Market value", "USD", "100");
    expect(difference("Market value", units, value)).toEqual({ value: "100", currency: "USD" });
    expect(difference("Market value", units)).toBeNull();
    expect(difference("Market value", value, { ...value, unit: "EUR" })).toBeNull();
    expect(difference(null, units, value)).toBeNull();
  });

  it("refuses to compare amounts in different currencies", () => {
    expect(() => compareAmountSize({ value: "1", currency: "USD" }, { value: "1", currency: "EUR" })).toThrow(/different currencies/);
  });
});
