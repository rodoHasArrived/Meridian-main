import { act, renderHook } from "@testing-library/react";
import { useCoveredCallScreenViewModel } from "./covered-call-screen.view-model";
import type { CoveredCallChainPreview } from "@/types/covered-call.types";

const snapshot: CoveredCallChainPreview = { underlyingSymbol: "SPY", asOf: "2026-12-04", underlyingPrice: 500, candidates: [], totalContractsScanned: 0, filtersPassed: 0 };

describe("covered-call screening snapshot", () => {
  it("retains exactly the query boundaries used for the returned candidate assessment", async () => {
    const services = { previewChain: vi.fn(async () => snapshot), listRuns: vi.fn(async () => []) };
    const { result } = renderHook(() => useCoveredCallScreenViewModel({ services, chainPreviewDebounceMs: 100000 }));
    act(() => { result.current.setField("minStrike", "500"); result.current.setField("minDte", "25"); result.current.setField("maxDte", "60"); result.current.setField("maxDelta", "0.35"); });
    await act(async () => { await result.current.refreshChainPreview(); });
    expect(result.current.chainPreview.status).toBe("ready");
    expect(result.current.chainPreview.appliedFilters).toEqual({ minDte: 25, maxDte: 60, maxDelta: 0.35 });
  });

  it("discards a late snapshot after filters change, even when the transport ignores abort", async () => {
    let finish: (value: CoveredCallChainPreview) => void = () => {};
    const services = { previewChain: vi.fn(() => new Promise<CoveredCallChainPreview>((resolve) => { finish = resolve; })), listRuns: vi.fn(async () => []) };
    const { result } = renderHook(() => useCoveredCallScreenViewModel({ services, chainPreviewDebounceMs: 100000 }));
    act(() => { result.current.setField("minStrike", "500"); });
    let request: Promise<void>;
    act(() => { request = result.current.refreshChainPreview(); });
    act(() => { result.current.setField("maxDelta", "0.2"); });
    await act(async () => { finish(snapshot); await request; });
    expect(result.current.chainPreview.data).toBeNull();
    expect(result.current.chainPreview.status).toBe("loading");
  });
});
