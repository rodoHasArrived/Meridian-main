// @vitest-environment node
import { describe, expect, it, vi } from "vitest";
import { apiGetJson } from "@/lib/api";
import { getQualityDroppedEvents } from "@/lib/api/data-quality-watch.api";
import { toDroppedEventsFact } from "./use-dropped-events";

vi.mock("@/lib/api", () => ({ apiGetJson: vi.fn().mockResolvedValue({}) }));

describe("dropped pipeline events", () => {
  it("reads the drop count from the host only, never from development fixtures", async () => {
    const controller = new AbortController();
    await getQualityDroppedEvents({ signal: controller.signal, allowDevelopmentFallback: true });
    expect(apiGetJson).toHaveBeenCalledWith("/api/quality/drops", { signal: controller.signal, allowDevelopmentFallback: false });
  });

  it("reports a counted, non-zero total with the number of affected symbols", () => {
    expect(toDroppedEventsFact({
      configured: true, totalDropped: 1204, dropsBySymbol: { AAPL: 1000, MSFT: 200, SPY: 4 }, timestamp: "2026-12-01T14:30:00Z"
    })).toEqual({ total: 1204, symbols: 3 });
  });

  it("does not turn an uncounted or unreadable total into a figure", () => {
    const timestamp = "2026-12-01T14:30:00Z";
    expect(toDroppedEventsFact(null)).toBeNull();
    expect(toDroppedEventsFact({ configured: true, totalDropped: 0, dropsBySymbol: {}, timestamp })).toBeNull();
    expect(toDroppedEventsFact({ configured: false, totalDropped: 0, dropsBySymbol: {}, message: "Audit trail not configured", timestamp })).toBeNull();
    // A host that predates the configured flag still says so in its message.
    expect(toDroppedEventsFact({ totalDropped: 0, dropsBySymbol: {}, message: "Audit trail not configured", timestamp })).toBeNull();
  });
});
