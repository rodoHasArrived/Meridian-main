// @vitest-environment node
import { describe, expect, it, vi } from "vitest";
import { apiGetJson } from "@/lib/api";
import { getJournalExecutionQuality, getOrderTimeline } from "./execution-workflows.api";

vi.mock("@/lib/api", () => ({ apiGetJson: vi.fn() }));

describe("execution quality request", () => {
  it.each(["0", "50.125000000000000000000001"])("forwards the exact budget %s and run without any fixture fallback", async budgetBasisPoints => {
    const signal = new AbortController().signal;
    await getJournalExecutionQuality("acct", { signal, allowDevelopmentFallback: true }, {
      runId: "alpha & beta/1", budgetBasisPoints, to: "2026-03-08T00:00:00Z"
    });
    expect(apiGetJson).toHaveBeenCalledWith(
      `/api/execution/journal/execution-quality?accountId=acct&runId=alpha+%26+beta%2F1&budgetBasisPoints=${budgetBasisPoints}&to=2026-03-08T00%3A00%3A00Z`,
      { signal, allowDevelopmentFallback: false }
    );
  });
});

describe("order timeline request", () => {
  it("names the attempt only when one was chosen", async () => {
    await getOrderTimeline("acct", "x/1", {}, "copy&2");
    expect(apiGetJson).toHaveBeenLastCalledWith("/api/execution/journal/orders/x%2F1/timeline?accountId=acct&attemptId=copy%262", { allowDevelopmentFallback: false });
    await getOrderTimeline("acct", "x/1");
    expect(apiGetJson).toHaveBeenLastCalledWith("/api/execution/journal/orders/x%2F1/timeline?accountId=acct", { allowDevelopmentFallback: false });
  });
});
