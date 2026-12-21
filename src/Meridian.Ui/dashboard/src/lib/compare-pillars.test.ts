import { describe, expect, it } from "vitest";
import { comparePillars } from "./compare-pillars";

describe("retained pillar comparison", () => {
  it("sorts the union without rounding, filling gaps or replacing first matches", () => {
    const left = [
      { date: "2028-03-01", value: "0.123456789012345678", tenor: null },
      { date: "2028-01-01", value: 0 },
      { date: "2028-01-01", value: "9" }
    ];
    const right = [
      { date: "2028-02-01", value: "-0.0100" },
      { date: "2028-03-01", value: "0.000", tenor: "2M" }
    ];
    expect(comparePillars(left, right)).toEqual([
      { date: "2028-01-01", inspect: "0", compare: "Absent", tenor: "—" },
      { date: "2028-02-01", inspect: "Absent", compare: "-0.0100", tenor: "—" },
      { date: "2028-03-01", inspect: "0.123456789012345678", compare: "0.000", tenor: "2M" }
    ]);
    expect(comparePillars([], [])).toEqual([]);
    expect(comparePillars([], [left[2]!])).toEqual([
      { date: "2028-01-01", inspect: "Absent", compare: "9", tenor: "—" }
    ]);
  });

  it.each([500, 1000])("bounds input date reads for %i overlapping pillars", (size) => {
    let reads = 0;
    const points = Array.from({ length: size }, (_, i) => {
      const date = new Date(Date.UTC(2028, 0, i + 1)).toISOString().slice(0, 10);
      return { get date() { reads++; return date; }, value: "1" };
    });
    expect(comparePillars(points, points)).toHaveLength(size);
    expect(reads).toBeLessThanOrEqual(6 * size);
  });
});
