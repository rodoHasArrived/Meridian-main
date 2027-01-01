import { useLayoutEffect, useRef, useState } from "react";
import { useLocation } from "react-router-dom";
import { message } from "./resource";

// Mutations are initiated only by a user gesture. Leaving their scope detaches the response,
// without claiming to cancel work the server may already have committed.
export function useCommand(identity: string) {
  // A success handler may navigate. It belongs only to the entry that initiated it.
  const { key } = useLocation();
  const scope = JSON.stringify([identity, key]);
  const [state, setState] = useState<{ scope: string; pending: boolean; error?: string }>();
  const inFlight = useRef<AbortController | null>(null);
  useLayoutEffect(() => {
    setState(undefined);
    return () => {
      inFlight.current?.abort();
      inFlight.current = null;
    };
  }, [scope]);
  async function run<T>(send: (signal: AbortSignal) => Promise<T>, accept: (result: T) => void) {
    if (inFlight.current) return;
    const controller = new AbortController();
    const { signal } = controller;
    inFlight.current = controller;
    setState({ scope, pending: true });
    try {
      const result = await send(signal);
      if (!signal.aborted && (!window.history.state?.key || window.history.state.key === key)) {
        setState(undefined);
        accept(result);
      }
    } catch (error) {
      if (!signal.aborted) setState({ scope, pending: false, error: message(error) });
    } finally {
      if (inFlight.current === controller) inFlight.current = null;
    }
  }
  return { run, pending: state?.scope === scope && state.pending, error: state?.scope === scope ? state.error : undefined };
}
