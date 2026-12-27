// @vitest-environment node
import { describe, expect, it } from "vitest";
import { describeTodayQueueRank, rankTodayRows, type RankedItem } from "@/lib/today-queue-order";

const NOW = Date.parse("2026-05-20T12:00:00Z");

function item(key: string, overrides: Partial<RankedItem> = {}): RankedItem {
  return { key, severity: "action", observedAt: "2026-05-10T00:00:00Z", dueAt: null, group: "decide", breakFacts: null, ...overrides };
}
function cashBreak(key: string, day: string, value: string | null, currency = "USD"): RankedItem {
  return item(key, { observedAt: `2026-05-${day}T00:00:00Z`, breakFacts: { fundAccountId: null, amount: value === null ? null : { value, currency } } });
}
const order = (rows: RankedItem[]) => rankTodayRows(rows, NOW).map((row) => row.key);

describe("Today queue order", () => {
  it("puts decisions before approvals, and approvals before what is not working, whatever the severity", () => {
    expect(order([
      item("broken", { group: "notWorking", severity: "blocked" }), item("approve", { group: "approval" }), item("decide")
    ])).toEqual(["decide", "approve", "broken"]);
  });

  it("ranks overdue and severity before any amount", () => {
    expect(order([
      cashBreak("large", "01", "1000000"),
      { ...cashBreak("blocked-small", "19", "1"), severity: "blocked" },
      { ...cashBreak("overdue-small", "19", "2"), dueAt: "2026-05-18" }
    ])).toEqual(["overdue-small", "blocked-small", "large"]);
  });

  it("puts the largest amount of one currency first, ignoring sign and keeping every digit", () => {
    expect(order([
      cashBreak("small", "01", "42.50"),
      cashBreak("huge", "03", "-90071992547409930000.02"),
      cashBreak("huge-by-a-cent", "02", "90071992547409930000.01")
    ])).toEqual(["huge", "huge-by-a-cent", "small"]);
  });

  it("never compares currencies: other currencies and unknown amounts keep their place by age", () => {
    const rows = [
      cashBreak("usd-small", "01", "10"), cashBreak("jpy", "02", "900000", "JPY"),
      cashBreak("unknown", "03", null), cashBreak("usd-large", "04", "500"), cashBreak("eur", "05", "9999", "EUR")
    ];
    // Only the two USD rows trade places. The unknown amount is not treated as the smallest.
    expect(order(rows)).toEqual(["usd-large", "jpy", "unknown", "usd-small", "eur"]);
    expect(order([...rows].reverse())).toEqual(["usd-large", "jpy", "unknown", "usd-small", "eur"]);
  });

  it("explains the order it used", () => {
    const rows = rankTodayRows([
      cashBreak("usd-small", "01", "10"), cashBreak("jpy", "02", "900000", "JPY"), cashBreak("unknown", "03", null), cashBreak("usd-large", "04", "500")
    ], NOW);
    expect(describeTodayQueueRank(rows, "usd-large", NOW)).toBe("Ranked 1 of 4 in Decide. Sorted by severity (needs action), then oldest first, with USD items largest first among themselves: largest of 2 USD items. Other currencies are not compared.");
    expect(describeTodayQueueRank(rows, "usd-small", NOW)).toContain("2nd largest of 2 USD items");
    // Its age is stated from its own time, not from the place it ended up in.
    expect(describeTodayQueueRank(rows, "jpy", NOW)).toBe("Ranked 2 of 4 in Decide. Sorted by severity (needs action), then oldest first: 2nd oldest of 4 needs action items.");
    expect(describeTodayQueueRank(rows, "unknown", NOW)).toContain("Its amount is not known, so it is ranked by age only.");
  });

  it("does not rank approvals or failures by amount", () => {
    const failed = (key: string, day: string, value: string) => ({ ...cashBreak(key, day, value), group: "notWorking" as const });
    expect(order([failed("newer-large", "05", "500"), failed("older-small", "01", "1")])).toEqual(["older-small", "newer-large"]);
  });
});
