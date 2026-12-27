import { describe, expect, it } from "vitest";
import type { StrategyBuilderDecisiveDay, StrategyBuilderDecisiveDaysResponse } from "@/types";
import { daysHeadline, describeDayChange, describeDayPrices, differenceParts } from "@/screens/strategy-builder-decisive-days.view-model";

const day = (patch: Partial<StrategyBuilderDecisiveDay> = {}): StrategyBuilderDecisiveDay => ({
  date: "2021-03-15", prices: [{ alias: "X", symbol: "DIP", baseClose: 94, otherClose: 96, differenceBasisPoints: 210.53 }],
  netPnl: 0, effect: 260, agreement: "DifferentTrades", netPnlSignDiffers: false, ...patch
});
const same = day({ date: "2021-03-16", effect: 0.004, agreement: "Identical" });
const failed = day({ date: "2021-03-17", netPnl: null, effect: null, agreement: null, netPnlSignDiffers: null, error: "disk" });
const result = (patch: Partial<StrategyBuilderDecisiveDaysResponse>): StrategyBuilderDecisiveDaysResponse => ({
  validation: { isRunnable: true, diagnostics: [] }, priceToleranceBasisPoints: 10, baseSource: "ALPHA", otherSource: "BETA",
  allDaysAgreement: "DifferentTrades", ...patch
});

describe("daysHeadline", () => {
  it.each([
    [{ days: [day(), same] }, "Starting from ALPHA: 1 of 2 disputed days changed the trades or the result."],
    [{ days: [day(), failed] }, "Starting from ALPHA: 1 of 2 disputed days changed the trades or the result. 1 day could not be tested."],
    [{ days: [same, same] }, "Starting from ALPHA: no short list. The difference comes from several days together."],
    [{ days: [same, failed] }, "Starting from ALPHA: no tested day made a material change, but all the disputed days together did. 1 day could not be tested."],
    [{ days: [same, same], allDaysAgreement: null }, "Starting from ALPHA: no single day made a material change. What the days do together is unknown."],
    [{ days: [same, same], allDaysAgreement: "Identical" as const }, "Starting from ALPHA: the disputed days made no material change."],
    [{ days: [failed], allDaysAgreement: null }, "Starting from ALPHA: no disputed day could be tested."],
    [{ days: [] }, "No close differs by more than 10 bp, so there is no day to test."]
  ])("says what the days did (%#)", (patch, title) => {
    expect(daysHeadline(result(patch)).title).toBe(title);
  });
});

describe("day rows", () => {
  it("names what changed, keeps a failed day unknown, and shows both sources' prices", () => {
    expect(describeDayChange(day())).toBe("Different trades");
    expect(describeDayChange(day({ agreement: "SameTradesDifferentResult" }))).toBe("Same trades, different result");
    expect(describeDayChange(same)).toBe("No material change");
    expect(describeDayChange(failed)).toBe("Not tested: disk");
    expect(describeDayPrices(day(), "ALPHA", "BETA")).toBe("DIP: ALPHA 94.00, BETA 96.00, 210.53 bp");
  });
});

describe("differenceParts", () => {
  const figures = { sumOfDayEffects: 300, actingTogether: -50, outsideDisputedDays: 12, totalDifference: 262 };

  it("adds up to the difference and names warm-up bars outside the disputed days", () => {
    const parts = differenceParts(result({ ...figures, days: [day()] }));
    expect(parts.map((part) => part.label)).toEqual(["Each day on its own", "Days acting together", "Everything outside the disputed days", "BETA less ALPHA"]);
    expect(parts.slice(0, 3).reduce((sum, part) => sum + part.amount!, 0)).toBe(parts[3]!.amount);
    expect(parts[2]!.detail).toContain("warm-up bars");
  });

  it("does not call the remainder interaction when a day failed, and leaves unknown parts unknown", () => {
    const parts = differenceParts(result({ days: [day(), failed], sumOfDayEffects: 260, totalDifference: 262 }));
    expect(parts[1]!.label).toBe("Not separated, includes failed days");
    expect(parts.map((part) => part.amount)).toEqual([260, null, null, 262]);
  });
});
