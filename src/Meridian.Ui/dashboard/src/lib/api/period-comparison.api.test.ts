import { describe, expect, it, vi } from "vitest";
import { getJson } from "@/lib/api";
import { getNavComparison, getNavTrend } from "./period-comparison.api";

vi.mock("@/lib/api", () => ({ getJson: vi.fn() }));

describe("NAV comparison reads", () => {
  const query = { fundProfileId: "alpha", baselineAsOf: "2026-07-31T23:59:59.9999999Z" };
  const response = { status: "Ready", current: { end: "2026-08-10" }, baseline: { end: "2026-07-31" }, lines: [], notes: [] };

  it("rejects a substituted or reversed baseline without losing authoritative incompatibility reasons", async () => {
    vi.mocked(getJson).mockResolvedValueOnce({ ...response, baseline: { end: "2026-06-30" } })
      .mockResolvedValueOnce({ ...response, current: { end: "2026-07-31" } })
      .mockResolvedValueOnce({ ...response, status: "Incompatible", reason: "Prior date must be earlier" });
    await expect(getNavComparison(query)).rejects.toThrow(/periods/);
    await expect(getNavComparison(query)).rejects.toThrow(/periods/);
    await expect(getNavComparison(query)).resolves.toMatchObject({ status: "Incompatible", reason: "Prior date must be earlier" });
  });

  it("refuses foreign or ambiguous historical observations", async () => {
    const point = { asOf: "2026-07-31", totalNav: "50" };
    vi.mocked(getJson).mockResolvedValueOnce({ fundProfileId: "beta", notes: [], points: [point] })
      .mockResolvedValueOnce({ fundProfileId: "alpha", notes: [], points: [point, point] });
    await expect(getNavTrend(query)).rejects.toThrow(/fund/);
    await expect(getNavTrend(query)).rejects.toThrow(/dates/);
  });
});
