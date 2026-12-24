// @vitest-environment node
import { describe, expect, it } from "vitest";
import { compareAmountSize, knownBreakDifference, reconciliationBreakTitle } from "@/lib/reconciliation-break-headline";
import type { ReconciliationBreakMeasure } from "@/types";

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

  it("refuses to compare amounts in different currencies", () => {
    expect(() => compareAmountSize({ value: "1", currency: "USD" }, { value: "1", currency: "EUR" })).toThrow(/different currencies/);
  });
});
