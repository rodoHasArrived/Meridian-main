import { formatFinancialValue } from "./financial-value-format";
import fixture from "@/test/fixtures/financial-value.host.json";
import { integrityPortfolio } from "@/test/financial-integrity-fixtures";

it("displays the host's amount above the safe integer limit with its currency and coverage", () => {
  expect(formatFinancialValue(fixture.financialValue, "money")).toBe("9,007,199,254,740,993.01 EUR · 2 of 3 covered");
  expect(formatFinancialValue(integrityPortfolio().metrics[0].financialValue, "money")).toBe("$1,275,000.00");
  expect(formatFinancialValue(integrityPortfolio(true).metrics[0].financialValue, "money"))
    .toBe("$1,275,000.00 · 2 of 3 covered");
});

it.each([
  ["-12500.75", "USD", "-$12,500.75"], ["-0.00", "USD", "$0.00"], ["0", "EUR", "0.00 EUR"],
  ["1234", "JPY", "1,234 JPY"], ["1.2", "KWD", "1.200 KWD"], ["1.234500", "EUR", "1.234500 EUR"],
  ["10.125", null, "10.125 · Currency unavailable"]
])("retains monetary scale and signs for %s %s", (exactValue, currency, expected) => {
  expect(formatFinancialValue({ availability: "Complete", exactValue, currency }, "money")).toBe(expected);
});

it("retains high precision quantities and stale observation time without inferring freshness", () => {
  const quantity = { availability: "Stale", exactValue: "0.1234567890123456789012345678" };
  expect(formatFinancialValue(quantity, "quantity")).toBe("0.1234567890123456789012345678 · Stale · observation time unavailable");
  expect(formatFinancialValue({ ...quantity, observedAtUtc: "2026-11-30T21:00:00Z" }, "quantity"))
    .toBe("0.1234567890123456789012345678 · Stale · observed 2026-11-30T21:00:00Z");
});

it("distinguishes unavailable and invalid evidence from a verified zero", () => {
  expect(formatFinancialValue(undefined, "money")).toBe("Unavailable");
  expect(formatFinancialValue({ availability: "Unavailable", unavailableReason: "Awaiting valuation" }, "money"))
    .toBe("Unavailable · Awaiting valuation");
  expect(formatFinancialValue({ availability: "Complete", exactValue: 0 }, "money")).toBe("Invalid financial evidence");
});

it("keeps quantity units with the digits before any status and signs only nonzero gains", () => {
  const quantity = { availability: "Stale", exactValue: "10.125" };
  expect(formatFinancialValue(quantity, "quantity", { quantityUnit: "shares" }))
    .toBe("10.125 shares · Stale · observation time unavailable");
  expect(formatFinancialValue(null, "quantity", { quantityUnit: "contracts" })).toBe("Unavailable");
  const pnl = { availability: "Complete", currency: "EUR" };
  expect(formatFinancialValue({ ...pnl, exactValue: "0.0001" }, "money", { signed: true })).toBe("+0.0001 EUR");
  expect(formatFinancialValue({ ...pnl, exactValue: "-0.00" }, "money", { signed: true })).toBe("0.00 EUR");
});
