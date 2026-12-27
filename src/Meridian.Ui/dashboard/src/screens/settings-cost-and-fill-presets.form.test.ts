import { describe, expect, it } from "vitest";
import {
  formFromSettings,
  presetOptionLabel,
  sameSettings,
  settingsFromForm
} from "@/screens/settings-cost-and-fill-presets.form";
import type { CostAndFillSettings } from "@/types/cost-and-fill-presets";

const usEquities: CostAndFillSettings = {
  commissionKind: "PerShare",
  commissionRate: 0.005,
  commissionMinimum: 1,
  commissionMaximum: null,
  slippageBasisPoints: 5,
  marketImpactCoefficient: 0.1,
  maxParticipationRate: 0.05,
  fillTiming: "NextBar",
  fillConservatism: "Conservative"
};

describe("cost and fill preset form", () => {
  it("round-trips settings, showing the volume cap as a percentage and no maximum as blank", () => {
    const form = formFromSettings(usEquities);

    expect(form.volumeCapPercent).toBe("5");
    expect(form.commissionMaximum).toBe("");
    expect(form.commissionRate).toBe("0.005");
    expect(settingsFromForm(form)).toEqual({ ok: true, settings: usEquities });
  });

  it("reports every problem the server would refuse, in one pass", () => {
    const result = settingsFromForm({
      ...formFromSettings(usEquities),
      commissionMinimum: "10",
      commissionMaximum: "5",
      slippageBasisPoints: "-1",
      volumeCapPercent: "150",
      marketImpactCoefficient: "abc"
    });

    expect(result).toEqual({
      ok: false,
      problems: [
        "Market impact coefficient must be a number.",
        "Commission maximum cannot be below the minimum.",
        "Slippage cannot be negative.",
        "Volume cap must be between 0 (no cap) and 100%."
      ]
    });
  });

  it("refuses enum names the API does not know", () => {
    const result = settingsFromForm({ ...formFromSettings(usEquities), fillTiming: "WheneverConvenient" });

    expect(result).toEqual({ ok: false, problems: ["Choose a known fill timing."] });
  });

  it("treats a blank number as missing rather than zero", () => {
    const result = settingsFromForm({ ...formFromSettings(usEquities), slippageBasisPoints: "  " });

    expect(result).toEqual({ ok: false, problems: ["Slippage must be a number."] });
  });

  it("detects an edit that changes nothing, treating an absent maximum as uncapped", () => {
    const { commissionMaximum: _omitted, ...withoutMaximum } = usEquities;

    expect(sameSettings(usEquities, withoutMaximum)).toBe(true);
    expect(sameSettings(usEquities, { ...usEquities, slippageBasisPoints: 6 })).toBe(false);
  });

  it("labels presets with their version and default status", () => {
    expect(presetOptionLabel({ name: "Default US equities", current: { version: 2 }, isDefault: true }))
      .toBe("Default US equities (version 2, host default)");
    expect(presetOptionLabel({ name: "High friction", current: { version: 1 }, isDefault: false }))
      .toBe("High friction (version 1)");
  });
});
