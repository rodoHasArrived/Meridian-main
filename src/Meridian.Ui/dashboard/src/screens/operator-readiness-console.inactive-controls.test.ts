import { describe, expect, it } from "vitest";
import { describeInactiveControls } from "./operator-readiness-console.inactive-controls";

describe("describeInactiveControls", () => {
  it("names unset limits and marks the ones live trading requires", () => {
    expect(describeInactiveControls([
      { ruleName: "OrderNotional", detail: "", requiredForLive: true },
      { ruleName: "PriceCollar", detail: "", requiredForLive: false }
    ])).toBe(" Not enforcing because no value is set: OrderNotional (required for live), PriceCollar.");
  });

  it("adds nothing when every limit is set or the host does not report them", () => {
    expect(describeInactiveControls([])).toBe("");
    expect(describeInactiveControls(undefined)).toBe("");
  });
});
