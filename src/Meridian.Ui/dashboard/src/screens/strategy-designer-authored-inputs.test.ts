import { describe, expect, it } from "vitest";
import {
  ENGINE_DEFAULT_COSTS,
  costFormFromSettings,
  costSettingsFromForm,
  describeCosts,
  riskFormFromLimits,
  riskLimitsFromForm
} from "./strategy-designer-authored-inputs";

describe("Designer authored cost assumptions", () => {
  it("round-trips the engine defaults through the editor", () => {
    const result = costSettingsFromForm(costFormFromSettings(ENGINE_DEFAULT_COSTS));
    expect(result).toEqual({ ok: true, settings: ENGINE_DEFAULT_COSTS });
  });

  it("refuses negative, absurd and non-numeric values with the server's reasons", () => {
    const form = costFormFromSettings(ENGINE_DEFAULT_COSTS);
    expect(costSettingsFromForm({ ...form, slippageBasisPoints: "-1" })).toEqual({ ok: false, problems: ["Slippage cannot be negative."] });
    expect(costSettingsFromForm({ ...form, commissionRate: "250" })).toEqual({
      ok: false, problems: ["A per-share commission above $100 is not a realistic rate."]
    });
    expect(costSettingsFromForm({ ...form, commissionKind: "Percentage", commissionRate: "20000" })).toEqual({
      ok: false, problems: ["A percentage commission cannot exceed 10,000 bps (100% of notional)."]
    });
    expect(costSettingsFromForm({ ...form, slippageBasisPoints: "abc" })).toEqual({ ok: false, problems: ["Slippage must be a number."] });
  });

  it("refuses a per-order commission floor or cap above $10,000 but accepts one at the ceiling", () => {
    const form = costFormFromSettings(ENGINE_DEFAULT_COSTS);
    expect(costSettingsFromForm({ ...form, commissionMinimum: "1000000", commissionMaximum: "2000000" })).toEqual({
      ok: false,
      problems: [
        "A minimum commission above $10,000 per order is not a realistic value.",
        "A maximum commission above $10,000 per order is not a realistic cap. Leave it blank for no cap."
      ]
    });
    expect(costSettingsFromForm({ ...form, commissionMinimum: "10000", commissionMaximum: "10000" }))
      .toEqual({ ok: true, settings: { ...ENGINE_DEFAULT_COSTS, commissionMinimum: 10_000, commissionMaximum: 10_000 } });
  });

  it("pins a broker fee schedule by id and version", () => {
    const form = { ...costFormFromSettings(ENGINE_DEFAULT_COSTS), commissionKind: "BrokerSchedule" };
    expect(costSettingsFromForm(form)).toEqual({
      ok: false, problems: ["Choose a broker fee schedule.", "Pin the broker fee schedule version."]
    });
    const pinned = costSettingsFromForm({ ...form, commissionScheduleId: " ibkr-equity ", commissionScheduleVersion: "2024.1" });
    expect(pinned).toEqual({ ok: true, settings: expect.objectContaining({
      commissionKind: "BrokerSchedule", commissionScheduleId: "ibkr-equity", commissionScheduleVersion: "2024.1"
    }) });
  });

  it("describes the default costs the editor shows", () => {
    expect(describeCosts(ENGINE_DEFAULT_COSTS)).toBe("$0.005/share (min $1), 5 bps slippage, NextBar fills");
  });
});

describe("Designer authored risk limits", () => {
  it("treats blank as no limit and an all-blank form as no limits", () => {
    expect(riskLimitsFromForm(riskFormFromLimits(null))).toEqual({ ok: true, limits: null });
    expect(riskLimitsFromForm({ ...riskFormFromLimits(null), maxDailyLoss: " 750.5 " }))
      .toEqual({ ok: true, limits: { maxDailyLoss: 750.5 } });
  });

  it("refuses zero, negative, absurd and non-numeric limits", () => {
    const blank = riskFormFromLimits(null);
    expect(riskLimitsFromForm({ ...blank, maxPositionNotional: "0" })).toEqual({
      ok: false, problems: ["Max position notional must be greater than zero. Leave it blank for no limit."]
    });
    expect(riskLimitsFromForm({ ...blank, maxGrossExposure: "-10", maxDailyLoss: "x" })).toEqual({
      ok: false,
      problems: ["Max gross exposure must be greater than zero. Leave it blank for no limit.", "Max daily loss must be a number."]
    });
    expect(riskLimitsFromForm({ ...blank, maxGrossExposure: "5000000000000" })).toEqual({
      ok: false, problems: ["Max gross exposure cannot exceed 1,000,000,000,000 USD."]
    });
  });
});
