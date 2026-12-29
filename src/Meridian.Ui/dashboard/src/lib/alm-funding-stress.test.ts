import { describe, expect, it } from "vitest";
import { compareFundingStress, fullFundingDate, fundingPeaks, initialFunding } from "./alm-funding-stress";

describe("initial retained funding", () => {
  const display = (value?: string | number | null) =>
    initialFunding(value, "45.01", "2027-01-01", "2026-01-01", "2028-01-01");

  it.each([undefined, null, "-1", 0, "45.011", 40.01, 2 ** 53])("withholds absent or inconsistent evidence %s", value => {
    expect(display(value)).toBeNull();
  });

  it("preserves native precision and distinguishes retained zero from missing evidence", () => {
    expect(display("40.001")).toBe("40.001");
    expect(initialFunding("0", "0", null, "2026-01-01", "2028-01-01")).toBe("0");
    expect(initialFunding(undefined, "0", null, "2026-01-01", "2028-01-01")).toBeNull();
  });
});

describe("full funding dates", () => {
  const display = (date?: string, breach: string | null = "2028-02-29") =>
    fullFundingDate(date, breach, "2028-01-01", "2028-12-31");

  it.each([undefined, "2028-02-28", "2028-02-30", "2029-01-01"])("withholds missing or inconsistent date %s", date => {
    expect(display(date)).toBe("Date unavailable");
  });

  it("includes the breach and horizon but never dates a zero requirement", () => {
    expect(display("2028-02-29")).toBe("2028-02-29");
    expect(display("2028-12-31")).toBe("2028-12-31");
    expect(display("2028-12-31", null)).toBe("No top-up");
    expect(display("2028-12-31", "2027-12-31")).toBe("Date unavailable");
  });
});

const pair = {
  methodologyVersion: "alm-funding-stress-v1", definition: { name: "Delay", assetReceiptDelayDays: 10 },
  currency: "USD", baseClosing: "-10.25", alternativeClosing: "-10.00",
  baseFirstShortfall: "2028-02-29", alternativeFirstShortfall: "2028-02-29", isComplete: true, issues: []
};

describe("stressed alternative against stressed base", () => {
  it("separates timing from changes in negative closes", () => {
    expect(compareFundingStress(pair)).toEqual({ timing: "Same first breach", change: "0.25" });
  });

  it("distinguishes a new interim breach from two paths without breaches at equal closes", () => {
    const funded = { ...pair, baseClosing: 20, alternativeClosing: 20, baseFirstShortfall: null };
    expect(compareFundingStress(funded)).toEqual({ timing: "New shortfall", change: "0" });
    expect(compareFundingStress({ ...funded, alternativeFirstShortfall: null })).toEqual({ timing: "Neither breaches", change: "0" });
  });

  it.each([
    { isComplete: false }, { alternativeClosing: null }, { baseClosing: "bad" },
    { baseClosing: 0.1 }, { baseClosing: 2 ** 53 }, { alternativeFirstShortfall: "2027-02-29" }
  ])("withholds the comparison for %o", (override) => {
    expect(compareFundingStress({ ...pair, ...override })).toBeNull();
  });
});

describe("maximum retained top-up across listed stresses", () => {
  const delay = { ...pair, baseClosing: "20", alternativeClosing: "20", baseRequiredFunding: "100", alternativeRequiredFunding: "70" };
  const draw = { ...delay, definition: { ...delay.definition, name: "Draw" }, baseRequiredFunding: "80", alternativeRequiredFunding: "90" };

  it("compares independent peaks, including ties, instead of maximizing paired changes", () => {
    const tie = { ...delay, definition: { ...delay.definition, name: "Call" }, baseRequiredFunding: "100.00" };
    expect(fundingPeaks([delay, draw, tie])[0].peaks).toEqual({
      base: { amount: "100", stresses: ["Delay", "Call"] },
      alternative: { amount: "90", stresses: ["Draw"] }, change: "-10"
    });
  });

  it("keeps exact cents and distinguishes a confirmed zero from missing history", () => {
    const cents = { ...delay, baseRequiredFunding: "9007199254740993.99", alternativeRequiredFunding: "9007199254740994.00" };
    const zero = { ...delay, currency: "EUR", baseFirstShortfall: null, alternativeFirstShortfall: null,
      baseRequiredFunding: 0, alternativeRequiredFunding: "0.00" };
    expect(fundingPeaks([cents, zero]).map(row => row.peaks?.change)).toEqual(["0.01", "0.00"]);
    expect(fundingPeaks([pair])[0].peaks).toBeNull();
  });

  it.each([{ methodologyVersion: "different" }, { isComplete: false }, { baseRequiredFunding: null }, { alternativeRequiredFunding: -1 },
    { alternativeRequiredFunding: "0" }, { requiredFundingChange: "9" }, { baseRequiredFunding: 0.1 },
    { alternativeRequiredFunding: 2 ** 53 }, { alternativeFirstShortfall: null }])("blocks partial rankings for %o", override => {
    expect(fundingPeaks([delay, { ...draw, ...override }])[0]).toEqual({ currency: "USD", peaks: null, blocked: ["Draw"] });
  });

  it("identifies duplicate or absent scenarios by currency", () => {
    const rows = fundingPeaks([delay, delay, draw, { ...draw, currency: "EUR" }]);
    expect(rows.map(row => row.blocked)).toEqual([["Delay"], ["Delay"]]);
    expect(rows.every(row => !row.peaks)).toBe(true);
  });
});
