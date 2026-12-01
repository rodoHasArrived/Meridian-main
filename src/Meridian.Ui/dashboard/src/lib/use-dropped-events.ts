import { useEffect, useState } from "react";
import { getQualityDroppedEvents } from "@/lib/api/data-quality-watch.api";
import type { QualityDroppedEvents } from "@/types/data-quality-watch.types";

/** What the status bar may say about dropped pipeline events. */
export interface DroppedEventsFact {
  total: number;
  symbols: number;
}

const POLL_INTERVAL_MS = 60_000;

/**
 * A counted, non-zero drop total, or null. Null covers every case the workstation cannot state a
 * count for: the host keeps no audit trail, the reader lacks permission, or the request failed.
 * None of those is "nothing dropped", so none of them renders as zero.
 */
export function toDroppedEventsFact(response: QualityDroppedEvents | null | undefined): DroppedEventsFact | null {
  if (!response || response.configured === false || response.message) return null;
  if (!Number.isFinite(response.totalDropped) || response.totalDropped <= 0) return null;
  return { total: response.totalDropped, symbols: Object.keys(response.dropsBySymbol ?? {}).length };
}

/** Polls the pipeline drop count for the shell status bar. */
export function useDroppedEvents(
  fetchDrops: typeof getQualityDroppedEvents = getQualityDroppedEvents,
  intervalMs: number = POLL_INTERVAL_MS
): DroppedEventsFact | null {
  const [fact, setFact] = useState<DroppedEventsFact | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    const load = async () => {
      try {
        const response = await fetchDrops({ signal: controller.signal });
        if (!controller.signal.aborted) setFact(toDroppedEventsFact(response));
      } catch {
        if (!controller.signal.aborted) setFact(null);
      }
    };
    void load();
    const timer = window.setInterval(() => void load(), intervalMs);
    return () => {
      controller.abort();
      window.clearInterval(timer);
    };
  }, [fetchDrops, intervalMs]);

  return fact;
}
