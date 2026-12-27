import { isFinancialValue } from "./financial-value";
import fixture from "@/test/fixtures/financial-value.host.json";
import type { MetricSnapshot } from "@/types";

it("accepts the host's exact decimal text and per-metric coverage after JSON transport", () => {
  expect(isFinancialValue(fixture.financialValue)).toBe(true);
  expect(fixture.financialValue.exactValue).toBe("9007199254740993.01");
});

it("never reconstructs missing fields from legacy labels", () => {
  const legacy: MetricSnapshot = { id: "cash", value: "$0", label: "Cash", delta: "", tone: "default" };
  expect(isFinancialValue(legacy.financialValue)).toBe(false);
  expect(isFinancialValue(legacy)).toBe(false);
  expect(isFinancialValue({ availability: "Unavailable" })).toBe(true);
});

it.each([undefined, null, 0, JSON.parse("9007199254740993.01"), "", "NaN", "1e4", "1.0 ", "+0", "00", ".1", "1.", "$25K"])(
  "rejects a complete value with invalid decimal %j", exactValue => {
    expect(isFinancialValue({ availability: "Complete", exactValue })).toBe(false);
  }
);

it.each([
  { availability: 1 }, { availability: "OK" }, { availability: "Unavailable" },
  { availability: "Complete" }, { totalCount: null }, { coveredCount: -1 }, { coveredCount: 0 },
  { coveredCount: 2.1 }, { coveredCount: 3 }, { coveredCount: 4 }, { totalCount: "3" },
  { observedAtUtc: "2026-02-30T21:00:00Z" }, { observedAtUtc: "2026-11-30T24:00:00Z" },
  { currency: "$" }, { observedAtUtc: "yesterday" }, { observedAtUtc: "2026-11-30T21:00:00" }
])("rejects contradictory or malformed evidence %j", invalid => {
  expect(isFinancialValue({ ...fixture.financialValue, ...invalid })).toBe(false);
});
