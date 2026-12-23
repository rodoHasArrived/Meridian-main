import { act, cleanup, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { usePolledRead } from "@/hooks/use-polled-read";
import { ApiError } from "@/lib/api-errors";

const tick = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });

describe("usePolledRead", () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { cleanup(); vi.useRealTimers(); });

  it("keeps the last data beside a later failure and recovers on the next poll", async () => {
    const read = vi.fn().mockResolvedValueOnce("first").mockRejectedValueOnce(new Error("offline")).mockResolvedValue("second");
    const { result } = renderHook(() => usePolledRead(read, 1_000));
    await tick(0);
    expect(result.current).toEqual({ data: "first", error: null });
    await tick(1_000);
    expect(result.current.data).toBe("first");
    expect(result.current.error).toBeInstanceOf(Error);
    await tick(1_000);
    expect(result.current).toEqual({ data: "second", error: null });
  });

  it("clears the data and stops asking once access is refused", async () => {
    const refusal = new ApiError({ path: "/api/health/events", status: 403 });
    const read = vi.fn().mockResolvedValueOnce("first").mockRejectedValue(refusal);
    const { result } = renderHook(() => usePolledRead(read, 1_000));
    await tick(1_000);
    expect(result.current).toEqual({ data: null, error: refusal });
    await tick(10_000);
    expect(read).toHaveBeenCalledTimes(2);
  });

  it("runs one request at a time and drops an answer that arrives after unmount", async () => {
    const read = vi.fn((options: { signal?: AbortSignal }) => new Promise<string>((_, reject) => options.signal?.addEventListener("abort", () => reject(new Error("aborted")))));
    const { unmount } = renderHook(() => usePolledRead(read, 1_000));
    await tick(5_000);
    expect(read).toHaveBeenCalledTimes(1);
    unmount();
    expect(read.mock.calls[0][0].signal?.aborted).toBe(true);
  });
});
