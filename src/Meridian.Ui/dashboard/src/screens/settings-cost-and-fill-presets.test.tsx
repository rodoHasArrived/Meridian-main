import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  createCostAndFillPreset,
  getCostAndFillPresetCatalog,
  setDefaultCostAndFillPreset,
  updateCostAndFillPreset
} from "@/lib/api/cost-and-fill-presets.api";
import { SettingsCostAndFillPresetsSection } from "@/screens/settings-cost-and-fill-presets";
import type { CostAndFillPreset, CostAndFillPresetCatalog, CostAndFillSettings } from "@/types/cost-and-fill-presets";

vi.mock("@/lib/api/cost-and-fill-presets.api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/api/cost-and-fill-presets.api")>();
  return {
    ...actual,
    getCostAndFillPresetCatalog: vi.fn(),
    createCostAndFillPreset: vi.fn(),
    updateCostAndFillPreset: vi.fn(),
    setDefaultCostAndFillPreset: vi.fn()
  };
});

const usEquities: CostAndFillSettings = {
  commissionKind: "PerShare", commissionRate: 0.005, commissionMinimum: 1, commissionMaximum: null,
  slippageBasisPoints: 5, marketImpactCoefficient: 0.1, maxParticipationRate: 0,
  fillTiming: "NextBar", fillConservatism: "Conservative"
};

function preset(id: string, name: string, versions: Array<[number, number, string]>, flags: Partial<CostAndFillPreset> = {}): CostAndFillPreset {
  const history = versions.map(([version, slippage, reason]) => ({
    version, settings: { ...usEquities, slippageBasisPoints: slippage },
    changedBy: "controller@example.test", changedAtUtc: `2026-12-0${version}T09:00:00Z`, reason
  }));
  return { presetId: id, name, isDefault: false, isBuiltIn: false, current: history[0]!, history, ...flags };
}

function catalog(): CostAndFillPresetCatalog {
  return {
    defaultPresetId: "default-us-equities",
    presets: [
      preset("default-us-equities", "Default US equities", [[2, 8, "Broker slippage study"], [1, 5, "Built-in default"]],
        { isDefault: true, isBuiltIn: true }),
      preset("high-friction", "High friction", [[1, 25, "Stress costs"]])
    ]
  };
}

async function renderLoaded() {
  const view = render(<SettingsCostAndFillPresetsSection />);
  await screen.findByRole("row", { name: /High friction/ });
  return view;
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getCostAndFillPresetCatalog).mockResolvedValue(catalog());
});

