import { describe, expect, it } from "vitest";
import {
  EMPTY_SEAL_FORM,
  buildRetireReason,
  buildSealRequest,
  describeCoverage,
  describeVerification,
  parseSymbolList,
  shortIdentity,
  sortWorkingSets,
  workingSetFitProblems
} from "@/screens/data-operations-research-working-sets.view-model";
import type { ResearchWorkingSetSummary, ResearchWorkingSetVerification } from "@/types/research-working-sets.types";

const TODAY = "2026-12-13";

function summary(overrides: Partial<ResearchWorkingSetSummary> = {}): ResearchWorkingSetSummary {
  return {
    workingSetId: "ws-0123456789abcdef0123456789abcdef",
    name: "large-cap-h1-2024",
    purpose: null,
    symbols: ["AAPL", "MSFT"],
    from: "2024-01-02",
    to: "2024-06-28",
    eventTypes: [],
    datasetIdentity: "a".repeat(64),
    partitionCount: 250,
    totalBytes: 1_048_576,
    coveredWeekdays: 250,
    expectedWeekdays: 250,
    sources: ["stooq"],
    usageRights: "NotEstablished",
    sealedBy: "researcher",
    sealedAtUtc: "2026-12-01T09:00:00Z",
    isActive: true,
    retiredAtUtc: null,
    retireReason: null,
    ...overrides
  };
}

function verification(overrides: Partial<ResearchWorkingSetVerification> = {}): ResearchWorkingSetVerification {
  return {
    workingSetId: "ws-1",
    datasetIdentity: "a".repeat(64),
    verifiedAtUtc: "2026-12-13T10:00:00Z",
    integrity: "Intact",
    isActive: true,
    filesChecked: 250,
    missing: [],
    modified: [],
    unsealed: [],
    listsTruncated: false,
    explanation: "Every sealed partition is present and unchanged.",
    ...overrides
  };
}

describe("research working set view model", () => {
  it("normalises symbol lists the way the host does", () => {
    expect(parseSymbolList(" aapl, msft;AAPL  spy ")).toEqual(["AAPL", "MSFT", "SPY"]);
    expect(parseSymbolList("  ")).toEqual([]);
  });

  it("builds a bounded seal request and never sends event types", () => {
    const built = buildSealRequest({ name: " study ", symbols: "aapl msft", from: "2024-01-02", to: "2024-06-28", purpose: "" }, TODAY);
    expect(built).toEqual({ request: { name: "study", symbols: ["AAPL", "MSFT"], from: "2024-01-02", to: "2024-06-28" } });
  });

  it("refuses what the host would refuse", () => {
    const base = { name: "s", symbols: "AAPL", from: "2024-01-02", to: "2024-06-28", purpose: "" };
    expect(buildSealRequest(EMPTY_SEAL_FORM, TODAY)).toEqual({ error: "Name the working set." });
    expect(buildSealRequest({ ...base, name: "x".repeat(121) }, TODAY)).toHaveProperty("error");
    expect(buildSealRequest({ ...base, symbols: " , " }, TODAY)).toHaveProperty("error");
    expect(buildSealRequest({ ...base, symbols: Array.from({ length: 501 }, (_, index) => `S${index}`).join(",") }, TODAY)).toHaveProperty("error");
    expect(buildSealRequest({ ...base, from: "2024-07-01" }, TODAY)).toEqual({ error: "The last day must be on or after the first day." });
    expect(buildSealRequest({ ...base, from: "2024-02-30" }, TODAY)).toEqual({ error: "Choose the first and last day." });
    // Today's partitions are still being written, so the window must end before the current UTC day.
    expect(buildSealRequest({ ...base, to: TODAY }, TODAY)).toHaveProperty("error");
    expect(buildSealRequest({ ...base, to: "2026-12-12" }, TODAY)).toHaveProperty("request");
  });

  it("counts the window inclusively, like the host", () => {
    const base = { name: "s", symbols: "AAPL", purpose: "" };
    // 2014-01-11 .. 2024-01-18 is 3660 days counting both ends; one more day is refused.
    expect(buildSealRequest({ ...base, from: "2014-01-11", to: "2024-01-18" }, TODAY)).toHaveProperty("request");
    expect(buildSealRequest({ ...base, from: "2014-01-10", to: "2024-01-18" }, TODAY)).toHaveProperty("error");
  });

  it("reports a coverage gap as missing data instead of rounding it up", () => {
    expect(describeCoverage(summary())).toEqual({ text: "All 250 symbol-weekdays sealed", tone: "success" });
    expect(describeCoverage(summary({ coveredWeekdays: 2499, expectedWeekdays: 2500 }))).toEqual({
      text: "2499 of 2500 symbol-weekdays (99.9%); 1 missing",
      tone: "warning"
    });
    expect(describeCoverage(summary({ coveredWeekdays: 0, expectedWeekdays: 0 })).tone).toBe("warning");
  });

  it("says whether a backtest may read the verified set", () => {
    expect(describeVerification(verification())).toMatchObject({ title: "Intact", tone: "success", runnable: true });
    const changed = describeVerification(verification({ integrity: "Changed", missing: ["a"], modified: ["b", "c"], listsTruncated: true, explanation: "Stored data changed." }));
    expect(changed).toMatchObject({ tone: "danger", runnable: false });
    expect(changed.detail).toBe("Stored data changed. (1 missing, 2 modified, lists truncated)");
    expect(describeVerification(verification({ isActive: false }))).toMatchObject({ title: "Intact, but retired", runnable: false });
  });

  it("explains why a run would not fit the working set", () => {
    const set = summary();
    expect(workingSetFitProblems(set, ["aapl"], "2024-01-02", "2024-06-28")).toEqual([]);
    expect(workingSetFitProblems(set, ["AAPL", "NVDA"], "2023-12-29", "2024-07-01")).toEqual([
      "Not in the working set: NVDA.",
      "The run starts 2023-12-29, before the working set's first day 2024-01-02.",
      "The run ends 2024-07-01, after the working set's last day 2024-06-28."
    ]);
    expect(workingSetFitProblems(summary({ isActive: false, eventTypes: ["Trade"] }), ["AAPL"], "", "")).toHaveLength(2);
  });

  it("requires a bounded retire reason", () => {
    expect(buildRetireReason("  ")).toHaveProperty("error");
    expect(buildRetireReason("x".repeat(1001))).toHaveProperty("error");
    expect(buildRetireReason(" study closed ")).toEqual({ reason: "study closed" });
  });

  it("lists active sets first, newest seal first", () => {
    const sorted = sortWorkingSets([
      summary({ workingSetId: "old", sealedAtUtc: "2026-01-01T00:00:00Z" }),
      summary({ workingSetId: "retired", isActive: false, sealedAtUtc: "2026-12-12T00:00:00Z" }),
      summary({ workingSetId: "new", sealedAtUtc: "2026-06-01T00:00:00Z" })
    ]);
    expect(sorted.map((set) => set.workingSetId)).toEqual(["new", "old", "retired"]);
    expect(shortIdentity("abcdef0123456789")).toBe("abcdef012345");
  });
});
