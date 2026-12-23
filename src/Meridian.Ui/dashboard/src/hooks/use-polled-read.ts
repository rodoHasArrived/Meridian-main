import { useCallback, useEffect, useRef, useState } from "react";
import { useVisibleInterval } from "@/hooks/use-visible-interval";
import type { ApiRequestOptions } from "@/lib/api/http-client";
import { isApiError } from "@/lib/api-errors";

export interface PolledRead<T> {
  /** The last successful read. Cleared when access is refused. */
  data: T | null;
  /** The latest failure, or null when the latest read succeeded. Check it before calling `data` current. */
  error: unknown;
}

const REQUEST_TIMEOUT_MS = 15_000;

/**
 * Reads once, then again every `intervalMs` while the tab is visible. One request runs at a time.
 * A refused read (401 or 403) stops the polling: asking again cannot help until the page reloads.
 * Pass a stable `read` function; a new one starts over.
 */
export function usePolledRead<T>(read: (options: ApiRequestOptions) => Promise<T>, intervalMs: number): PolledRead<T> {
  const [state, setState] = useState<PolledRead<T>>({ data: null, error: null });
  const [refused, setRefused] = useState(false);
  const loadRef = useRef<() => Promise<void>>(undefined);

  useEffect(() => {
    let active: AbortController | null = null;
    let disposed = false;
    setState({ data: null, error: null });
    setRefused(false);
    const load = async () => {
      if (active) return;
      const controller = new AbortController();
      active = controller;
      const timer = window.setTimeout(() => controller.abort(), REQUEST_TIMEOUT_MS);
      try {
        const data = await read({ signal: controller.signal });
        if (!disposed) setState({ data, error: null });
      } catch (error) {
        if (disposed) return;
        const denied = isApiError(error) && (error.status === 401 || error.status === 403);
        if (denied) setRefused(true);
        setState(current => ({ data: denied ? null : current.data, error }));
      } finally {
        window.clearTimeout(timer);
        active = null;
      }
    };
    loadRef.current = load;
    void load();
    return () => {
      disposed = true;
      active?.abort();
    };
  }, [read]);

  useVisibleInterval(useCallback(() => loadRef.current?.(), []), refused ? null : intervalMs);
  return state;
}
