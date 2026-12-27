import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { compareMarginStressRuns, runMarginStress } from "@/lib/api";
import { candidate, comparison, reference } from "@/test/margin-stress-retained-fixtures";

const fetchMock = vi.fn<typeof fetch>();
const endpoint = "/api/workstation/reconciliation/margin-control/stress-runs";
beforeEach(() => { fetchMock.mockReset(); vi.stubGlobal("fetch", fetchMock); });
afterEach(() => vi.unstubAllGlobals());

describe("margin stress public HTTP adapter", () => {
  it("submits an explicit retained source with frozen execution inputs and the cancellation signal", async () => {
    const controller = new AbortController();
    fetchMock.mockResolvedValue(new Response(JSON.stringify(candidate), { status: 200 }));
    const request = {
      sourceRunId: reference.runId, retain: true, note: "Synthetic revision",
      scenarios: candidate.scenarios.map(({ scenario }) => scenario), proposals: null
    };
    const result = await runMarginStress(request, { signal: controller.signal });
    expect(fetchMock).toHaveBeenCalledOnce();
    expect(fetchMock).toHaveBeenCalledWith(endpoint, expect.objectContaining({ method: "POST", signal: controller.signal, body: JSON.stringify(request) }));
    expect(JSON.parse(String(fetchMock.mock.calls[0][1]?.body))).not.toHaveProperty("accounts");
    expect(result.sourceRunId).toBe(reference.runId);
  });

  it("exposes the comparison through the public facade and preserves server null deltas", async () => {
    const controller = new AbortController();
    const response = { ...comparison, accounts: [{ ...comparison.accounts[0], stressedFinancingCostChange: null }] };
    fetchMock.mockResolvedValue(new Response(JSON.stringify(response), { status: 200 }));
    const request = { referenceRunId: reference.runId, referenceScenarioName: comparison.referenceScenario.name, candidateRunId: candidate.runId, candidateScenarioName: comparison.candidateScenario.name };
    const result = await compareMarginStressRuns(request, { signal: controller.signal });
    expect(fetchMock).toHaveBeenCalledWith(`${endpoint}/compare`, expect.objectContaining({ method: "POST", signal: controller.signal, body: JSON.stringify(request) }));
    expect(result).toEqual(response);
    expect(result.accounts[0].stressedFinancingCostChange).toBeNull();
  });

  it("preserves a server refusal without substituting a comparison or changing any financial state", async () => {
    fetchMock.mockResolvedValue(new Response(JSON.stringify({ title: "Retained source unavailable", detail: "A selected retained run is inaccessible." }), { status: 404, headers: { "content-type": "application/problem+json" } }));
    await expect(compareMarginStressRuns({ referenceRunId: reference.runId, referenceScenarioName: "Reference decline", candidateRunId: candidate.runId, candidateScenarioName: "Stronger decline" })).rejects.toThrow(/inaccessible/);
    expect(fetchMock).toHaveBeenCalledOnce();
    expect(fetchMock.mock.calls[0][0]).toBe(`${endpoint}/compare`);
  });
});
