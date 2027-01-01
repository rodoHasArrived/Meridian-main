import { act, renderHook, waitFor } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { buildRouteFocusState } from "@/app-shell.route-focus";
import { runRow, fieldNames, filterRows, type Row } from "./library-model";
import type { RetainedRun } from "./catalog";
import { handoff, revisionPatch, workspaceSearch } from "./navigation";
import { pages, useRecord } from "./resource";

const date = "2026-10-01T00:00:00Z";
const row: Row = {
  name: "Pairs", source: "builder", strategyId: "pair", description: "Spread compression",
  type: "Definition", route: "Builder", lifecycle: "Research", revision: "current", revisions: ["previous"],
  asset: "Equity", symbols: "AAA, BBB", research: "Missing", compatibility: "Research only",
  paper: "Unknown", live: "Unknown", backtest: date, activity: date, freshness: "Mutable", blockers: "No seal",
  tags: "swing", archive: "Archived"
};

describe("strategy workspace", () => {
  it.each(fieldNames)("searches, filters and orders %s", key => {
    const other: Row = { ...row, [key]: ["backtest", "activity"].includes(key) ? "2026-12-01" : "zzz" };
    expect(filterRows([row, other], "", { [key]: row[key] }, key, false)).toEqual([row]);
    expect(filterRows([row, other], row[key]!, {}, key, false)).toContain(row);
    expect(filterRows([row, other], "", {}, key, true)).toEqual([other, row]);
    expect(filterRows([other, row], "", {}, key, false)).toEqual([row, other]);
  });

  it("compares absolute times across offsets and keeps absent timestamps last in either direction", () => {
    const older = { ...row, freshness: "2026-10-01T01:00:00+02:00" };
    const newer = { ...row, freshness: date };
    const missing = { ...row, freshness: "Unknown" };
    expect(filterRows([missing, newer, older], "", {}, "freshness", false)).toEqual([older, newer, missing]);
    expect(filterRows([missing, older, newer], "", {}, "freshness", true)).toEqual([newer, older, missing]);
  });

  it("matches earlier revisions without rewriting the selected revision", () => {
    expect(filterRows([row], "BBB sWinG", { revision: "previous" }, "name", false)).toEqual([row]);
    expect(row.revision).toBe("current");
  });

  it("does not treat a completed research publication as running, eligible or approved", () => {
    const run = {
      strategyId: "composed-research-abc", strategyName: "A", status: "Completed", mode: "Backtest", engine: "Internal",
      startedAt: date, lastUpdatedAt: date
    } as RetainedRun;
    expect(runRow([run])).toMatchObject({ lifecycle: "Research only", compatibility: "Research only", paper: "Unknown", live: "Unknown" });
    expect(runRow([{ ...run, strategyId: "x", mode: "Paper", status: "Paused" }])).toMatchObject({ lifecycle: "Paused", paper: "Paused", live: "Unknown" });
  });

  it("reports server review stages independently of the paper and live runtimes", () => {
    const run = { strategyId: "x", strategyName: "A", status: "Completed", mode: "Paper", engine: "Internal",
      startedAt: date, lastUpdatedAt: date, promotion: { state: "CandidateForLive", requiresReview: true, reason: "Review paper" }
    } as RetainedRun;
    expect(runRow([run])).toMatchObject({ lifecycle: "Live review", paper: "Completed", live: "Unknown", blockers: "Review paper" });
    expect(runRow([{ ...run, mode: "Backtest", promotion: null }])).toMatchObject({ lifecycle: "Research", paper: "Unknown", live: "Unknown" });
  });

  it("removes dependent choices and never forwards private or unrecognized fields", () => {
    const params = new URLSearchParams("source=builder&strategyId=x&revision=a&projectId=p&attemptId=1&experimentId=e&evidenceId=r&compare=x,y&dataset=d&researchFrom=2025-01-01&notes=private&token=secret&fundAccountId=account");
    const next = workspaceSearch(params, revisionPatch("b"));
    expect(Object.fromEntries(next)).toEqual({ source: "builder", strategyId: "x", revision: "b", projectId: "p", dataset: "d", researchFrom: "2025-01-01" });
    expect(handoff(params, "/strategy/quant-lab")).not.toMatch(/account|token|private/);
  });

  it("leaves focus in local controls until the selected strategy or section changes", () => {
    const key = (search: string) => buildRouteFocusState("/strategy/library", "?source=builder&strategyId=x" + search, "").routeKey;
    expect(key("&benchmark=A&researchFrom=2024-01-01&inspector=findings&timestamp=1")).toBe(key(""));
    expect(key("&workspace=history")).not.toBe(key(""));
  });

  it("reads all pages and refuses a repeated cursor", async () => {
    const { signal } = new AbortController();
    expect(await pages(async offset => ({ offset, nextOffset: offset ? null : 1, items: [offset] }), signal)).toEqual([0, 1]);
    await expect(pages(async offset => ({ offset, nextOffset: offset, items: [] }), signal)).rejects.toThrow();
  });

  it("aborts a stale request and rejects late results even when the transport ignores the signal", async () => {
    let finish!: (value: string) => void;
    let first!: AbortSignal;
    const { result, rerender } = renderHook((key: string) => useRecord(key, async signal => {
      if (key === "B") return "current";
      first = signal;
      return new Promise<string>(resolve => { finish = resolve; });
    }), { initialProps: "A" });
    rerender("B");
    expect(first.aborted).toBe(true);
    await waitFor(() => expect(result.current.data).toBe("current"));
    await act(async () => finish("old"));
    expect(result.current.data).toBe("current");
  });
});
