// @vitest-environment node
import { Blob as NodeBlob } from "node:buffer";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { exportFinancialArrangementEvidence, replayFinancialArrangementEvidence } from "./financial-arrangement-evidence.api";
import type { FinancialArrangementPreviewRequest } from "@/types/financial-arrangement.types";

const request: FinancialArrangementPreviewRequest = {
  definition: {
    templateId: "fixed-rate-bullet", name: "Synthetic", currency: "USD", startDate: "2026-01-01", maturityDate: "2028-01-01",
    principal: "100000.1234567890123456789", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate: "6"
  }
};

describe("financial arrangement evidence transport", () => {
  const fetchMock = vi.fn();
  beforeEach(() => { fetchMock.mockReset(); vi.stubGlobal("fetch", fetchMock); });
  afterEach(() => vi.unstubAllGlobals());

  it("downloads the server's exact bytes without parsing monetary numbers", async () => {
    const bytes = '{"request":{"definition":{"principal":100000.1234567890123456789}},"contentHash":"retained"}';
    const blob = new NodeBlob([bytes], { type: "application/json" });
    const json = vi.fn();
    fetchMock.mockResolvedValue({ ok: true, blob: async () => blob, json });
    const controller = new AbortController();

    const result = await exportFinancialArrangementEvidence(request, { signal: controller.signal, allowDevelopmentFallback: true });

    expect(await result.text()).toBe(bytes);
    expect(json).not.toHaveBeenCalled();
    const [route, options] = fetchMock.mock.calls[0];
    expect(route).toBe("/api/financial-arrangements/evidence/export");
    expect(options.signal).toBe(controller.signal);
    expect(options.headers).not.toHaveProperty("x-meridian-dev-fixture");
    expect(JSON.parse(options.body).definition.principal).toBe("100000.1234567890123456789");
  });

  it("submits the original text, including repeated fields and exact decimals, for server validation", async () => {
    const raw = '{\n"principal":100000.1234567890123456789,"principal":0,"calls":[{"firstCallDate":"2027-01-01"}]\n}';
    fetchMock.mockResolvedValue({ ok: true, json: async () => ({ verified: false, packet: null, replay: null, diagnostics: [] }) });
    const controller = new AbortController();

    const result = await replayFinancialArrangementEvidence(raw, { signal: controller.signal, allowDevelopmentFallback: true });

    const [route, options] = fetchMock.mock.calls[0];
    expect(route).toBe("/api/financial-arrangements/evidence/replay");
    expect(JSON.parse(options.body)).toEqual({ packageJson: raw });
    expect(options.signal).toBe(controller.signal);
    expect(options.headers).not.toHaveProperty("x-meridian-dev-fixture");
    expect(result.verified).toBe(false);
  });

  it("preserves refused export errors instead of downloading an error document", async () => {
    fetchMock.mockResolvedValue({ ok: false, status: 400, text: async () => '{"error":"The arrangement is not calculated."}' });
    await expect(exportFinancialArrangementEvidence(request)).rejects.toMatchObject({ status: 400, message: "The arrangement is not calculated." });
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });
});
