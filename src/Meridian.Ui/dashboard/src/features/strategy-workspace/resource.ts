import { useCallback, useEffect, useRef, useState } from "react";
import { ApiError } from "@/lib/api-errors";
import { researchError } from "@/lib/api/research-projects.api";
import type { ResearchPage } from "@/types";

export function message(error: unknown) {
  const refusal = researchError(error);
  if (refusal) return [refusal.error, refusal.currentRevision ? 'Current revision ' + refusal.currentRevision + '.' : ''].join(' ').trim();
  if (error instanceof ApiError) {
    if (error.status === 401 || error.status === 403) return "Access denied. Check your strategy permissions.";
    if (error.status === 404) return "Record not found in this workspace.";
  }
  return error instanceof Error ? error.message : "Unable to read the selected record.";
}

export function authoritative(signal: AbortSignal) {
  return { signal, allowDevelopmentFallback: false, requireCompleteResponse: true };
}

export function verify(condition: unknown): asserts condition {
  if (!condition) throw new Error("The record does not match the selected identity. Refresh or choose another record.");
}

export async function pages<T>(read: (offset: number) => Promise<ResearchPage<T>>, signal: AbortSignal, stopAt?: (item: T) => boolean) {
  const rows: T[] = [];
  let offset: number | null = 0;
  while (offset !== null) {
    signal.throwIfAborted();
    const page: ResearchPage<T> = await read(offset);
    verify(page.offset === offset && (page.nextOffset === null || (Number.isSafeInteger(page.nextOffset) && page.nextOffset > offset)));
    rows.push(...page.items);
    if (stopAt && page.items.some(stopAt)) break;
    offset = page.nextOffset;
  }
  return rows;
}

type Read<T> = { key: string; data?: T; error?: string; partial?: boolean };

/** Key the render as well as the request. A new location must never paint the previous result,
 * even for the render before effect cleanup or when a transport ignores cancellation. */
export function useRecord<T>(key: string | null, read: (signal: AbortSignal, publish: (data: T) => void) => Promise<T>) {
  const [response, setResponse] = useState<Read<T>>();
  const [retry, setRetry] = useState(0);
  const latest = useRef(read);
  useEffect(() => { latest.current = read; });
  const request = key === null ? null : JSON.stringify([key, retry]);
  useEffect(() => {
    setResponse(undefined);
    if (request === null) return;
    const controller = new AbortController();
    const { signal } = controller;
    void latest.current(signal, data => {
      if (!signal.aborted) setResponse({ key: request, data, partial: true });
    }).then(data => {
      if (!signal.aborted) setResponse({ key: request, data });
    }).catch(error => {
      if (!signal.aborted) setResponse({ key: request, error: message(error) });
    });
    return () => controller.abort();
  }, [request]);
  const current = response?.key === request ? response : undefined;
  const refresh = useCallback(() => setRetry(value => value + 1), []);
  return { data: current?.data, error: current?.error, loading: !!request && (!current || !!current.partial), refresh };
}