describe("SettingsCostAndFillPresetsSection", () => {
  it("lists presets and shows the host default's settings and full history", async () => {
    await renderLoaded();

    const detail = screen.getByRole("region", { name: "Default US equities details" });
    expect(detail).toHaveTextContent("Default US equities, version 2");
    expect(detail).toHaveTextContent("$0.005 per share, $1.00 minimum");
    expect(detail).toHaveTextContent("Runs that do not choose a preset use this one.");
    const history = within(detail).getByRole("list", { name: "Default US equities version history" });
    expect(within(history).getAllByRole("listitem").map(item => item.textContent)).toEqual([
      expect.stringContaining("Version 2: 2026-12-02 09:00 UTC by controller@example.test. Broker slippage study"),
      expect.stringContaining("Version 1: 2026-12-01 09:00 UTC by controller@example.test. Built-in default")
    ]);
  });

  it("saves a revision against the version the operator saw, with the reason", async () => {
    const revised = preset("high-friction", "High friction", [[2, 30, "Wider spreads"], [1, 25, "Stress costs"]]);
    vi.mocked(updateCostAndFillPreset).mockResolvedValue(revised);
    await renderLoaded();

    fireEvent.click(screen.getByRole("row", { name: /High friction/ }));
    fireEvent.click(screen.getByRole("button", { name: "Revise preset" }));
    const form = screen.getByRole("form", { name: "Revise High friction" });
    fireEvent.change(within(form).getByLabelText("Slippage (bps)"), { target: { value: "30" } });
    fireEvent.change(within(form).getByLabelText("Reason for this change"), { target: { value: "Wider spreads" } });
    fireEvent.click(within(form).getByRole("button", { name: "Save new version" }));

    await screen.findByText("Saved High friction version 2. Earlier runs keep the version they used.");
    expect(updateCostAndFillPreset).toHaveBeenCalledWith("high-friction", {
      expectedVersion: 1,
      settings: { ...usEquities, slippageBasisPoints: 30 },
      reason: "Wider spreads"
    });
    expect(getCostAndFillPresetCatalog).toHaveBeenCalledTimes(2);
  });

  it("refuses to save without a reason or without a change, and says why", async () => {
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "Revise preset" }));
    fireEvent.click(screen.getByRole("button", { name: "Save new version" }));

    const problems = screen.getByRole("alert", { name: "Fix before saving" });
    expect(problems).toHaveTextContent("Give a reason; it is kept with the version.");
    expect(problems).toHaveTextContent("Change at least one setting; a new version must differ from the current one.");
    expect(updateCostAndFillPreset).not.toHaveBeenCalled();
  });

  it("explains a concurrent edit instead of overwriting it", async () => {
    vi.mocked(updateCostAndFillPreset).mockRejectedValue(new ApiError({
      path: "/api/strategies/cost-and-fill-presets/high-friction",
      status: 409,
      detail: "Preset 'high-friction' is at version 2, not 1.",
      responseBody: JSON.stringify({ code: "stale_version", error: "Preset 'high-friction' is at version 2, not 1." })
    }));
    await renderLoaded();

    fireEvent.click(screen.getByRole("row", { name: /High friction/ }));
    fireEvent.click(screen.getByRole("button", { name: "Revise preset" }));
    fireEvent.change(screen.getByLabelText("Slippage (bps)"), { target: { value: "35" } });
    fireEvent.change(screen.getByLabelText("Reason for this change"), { target: { value: "Concurrent edit" } });
    fireEvent.click(screen.getByRole("button", { name: "Save new version" }));

    expect(await screen.findByText(/Someone saved a newer version of this preset first/)).toBeInTheDocument();
    expect(screen.queryByRole("form", { name: "Revise High friction" })).toBeNull();
  });

  it("creates a preset starting from the selected one's settings", async () => {
    vi.mocked(createCostAndFillPreset).mockResolvedValue(preset("zero-cost", "Zero cost", [[1, 0, "Idea screening"]]));
    await renderLoaded();

    fireEvent.click(screen.getByRole("button", { name: "New preset" }));
    const form = screen.getByRole("form", { name: "New preset" });
    expect(within(form).getByLabelText("Slippage (bps)")).toHaveValue("8");
    fireEvent.change(within(form).getByLabelText("Name"), { target: { value: "Zero cost" } });
    fireEvent.change(within(form).getByLabelText("Commission type"), { target: { value: "Free" } });
    fireEvent.change(within(form).getByLabelText("Slippage (bps)"), { target: { value: "0" } });
    fireEvent.change(within(form).getByLabelText("Reason for this change"), { target: { value: "Idea screening" } });
    fireEvent.click(within(form).getByRole("button", { name: "Create preset" }));

    await screen.findByText("Created Zero cost at version 1.");
    expect(createCostAndFillPreset).toHaveBeenCalledWith({
      name: "Zero cost",
      settings: { ...usEquities, commissionKind: "Free", slippageBasisPoints: 0 },
      reason: "Idea screening"
    });
  });

  it("makes another preset the host default only with a reason", async () => {
    vi.mocked(setDefaultCostAndFillPreset).mockResolvedValue(
      preset("high-friction", "High friction", [[1, 25, "Stress costs"]], { isDefault: true }));
    await renderLoaded();
    fireEvent.click(screen.getByRole("row", { name: /High friction/ }));

    fireEvent.click(screen.getByRole("button", { name: "Make host default" }));
    expect(screen.getByRole("alert", { name: "Fix before saving" })).toHaveTextContent("Give a reason for changing the host default.");
    expect(setDefaultCostAndFillPreset).not.toHaveBeenCalled();

    fireEvent.change(screen.getByLabelText("Reason for making this the host default"), { target: { value: "Stress quarter" } });
    fireEvent.click(screen.getByRole("button", { name: "Make host default" }));

    await screen.findByText("High friction is now the host default. Runs that do not choose a preset use it.");
    expect(setDefaultCostAndFillPreset).toHaveBeenCalledWith({ presetId: "high-friction", reason: "Stress quarter" });
  });

  it("shows the server's refusal when the catalog cannot be read", async () => {
    vi.mocked(getCostAndFillPresetCatalog).mockRejectedValue(new Error("You do not have permission to view strategies."));

    render(<SettingsCostAndFillPresetsSection />);

    expect(await screen.findByRole("alert")).toHaveTextContent("You do not have permission to view strategies.");
  });

  it("has no detectable accessibility violations", async () => {
    const { container } = await renderLoaded();

    await waitFor(async () => expect((await axe(container)).violations).toHaveLength(0));
  });
});
