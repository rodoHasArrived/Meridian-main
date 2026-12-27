// @vitest-environment node
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  getQualityDashboard, getQualityGaps, getSecurityMasterQualityReport, getSymbols, hasDevelopmentFixtureUsage, remediateQualityGap,
  resetDevelopmentFixtureUsage, submitBackfill, triggerBackfill
} from "@/lib/api";
import { ApiResponseFormatError } from "@/lib/api-errors";
import { BACKFILL_API_ENDPOINTS, QUALITY_API_ENDPOINTS } from "@/lib/workstation-endpoints";

const request = { gapId: "synthetic-gap", dashboardVersion: "rev-42" };
const repair = {
  ...request, symbol: "EUR/USD", provider: "synthetic", from: "2026-11-29", to: "2026-11-30",
  gapStart: "2026-11-29T23:59:00Z", gapEnd: "2026-11-30T00:03:00Z", idempotencyKey: "synthetic-42"
};
const backfill = { provider: repair.provider, symbols: [repair.symbol], from: repair.from, to: repair.to };

describe("operational evidence and command receipts", () => {
  const fetchMock = vi.fn<typeof fetch>();
  beforeEach(() => {
    fetchMock.mockReset();
    vi.stubGlobal("fetch", fetchMock);
    resetDevelopmentFixtureUsage();
  });
  afterEach(() => vi.unstubAllGlobals());

  it.each([getQualityDashboard, getQualityGaps])("keeps a failed quality read unavailable (%s)", async (read) => {
    const { signal } = new AbortController();
    fetchMock.mockResolvedValueOnce(Response.json({ message: "Evidence unavailable" }, { status: 503 }));
    await expect(read({ signal, allowDevelopmentFallback: true })).rejects.toMatchObject({ status: 503 });
    expect(fetchMock).toHaveBeenCalledWith(expect.any(String), expect.objectContaining({ signal }));
    expect(hasDevelopmentFixtureUsage()).toBe(false);
  });

  it.each([202, 206, 404, 503, "fixture", "partial"] as const)("rejects incomplete monitoring evidence (%s)", async (status) => {
    const init: ResponseInit = typeof status === "number"
      ? { status }
      : { headers: status === "fixture" ? { "x-meridian-dev-fixture": "true" } : { "content-range": "items 0-1/3" } };
    fetchMock.mockResolvedValueOnce(Response.json([], init))
      .mockResolvedValueOnce(Response.json({ violations: [] }, init));
    await expect(getSymbols({ requireCompleteResponse: true })).rejects.toThrow();
    await expect(getSecurityMasterQualityReport()).rejects.toThrow();
    expect(hasDevelopmentFixtureUsage()).toBe(false);
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it.each(["", "  ", "null"])("distinguishes missing evidence (%j) from an empty collection", async (body) => {
    fetchMock.mockResolvedValueOnce(new Response(body)).mockResolvedValueOnce(new Response(body));
    await expect(getSymbols({ requireCompleteResponse: true })).rejects.toBeInstanceOf(ApiResponseFormatError);
    await expect(getSymbols()).resolves.toBeNull();
    expect(hasDevelopmentFixtureUsage()).toBe(false);
  });

  it("rejects redirected evidence even when the final endpoint returned a valid collection", async () => {
    const response = Response.json([]);
    Object.defineProperty(response, "redirected", { value: true });
    fetchMock.mockResolvedValueOnce(response);
    await expect(getSymbols({ requireCompleteResponse: true })).rejects.toBeInstanceOf(ApiResponseFormatError);
    expect(fetchMock).toHaveBeenCalledExactlyOnceWith(expect.any(String), expect.objectContaining({ redirect: "error" }));
  });

  it("bypasses cached responses for both monitoring verification and the retained coverage report", async () => {
    fetchMock.mockResolvedValueOnce(Response.json([])).mockResolvedValueOnce(Response.json({ violations: [] }));
    await expect(getSymbols({ requireCompleteResponse: true })).resolves.toEqual([]);
    await expect(getSecurityMasterQualityReport()).resolves.toEqual({ violations: [] });
    expect(fetchMock).toHaveBeenCalledTimes(2);
    for (const [, options] of fetchMock.mock.calls) expect(options?.cache).toBe("no-store");
  });

  it.each([200, 202])("uses HTTP %i independently of the claimed status and preserves the gap identity", async (status) => {
    const body = { ...repair, message: "Received", status: "Completed", httpStatus: 201 };
    fetchMock.mockResolvedValueOnce(Response.json(body, { status }));
    await expect(remediateQualityGap(repair.symbol, request)).resolves.toEqual({ ...body, httpStatus: status });
    expect(fetchMock).toHaveBeenCalledExactlyOnceWith(`${QUALITY_API_ENDPOINTS.gaps}/EUR%2FUSD`, expect.objectContaining({
      method: "POST", body: JSON.stringify(request)
    }));
  });

  it.each([
    [409, "Dashboard revision changed"],
    [403, "Backfill permission required"],
    [502, "Provider could not restore this interval"]
  ] as const)("preserves the server reason and correlation ID on HTTP %i without retrying", async (status, message) => {
    const body = { ...repair, message };
    fetchMock.mockResolvedValueOnce(Response.json(body, { status, headers: { "x-correlation-id": "trace-42" } }));
    await expect(remediateQualityGap(repair.symbol, request)).rejects.toMatchObject({
      status, message, responseBody: JSON.stringify(body), correlationId: "trace-42"
    });
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it("preserves a failed business outcome, an accepted job and the previewed range", async () => {
    const failed = { ...backfill, success: false, error: "No data returned" };
    const queued = { ...backfill, executionPolicy: "queued" as const, scheduledAt: null, submissionId: "job-42" };
    fetchMock.mockResolvedValueOnce(Response.json(failed))
      .mockResolvedValueOnce(Response.json({ executionId: "job-42", status: "Queued" }, { status: 202 }));
    await expect(triggerBackfill(backfill)).resolves.toEqual({ ...failed, httpStatus: 200 });
    await expect(submitBackfill(queued)).resolves.toEqual({ executionId: "job-42", status: "Queued", httpStatus: 202 });
    for (const [index, body] of [backfill, queued].entries()) {
      expect(fetchMock).toHaveBeenNthCalledWith(index + 1, BACKFILL_API_ENDPOINTS.run, expect.objectContaining({
        method: "POST", body: JSON.stringify(body)
      }));
    }
  });

  it("rejects an empty response without inventing a receipt or resubmitting", async () => {
    fetchMock.mockResolvedValueOnce(new Response(null, { status: 204 }));
    await expect(triggerBackfill(backfill)).rejects.toBeInstanceOf(ApiResponseFormatError);
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });
});
