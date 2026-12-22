import { useMemo, useRef } from "react";

/**
 * Keeps one command id per distinct request until its outcome is known. Pressing the same action again
 * after a lost response resends the same id, so the server returns the recorded outcome instead of
 * applying the request twice. Changing any input starts a new command.
 */
export function useCommandIdentity() {
  const pending = useRef<{ key: string; id: string; uncertain: boolean } | null>(null);
  return useMemo(() => {
    const keyOf = (action: string, request: unknown) => JSON.stringify([action, request]);
    return {
      identify(action: string, request: unknown) {
        const key = keyOf(action, request);
        if (pending.current?.key !== key) pending.current = { key, id: crypto.randomUUID(), uncertain: false };
        return pending.current.id;
      },
      /** True when this exact request was sent and may already be recorded. */
      isUncertain: (action: string, request: unknown) => pending.current?.uncertain === true && pending.current.key === keyOf(action, request),
      settle() { pending.current = null; },
      /**
       * Records a failed attempt and returns whether the request may still have been recorded. A refusal
       * settles a first attempt only: after a lost response, a later 401 or 429 says nothing about it.
       */
      fail(refused: boolean): boolean {
        if (!pending.current) return false;
        if (refused && !pending.current.uncertain) {
          pending.current = null;
          return false;
        }
        pending.current.uncertain = true;
        return true;
      }
    };
  }, []);
}
