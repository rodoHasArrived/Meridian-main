import { describe, expect, it } from "vitest";
import { parseAlmInput } from "./alm-input";

describe("ALM decimal inputs", () => {
  it("keeps numeric spelling for financial fields and preserves unknown amounts and integer delays", () => {
    expect(parseAlmInput(`{
      "flows":[{"Amount":9007199254740993},{"amount":null}],"minimumReserve":0.00000000000000000000000000001,
      "cleanPricePer100":100.01,"maxFace":1000,"annualEffectiveRate":-0.0100,
      "flatAnnualEffectiveRate":0.05,"projectedLiabilityIncreasePercent":25,"assetReceiptDelayDays":2
    }`, "Inputs")).toEqual({
      flows: [{ Amount: "9007199254740993" }, { amount: null }], minimumReserve: "0.00000000000000000000000000001",
      cleanPricePer100: "100.01", maxFace: "1000", annualEffectiveRate: "-0.0100",
      flatAnnualEffectiveRate: "0.05", projectedLiabilityIncreasePercent: "25", assetReceiptDelayDays: 2
    });
  });

  it("refuses a fractional timing assumption even if Number would round it to one day", () => {
    expect(() => parseAlmInput('{"assetReceiptDelayDays":1.00000000000000001}', "Stress")).toThrow(/whole days/);
    expect(() => parseAlmInput('{"projectedLiabilityAccelerationDays":1e-400}', "Stress")).toThrow(/whole days/);
  });

  it("requires explicit digits instead of expanding scientific notation through Number", () => {
    expect(() => parseAlmInput('{"amount":1e-29}', "Payments")).toThrow(/quoted plain decimal/);
  });
});
