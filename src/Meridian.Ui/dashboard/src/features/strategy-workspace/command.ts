import { useLayoutEffect, useRef, useState } from "react";
import { useLocation } from "react-router-dom";
import { message } from "./resource";
import { useWorkspaceNavigation } from "./shell";

// Mutations are initiated only by a user gesture. Leaving their scope detaches the response,
// without claiming to cancel work the server may already have committed.
export function useCommand(identity: string) {
  const { key, pathname } = useLocation();
  const { params } = useWorkspaceNavigation();
  const search = params.toString();
  const scope = JSON.stringify([identity, pathname, search]);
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
    // BrowserRouter can still expose the prior key on a quick return to the same
    // form. Check the displayed selectors before sending and bind the response to
    // the entry at the gesture, even if React commits that key a render later.
    const entry = window.history.state?.key;
    if (entry && entry !== key && (!window.location.pathname.endsWith(pathname) ||
      new URLSearchParams(window.location.search).toString() !== search)) return;
    const controller = new AbortController();
    const { signal } = controller;
    inFlight.current = controller;
    setState({ scope, pending: true });
    try {
      const result = await send(signal);
      if (signal.aborted) return;
      setState(undefined);
      if (window.history.state?.key === entry) accept(result);
    } catch (error) {
      if (!signal.aborted) setState(window.history.state?.key === entry
        ? { scope, pending: false, error: message(error) } : undefined);
    } finally {
      if (inFlight.current === controller) inFlight.current = null;
    }
  }
  return { run, pending: state?.scope === scope && state.pending, error: state?.scope === scope ? state.error : undefined };
}
