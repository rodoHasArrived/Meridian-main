import { describe, expect, it, vi } from "vitest";
import { getJson } from "@/lib/api";
import { getNavComparison, getNavKnownOn, getNavTrend } from "./period-comparison.api";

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

  it("keeps the stated basis and reads an older server's silence as unknown", async () => {
    vi.mocked(getJson).mockResolvedValueOnce({ ...response, basis: "Posted ledger" }).mockResolvedValueOnce(response);
    expect((await getNavComparison(query)).basis).toBe("Posted ledger");
    expect((await getNavComparison(query)).basis).toBeNull();
  });

  it("reads known-on NAV only for the requested fund, dates and a stated count", async () => {
    const request = { fundProfileId: "alpha", navDate: "2026-11-30", knownOn: "2026-12-05" };
    // Both sides value the same date, which the prior-period check would refuse.
    const known = { ...request, comparison: { ...response, current: { end: "2026-11-30" }, baseline: { end: "2026-11-30" } },
      lateJournalCount: 1, lateJournalsWithheld: false, lateJournals: [{ journalEntryId: "j1", totalDebits: 7.25 }] };
    vi.mocked(getJson).mockResolvedValueOnce(known);
    await expect(getNavKnownOn(request)).resolves.toMatchObject({ lateJournalCount: 1, lateJournals: [{ totalDebits: "7.25" }] });
    expect(vi.mocked(getJson).mock.lastCall?.[0]).toBe("/api/fund-structure/nav-known-on?fundProfileId=alpha&navDate=2026-11-30&knownOn=2026-12-05");
    for (const change of [{ fundProfileId: "beta" }, { navDate: "2026-11-29" }, { knownOn: "2026-12-06" }]) {
      vi.mocked(getJson).mockResolvedValueOnce({ ...known, ...change });
      await expect(getNavKnownOn(request)).rejects.toThrow(/does not match/);
    }
    vi.mocked(getJson).mockResolvedValueOnce({ ...known, lateJournalCount: null });
    await expect(getNavKnownOn(request)).rejects.toThrow(/recorded later/);
  });

  it("refuses foreign or ambiguous historical observations", async () => {
    const point = { asOf: "2026-07-31", totalNav: "50" };
    vi.mocked(getJson).mockResolvedValueOnce({ fundProfileId: "beta", notes: [], points: [point] })
      .mockResolvedValueOnce({ fundProfileId: "alpha", notes: [], points: [point, point] });
    await expect(getNavTrend(query)).rejects.toThrow(/fund/);
    await expect(getNavTrend(query)).rejects.toThrow(/dates/);
  });
});
