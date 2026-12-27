import { describe, expect, it } from "vitest";
import { investigationPath, researchPath } from "./run-context";

describe("retained run navigation", () => {
  it("round-trips an ordered research pair without transplanting an old fill", () => {
    const next = new URL(investigationPath("B + 1",
      "?runId=A&symbol=OLD&fillId=123&section=review&baseRunId=A&comparisonRunId=B+%2B+1&fundAccountId=book&from=2026-01-02"),
      "https://example.invalid");
    expect(next.searchParams.get("runId")).toBe("B + 1");
    expect(next.searchParams.has("symbol")).toBe(false);
    expect(next.searchParams.has("fillId")).toBe(false);
    expect(researchPath(next.searchParams)).toBe("/strategy/promotions?baseRunId=A&comparisonRunId=B+%2B+1&fundAccountId=book&from=2026-01-02");
  });
  it("preserves exact symbol and fill within a run, and ignores arbitrary redirect targets", () => {
    const next = new URL(investigationPath("A", "?runId=A&symbol=BRK.B&fillId=f&origin=https://other.invalid&redirect=evil"),
      "https://example.invalid");
    expect(next.searchParams.get("symbol")).toBe("BRK.B");
    expect(next.searchParams.get("fillId")).toBe("f");
    expect(researchPath(next.searchParams)).toBe("/strategy");
  });
});
