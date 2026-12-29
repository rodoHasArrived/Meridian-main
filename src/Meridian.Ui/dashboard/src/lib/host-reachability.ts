import { isApiError } from "@/lib/api-errors";

const GATEWAY_FAILURES = new Set([502, 503, 504]);

/**
 * True when nothing suggests the Meridian host handled the request: the browser could not connect
 * (`fetch` rejects with a `TypeError`), or a proxy in front of the host answered for it. An
 * authentication or application error is an answer from the host and is not an outage.
 */
export function isHostUnreachable(error: unknown): boolean {
  return error instanceof TypeError || (isApiError(error) && GATEWAY_FAILURES.has(error.status));
}
