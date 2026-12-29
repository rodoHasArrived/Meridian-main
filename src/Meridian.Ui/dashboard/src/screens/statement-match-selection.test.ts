import { describe, expect, it } from "vitest";
import type { StatementMatchCandidate } from "@/types/statement-run-detail.types";
import { unambiguousMatches } from "./statement-match-selection";

function row(breakId: string, isStatement: boolean, over: Partial<StatementMatchCandidate> = {}): StatementMatchCandidate {
  return { breakId, isStatement, version: 1, recordId: `${breakId}-${isStatement}`, reference: breakId, symbol: "AAPL",
    currency: "USD", activity: "Trade", tradeDate: "2026-05-08", amount: "20", quantity: "1", ...over };
}
const ids = (groups: StatementMatchCandidate[][]) => groups.map(group => group.map(item => item.breakId));

describe("unambiguousMatches", () => {
  it("pairs equal exact values written with different scales", () => {
    expect(ids(unambiguousMatches([row("s", true, { amount: "-20.50", quantity: "1.0" }),
      row("l", false, { amount: "-20.5" })], 0))).toEqual([["s", "l"]]);
    expect(unambiguousMatches([row("s", true, { amount: "9007199254740993.01" }),
      row("l", false, { amount: "9007199254740993.02" })], 0)).toEqual([]);
  });

  it("does not pair across instrument, currency, type, quantity or sign", () => {
    for (const over of [{ symbol: "MSFT" }, { currency: "EUR" }, { activity: "Fee" }, { quantity: "2" }, { amount: "-20" }])
      expect(unambiguousMatches([row("s", true), row("l", false, over)], 2)).toEqual([]);
  });

  it("offers nothing when either side has another candidate, including a held one", () => {
    expect(unambiguousMatches([row("s", true), row("l", false), row("l2", false)], 0)).toEqual([]);
    expect(unambiguousMatches([row("s", true), row("s2", true), row("l", false)], 0)).toEqual([]);
    expect(unambiguousMatches([row("s", true), row("l", false), row("held", false)], 0, new Set(["held"]))).toEqual([]);
    expect(unambiguousMatches([row("s", true), row("held", true), row("l", false)], 0, new Set(["held"]))).toEqual([]);
  });

  it("counts a record from a multi-record case as a candidate but never offers it", () => {
    const linked = [row("case", true, { symbol: "MSFT" }), row("case", false)];
    expect(unambiguousMatches([row("s", true), ...linked], 0)).toEqual([]);
    expect(unambiguousMatches([row("s", true), row("l", false), ...linked], 0)).toEqual([]);
  });

  it("applies the date tolerance to the alternatives as well", () => {
    const rows = [row("s", true), row("near", false), row("later", false, { tradeDate: "2026-05-09" })];
    expect(ids(unambiguousMatches(rows, 0))).toEqual([["s", "near"]]);
    expect(unambiguousMatches(rows, 1)).toEqual([]);
  });
});
