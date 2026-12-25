import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, renderHook } from "@testing-library/react";
import { useQuotesStream } from "@/hooks/use-quotes-stream";

class FakeEventSource {
  static instances: FakeEventSource[] = [];
  readonly listeners = new Map<string, Set<(event: MessageEvent<string> | Event) => void>>();
  closed = false;

  constructor(readonly url: string) {
    FakeEventSource.instances.push(this);
  }

  addEventListener(type: string, listener: (event: MessageEvent<string> | Event) => void) {
    const set = this.listeners.get(type) ?? new Set();
    set.add(listener);
    this.listeners.set(type, set);
  }

  emit(type: string, data?: string) {
    for (const listener of this.listeners.get(type) ?? []) {
      listener(data === undefined ? new Event(type) : new MessageEvent(type, { data }));
    }
  }

  close() {
    this.closed = true;
  }
}

describe("useQuotesStream", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    FakeEventSource.instances = [];
    vi.stubGlobal("EventSource", FakeEventSource);
  });

  afterEach(() => {
    // Drain any pending close-linger timers so connections never leak into the next test.
    vi.runAllTimers();
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it("stays closed and unhealthy without symbols", () => {
    const { result } = renderHook(() => useQuotesStream([]));
    expect(result.current.healthy).toBe(false);
    expect(FakeEventSource.instances).toHaveLength(0);
  });

  it("delivers pushed snapshots and closes the source on unmount", () => {
    const { result, unmount } = renderHook(() => useQuotesStream(["SPY"]));

    const payload = { timestamp: "2026-07-03T00:00:00Z", count: 0, quotes: [] };
    act(() => {
      FakeEventSource.instances[0]!.emit("quotes", JSON.stringify(payload));
    });

    expect(result.current.healthy).toBe(true);
    expect(result.current.snapshot).toEqual(payload);

    unmount();
    act(() => {
      vi.runAllTimers();
    });
    expect(FakeEventSource.instances[0]!.closed).toBe(true);
  });

  it("stops vouching for a frame after five seconds, even while heartbeats keep the stream healthy", () => {
    const { result } = renderHook(() => useQuotesStream(["SPY"]));
    const push = (timestamp: string) => act(() => {
      FakeEventSource.instances[0]!.emit("quotes", JSON.stringify({ timestamp, count: 0, quotes: [] }));
    });
    const wait = (ms: number) => act(() => { vi.advanceTimersByTime(ms); });

    push("1");
    wait(4_000);
    push("2");
    wait(4_000);
    expect(result.current.framesCurrent).toBe(true);

    act(() => FakeEventSource.instances[0]!.emit("heartbeat", "{}"));
    wait(1_000);
    expect(result.current).toMatchObject({ healthy: true, framesCurrent: false });

    push("3");
    expect(result.current.framesCurrent).toBe(true);
  });

  it("does not take a replayed frame for a new one", () => {
    const first = renderHook(() => useQuotesStream(["SPY"]));
    act(() => FakeEventSource.instances[0]!.emit("quotes", JSON.stringify({ timestamp: "1", count: 0, quotes: [] })));
    act(() => { vi.advanceTimersByTime(20_000); });

    const late = renderHook(() => useQuotesStream(["SPY"]));
    act(() => { vi.advanceTimersByTime(0); });

    expect(FakeEventSource.instances).toHaveLength(1);
    expect(late.result.current).toMatchObject({ healthy: true, framesCurrent: false, snapshot: { timestamp: "1" } });
    late.unmount();
    first.unmount();
  });
});
