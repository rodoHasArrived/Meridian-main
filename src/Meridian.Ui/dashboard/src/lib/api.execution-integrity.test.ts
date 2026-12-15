// @vitest-environment node
import { readFileSync } from "node:fs";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { OrderSubmitRequest } from "@/types";
import { cancelAllOrders, getExecutionControls, readOrderSubmissionRefusal, submitOrder } from "./api";
import { getExecutionOrderTerms, isOrderImpactForDraft, previewExecutionOrder, type OrderImpact } from "./api/execution-workflows.api";
import { isPositiveOrderDecimal } from "./order-request";

// These exact bodies are also posted to the .NET endpoints with a simulated manager.
const requests = JSON.parse(readFileSync(
  new URL("../../../../../tests/fixtures/execution/browser-order-requests.json", import.meta.url), "utf8"
)) as OrderSubmitRequest[];
const market = requests[0];
const impactFor = (request: OrderSubmitRequest): OrderImpact => ({
  fundAccountId: request.fundAccountId!, symbol: request.symbol, side: request.side,
  orderType: request.type, quantity: String(request.quantity), executionMode: "Paper", revision: "review-01"
});
const preview = (request = market) => ({
  canSubmit: true, requiresApproval: false,
  checks: [{ code: "RISK_CHECKED", status: "passed", message: "Evaluated" }], fingerprint: "ticket-01", impact: impactFor(request),
  evaluatedAt: "2026-06-01T12:00:00Z", expiresAt: "2026-06-01T12:00:30Z"
});

