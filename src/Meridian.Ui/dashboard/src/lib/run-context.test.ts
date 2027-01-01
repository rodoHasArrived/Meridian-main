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
  it("keeps portable strategy selectors through attribution without forwarding notes or credentials", () => {
    const drill = new URL(investigationPath("R",
      "?returnStrategy=1&source=builder&strategyId=a&revision=v&projectId=p&experimentId=e&attemptId=t&workspace=history&researchFrom=2025-03-01&notes=secret&token=private"),
    "https://example.invalid");
    const back = new URL(researchPath(drill.searchParams), drill);
    expect(back.searchParams.get("returnStrategy")).toBe("1");
    expect(back.searchParams.get("attemptId")).toBe("t");
    expect(back.searchParams.get("researchFrom")).toBe("2025-03-01");
    expect(back.search).not.toMatch(/secret|private/);
  });
  it("preserves exact symbol and fill within a run, and ignores arbitrary redirect targets", () => {
    const next = new URL(investigationPath("A", "?runId=A&symbol=BRK.B&fillId=f&origin=https://other.invalid&redirect=evil"),
      "https://example.invalid");
    expect(next.searchParams.get("symbol")).toBe("BRK.B");
    expect(next.searchParams.get("fillId")).toBe("f");
    expect(researchPath(next.searchParams)).toBe("/strategy");
  });
});
