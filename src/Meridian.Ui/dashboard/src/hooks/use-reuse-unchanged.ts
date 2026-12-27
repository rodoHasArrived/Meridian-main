import { useState } from "react";
import { reuseUnchanged } from "@/lib/reuse-unchanged";

/**
 * Keeps the identity of the parts of `value` that did not change since the last render, so memoized
 * children fed from a freshly built view model re-render only when their own part changed.
 */
export function useReuseUnchanged<T>(value: T): T {
  // Held across renders and written during one: the result always equals `value`, so an abandoned
  // render can cost a reuse but never show a wrong value.
  const [held] = useState<{ current: T }>(() => ({ current: value }));
  held.current = reuseUnchanged(held.current, value);
  return held.current;
}
