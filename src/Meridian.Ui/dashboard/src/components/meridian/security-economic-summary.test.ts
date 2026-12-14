import { describe, expect, it } from "vitest";
import { buildEconomicSummary } from "./security-economic-summary";

describe("buildEconomicSummary", () => {
  it("summarizes a floating-rate bond with its spread, frequency, day count, floor and maturity", () => {
    const summary = buildEconomicSummary("Bond", { currency: "USD" }, {
      couponType: "Floating",
      floatingIndex: "SOFR",
      spreadBps: 125,
      paymentFrequency: "Quarterly",
      dayCount: "Act/360",
      floorRate: 0,
      scheduleConventions: { couponRateUnit: "Fraction" },
      maturity: "2031-06-15",
      par: 1000000
    });

    expect(summary.sentence).toBe(
      "Bond: Pays SOFR + 1.25% quarterly, Act/360, floored at 0%; USD 1,000,000 face; matures 2031-06-15."
    );
    expect(summary.warnings).toEqual([]);
  });

  it("shows a negative spread as a deduction", () => {
    const summary = buildEconomicSummary("Bond", {}, { couponType: "Floating", floatingIndex: "SOFR", spreadBps: -10 });
    expect(summary.sentence).toContain("SOFR − 0.1%");
  });

  it("reads a fixed coupon in its declared unit", () => {
    const fraction = buildEconomicSummary("Bond", {}, { couponType: "Fixed", couponRate: 0.05, scheduleConventions: { couponRateUnit: "Fraction" } });
    const percent = buildEconomicSummary("Bond", {}, { couponType: "Fixed", couponRate: 5, couponRateUnit: "Percent" });
    expect(fraction.sentence).toContain("Pays 5% fixed");
    expect(percent.sentence).toContain("Pays 5% fixed");
  });

  it("flags a rate whose unit is not declared instead of guessing", () => {
    const summary = buildEconomicSummary("Bond", {}, { couponType: "Fixed", couponRate: 5 });
    expect(summary.sentence).toContain("5 (unit not declared)");
    expect(summary.warnings).toEqual([
      "The coupon rate 5 has no declared unit; confirm whether it is a fraction, a percent or basis points."
    ]);
  });

  it("flags a floating coupon with no index", () => {
    const summary = buildEconomicSummary("Bond", {}, { couponType: "Floating", spreadBps: 50 });
    expect(summary.warnings).toContain("A floating coupon declares no index.");
  });

  it("describes a zero coupon and an equity share class", () => {
    expect(buildEconomicSummary("Bond", {}, { couponType: "ZeroCoupon", maturity: "2030-01-01" }).sentence)
      .toBe("Bond: Pays no coupon (zero coupon); matures 2030-01-01.");
    expect(buildEconomicSummary("Equity", { currency: "USD" }, { shareClass: "Common" }).sentence)
      .toBe("Equity (USD): Common shares.");
  });

  it("says plainly when nothing economic is declared", () => {
    expect(buildEconomicSummary("OtherSecurity", { currency: "EUR" }, {}).sentence)
      .toBe("OtherSecurity in EUR; no economic terms are declared yet.");
  });
});
