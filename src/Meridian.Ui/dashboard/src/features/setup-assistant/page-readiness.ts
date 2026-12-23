import { useEffect, useRef, useState } from "react";
import { apiGetJson } from "@/lib/api/http-client";
import type { SetupPageCapabilityDto, SetupPageReadinessDto } from "@/types";

export const SETUP_ASSISTANT_PAGE_READINESS_ROUTE = "/api/workstation/setup-assistant/page-readiness";

/** How long an answer is reused when the operator returns to a page. */
export const PAGE_READINESS_REUSE_MS = 60_000;

export type LoadPageReadiness = (page: string, signal: AbortSignal) => Promise<SetupPageReadinessDto>;

export const loadPageReadiness: LoadPageReadiness = (page, signal) =>
  apiGetJson<SetupPageReadinessDto>(`${SETUP_ASSISTANT_PAGE_READINESS_ROUTE}?page=${encodeURIComponent(page)}`, {
    signal,
    requireCompleteResponse: true
  });

/**
 * The capabilities the current page needs that the host reports as blocked or degraded. The host
 * decides which capabilities a page needs. A failed read returns nothing: it is not evidence that
 * the page is limited, and the page's own requests report a host that cannot be reached.
 */
export function usePageReadiness(
  page: string,
  enabled: boolean,
  load: LoadPageReadiness = loadPageReadiness
): SetupPageCapabilityDto[] {
  const answers = useRef(new Map<string, { readiness: SetupPageReadinessDto; loadedAt: number }>());
  const [current, setCurrent] = useState<{ page: string; readiness: SetupPageReadinessDto } | null>(null);

  useEffect(() => {
    if (!enabled) return undefined;
    const known = answers.current.get(page);
    if (known && Date.now() - known.loadedAt < PAGE_READINESS_REUSE_MS) {
      setCurrent({ page, readiness: known.readiness });
      return undefined;
    }
    const controller = new AbortController();
    load(page, controller.signal)
      .then((readiness) => {
        if (controller.signal.aborted || !Array.isArray(readiness?.capabilities)) return;
        answers.current.set(page, { readiness, loadedAt: Date.now() });
        setCurrent({ page, readiness });
      })
      .catch(() => {
        // An answer that can no longer be confirmed must not stay on screen.
        if (!controller.signal.aborted) setCurrent(null);
      });
    return () => controller.abort();
  }, [enabled, load, page]);

  // Never show one page's answer above another while the next answer loads.
  return enabled && current?.page === page
    ? current.readiness.capabilities.filter((capability) => capability.needsAttention)
    : [];
}
