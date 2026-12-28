import { describe, expect, it } from "vitest";
import { compareFundingStress } from "./alm-funding-stress";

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
