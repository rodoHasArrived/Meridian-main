import { buildWorkspaceNavViewModel } from "@/components/meridian/workspace-nav.view-model";
import { describe, expect, it } from "vitest";
import { move, normalizeArrangement, normalizePreferences, ordered } from "./workstation-personalization";
import { buildLayoutRestorePlan, decodeLayoutStateToken, encodeLayoutStateToken } from "./saved-layouts";
import { DEFAULT_DENSITY } from "./density";

describe("personal workstation", () => {
  it("accepts only catalog destinations and retains all seven workspaces exactly once", () => {
    const prefs = normalizePreferences({
      start: "/trading?token=bad",
      favorites: ["//example.org", "/trading/orders?symbol=PRIVATE", "/trading/orders", "/trading/orders", "/api/orders"],
      arrangement: { compact: "yes", order: ["portfolio", "fake", "portfolio"], pages: {
        trading: ["/trading/orders", "/portfolio", "/trading/orders?symbol=PRIVATE"]
      }, inspectors: { trading: "wide", accounting: "hidden" } }
    });
    expect(prefs.start).toBeNull();
    expect(prefs.favorites).toEqual(["/trading/orders"]);
    expect(prefs.arrangement.order[0]).toBe("portfolio");
    expect(new Set(prefs.arrangement.order).size).toBe(7);
    expect(prefs.arrangement.pages.trading).toEqual(["/trading/orders"]);
    expect(prefs.arrangement.inspectors).toEqual({ trading: "wide" });
    expect(prefs.arrangement.compact).toBe(false);
  });

  it("moves an item without dropping new catalog members and guards the endpoints", () => {
    const keys = ["first","second"];
    expect(move(keys, 0, -1)).toBe(keys);
    expect(ordered(["first","new","second"], move(keys, 0, 1), item => item)).toEqual(["second","first","new"]);
  });

  it("round trips the arrangement in a saved layout without changing legacy layouts", () => {
    const original = { route: "/trading", density: DEFAULT_DENSITY, operatingScope: {}, panes: [] };
    const arrangement = normalizeArrangement({ compact: true, order: ["data"], inspectors: { data: "below" } });
    for (const state of [original, { ...original, arrangement }]) {
      const restored = decodeLayoutStateToken(encodeLayoutStateToken(state))!;
      expect(restored).toEqual(state);
      expect(buildLayoutRestorePlan({ id: "one", name: "My desk", description: null, state: restored, source: "user" })).toMatchObject(state);
    }
  });
});

it("fits every rearranged workspace and page group into a standard scoped layout", () => {
  const items = buildWorkspaceNavViewModel("/").items;
  const arrangement = normalizeArrangement({
    compact: true, order: items.map(item => item.key).reverse(),
    pages: Object.fromEntries(items.map(item => [item.key, item.railSubItems.map(page => page.destination).reverse()])),
    inspectors: Object.fromEntries(items.map(item => [item.key, "below"]))
  });
  const token = encodeLayoutStateToken({
    route: "/portfolio?symbol=AAA", operatingScope: { symbol: "AAA" }, density: DEFAULT_DENSITY, panes: [], arrangement
  });
  expect(token).not.toBeNull();
  expect(decodeLayoutStateToken(token)?.arrangement).toEqual(arrangement);
});
