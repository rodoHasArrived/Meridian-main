import type { SessionInfo } from "@/types";

/** A recheck that has not answered by now counts as unanswered, so figures never outlive a lost session for longer. */
export const SESSION_RECHECK_TIMEOUT_MS = 5_000;

/**
 * One data read was refused while the session itself is still good. The rest of the workspace stays
 * on screen; only this read is shown as denied.
 */
export class ReadRefusedError extends Error {
  constructor(options?: ErrorOptions) {
    super("You are still signed in, but this data needs a different sign-in or role.", options);
    this.name = "ReadRefusedError";
  }
}

/** Someone else is signed in now. A standing session is no reason to keep the previous person's figures. */
export class OperatorChangedError extends Error {
  constructor() {
    super("A different user is now signed in. The previous user's data was cleared.");
    this.name = "OperatorChangedError";
  }
}

/**
 * Rejects unless the caller is still the operator this workspace was opened for. The session names
 * only a desk, role and environment, which two people can share, so it cannot answer this.
 */
export async function confirmSameOperator(
  expectedIdentity: string | null,
  readOperator: (options: { signal: AbortSignal }) => Promise<{ identity: string } | null>,
  signal: AbortSignal
): Promise<void> {
  const operator = await readOperator({ signal });
  if (!expectedIdentity || operator?.identity !== expectedIdentity) throw new OperatorChangedError();
}

/**
 * Asks the host again who is signed in after one data read answered 401. Resolves with the session
 * only when the host confirms it; a refusal, an empty answer, a failed request or silence rejects,
 * and the caller must then clear everything. The request is independent of the read that was
 * refused, so leaving the page cannot cancel it and keep figures from a lost session.
 */
export async function recheckSession(
  readSession: (options: { signal: AbortSignal; allowDevelopmentFallback: false }) => Promise<SessionInfo | null>,
  timeoutMs: number = SESSION_RECHECK_TIMEOUT_MS,
  confirmOperator?: (signal: AbortSignal) => Promise<void>
): Promise<SessionInfo> {
  const controller = new AbortController();
  let timer: ReturnType<typeof setTimeout> | undefined;
  const silence = new Promise<never>((_resolve, reject) => {
    timer = setTimeout(() => {
      controller.abort();
      reject(new Error("Meridian could not confirm that you are still signed in."));
    }, timeoutMs);
  });
  try {
    const [session] = await Promise.race([
      Promise.all([
        readSession({ signal: controller.signal, allowDevelopmentFallback: false }),
        confirmOperator?.(controller.signal)
      ]),
      silence
    ]);
    if (!session) throw new Error("Meridian could not confirm that you are still signed in.");
    return session;
  } finally {
    clearTimeout(timer);
  }
}
