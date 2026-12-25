import { isLivePromotionMode, promotionRunMode } from "./promotion-mode";

describe("promotion run mode", () => {
  it("reads the mode by name, in any case", () => {
    expect(promotionRunMode("Live")).toBe("live");
    expect(promotionRunMode(" paper ")).toBe("paper");
    expect(promotionRunMode("BACKTEST")).toBe("backtest");
  });

  it("reads the ordinal an older host wrote", () => {
    expect(promotionRunMode(0)).toBe("backtest");
    expect(promotionRunMode(1)).toBe("paper");
    expect(promotionRunMode(2)).toBe("live");
    expect(isLivePromotionMode(2)).toBe(true);
    expect(isLivePromotionMode(1)).toBe(false);
  });

  it("treats anything else as unknown, never throwing", () => {
    expect(promotionRunMode(3)).toBeNull();
    expect(promotionRunMode(1.5)).toBeNull();
    expect(promotionRunMode("shadow")).toBeNull();
    expect(promotionRunMode(null)).toBeNull();
    expect(promotionRunMode(undefined)).toBeNull();
    expect(promotionRunMode({})).toBeNull();
    expect(isLivePromotionMode(undefined)).toBe(false);
  });
});

describe("live promotion target on the Trading gate", () => {
  it("recognises a live target whether the mode arrives by name or by ordinal", async () => {
    const { isLivePromotionTarget } = await import("@/screens/trading-screen.promotion-evidence");
    const base = { runId: "r", targetMode: "Live" } as unknown as Parameters<typeof isLivePromotionTarget>[0];
    expect(isLivePromotionTarget(base)).toBe(true);
    expect(isLivePromotionTarget({ ...base!, targetMode: 2 as unknown as string })).toBe(true);
    expect(isLivePromotionTarget({ ...base!, targetMode: 1 as unknown as string })).toBe(false);
    expect(isLivePromotionTarget(null)).toBe(false);
    expect(isLivePromotionTarget(undefined)).toBe(false);
  });
});