describe("execution request and receipt integrity", () => {
  const transport = vi.fn();
  beforeEach(() => {
    transport.mockReset();
    vi.stubGlobal("fetch", transport);
  });
  afterEach(() => vi.unstubAllGlobals());

  it.each(requests)("previews and submits the same exact $type order without conflicting fields", async request => {
    transport.mockResolvedValueOnce(Response.json(preview(request))).mockResolvedValueOnce(Response.json({ success: true }));
    const controller = new AbortController();
    const result = await previewExecutionOrder(request, controller.signal);
    await submitOrder({ ...request, previewRevision: result.impact?.revision });
    expect(transport.mock.calls.map(([url]) => url)).toEqual(["/api/execution/orders/preview", "/api/execution/orders/submit"]);
    const [read, write] = transport.mock.calls.map(([, init]) => init);
    expect(read.signal).toBe(controller.signal);
    expect(read.method).toBe("POST");
    expect(write.method).toBe("POST");
    expect(JSON.parse(read.body)).toEqual(request);
    expect(write.body).toBe(read.body);
    expect(read.headers).not.toHaveProperty("X-Meridian-Preview-Revision");
    expect(write.headers).toMatchObject({ "X-Meridian-Preview-Revision": "review-01", "Content-Type": "application/json" });
  });

  it.each([
    { type: "Stop", limitPrice: "2" }, { type: "StopMarket", limitPrice: "2" },
    { type: "StopLimit", stopPrice: "3" }, { type: "StopLimit", limitPrice: "4" },
    { type: "Limit", limitPrice: "2", stopPrice: "2" }, { type: "Market", stopPrice: "1" },
    { quantity: "0" }, { quantity: "-1" }, { quantity: "1e6" }, { quantity: "0.00000000000000000000000000001" },
    { quantity: "79228162514264337593543950336" }, { quantity: Number.MAX_SAFE_INTEGER + 1 }, { quantity: NaN },
    { fundAccountId: "no-account" }, { fundAccountId: "00000000-0000-0000-0000-000000000000" },
    { previewRevision: "" }
  ])("rejects incompatible, ambiguous or lossy order inputs before transport %j", async invalid => {
    const draft = { ...market, ...invalid } as OrderSubmitRequest;
    await expect(previewExecutionOrder(draft)).rejects.toThrow();
    await expect(submitOrder(draft)).rejects.toThrow();
    expect(transport).not.toHaveBeenCalled();
  });

  it("retains the maximum decimal coefficient and smallest positive scale", () => {
    expect(isPositiveOrderDecimal("79228162514264337593543950335")).toBe(true);
    expect(isPositiveOrderDecimal("0.0000000000000000000000000001")).toBe(true);
  });

  it("compares identity and exact quantity, including the resolved instrument", () => {
    const evidence = { ...impactFor(market), quantity: "10.1250", securityId: "sec-a" };
    expect(isOrderImpactForDraft(evidence, { ...market, securityId: "sec-a" })).toBe(true);
    expect(isOrderImpactForDraft(evidence, { ...market, securityId: "sec-b" })).toBe(false);
    expect(isOrderImpactForDraft(evidence, { ...market, quantity: "10.125000000000000001" })).toBe(false);
  });

  it.each([{ fundAccountId: null }, { side: "Sell" }, { orderType: "Limit" }, { symbol: "OTHER" },
    { quantity: "11" }, { revision: "" }, { executionMode: "" }, { fundAccountId: 123 }, { symbol: 10 }])("rejects a mismatched server response %j", async fields => {
    transport.mockResolvedValueOnce(Response.json({ ...preview(), impact: { ...impactFor(market), ...fields } }));
    await expect(previewExecutionOrder(market)).rejects.toThrow(/did not establish/);
  });

  it("rejects an affirmative preview without checks", async () => {
    transport.mockResolvedValueOnce(Response.json({ ...preview(), checks: [] }));
    await expect(previewExecutionOrder(market)).rejects.toThrow(/did not establish/);
  });

  it.each(["blocked", "unassessed", "unknown"])("refuses contradictory preview approval with a %s check", async status => {
    transport.mockResolvedValueOnce(Response.json({
      ...preview(), checks: [{ code: "RISK", message: "Review required", status }]
    }));
    await expect(previewExecutionOrder(market)).rejects.toThrow(/did not establish/);
  });

  it("distinguishes an explicit stale-preview refusal from an ambiguous conflict", async () => {
    for (const stale of [true, false]) {
      const body = { type: stale ? "https://meridian.io/errors/execution-preview-changed" : "conflict",
        success: false, errorMessage: "Position changed." };
      transport.mockResolvedValueOnce(Response.json(body, { status: 409 }));
      const outcome = await submitOrder({ ...market, previewRevision: "review-01" }).catch(readOrderSubmissionRefusal);
      expect(outcome).toBe(stale ? "Position changed." : null);
    }
    expect(transport).toHaveBeenCalledTimes(2);
  });

  it("uses no synthetic control permissions or gateway terms on service failure", async () => {
    transport.mockImplementation(() => Promise.resolve(new Response("offline", { status: 503 })));
    await expect(getExecutionControls()).rejects.toMatchObject({ status: 503 });
    await expect(getExecutionOrderTerms()).rejects.toMatchObject({ status: 503 });
  });

  it("retains every reported survivor from a typed failure and never retries the sweep", async () => {
    const receipt = { actionId: "cancel-01", message: "Recovery required", status: "Partial", occurredAt: "2026-06-01T12:00:00Z",
      stillWorking: Array.from({ length: 13 }, (_, i) => ({ orderId: String(i), symbol: "MSFT", reason: "Pending" })) };
    transport.mockResolvedValueOnce(Response.json(receipt, { status: 502 }));
    await expect(cancelAllOrders()).resolves.toEqual(receipt);
    expect(transport).toHaveBeenCalledTimes(1);
    expect(transport).toHaveBeenCalledWith("/api/execution/orders/cancel-all", expect.objectContaining({ method: "POST", body: undefined }));
  });

  it("never treats revoked authority or a failed transport as successful cancellation", async () => {
    for (const status of [403, 502]) {
      transport.mockResolvedValueOnce(Response.json({ actionId: "cancel-01", status: "Completed", stillWorking: [] }, { status }));
      await expect(cancelAllOrders()).rejects.toMatchObject({ status });
    }
    expect(transport).toHaveBeenCalledTimes(2);
  });
});
