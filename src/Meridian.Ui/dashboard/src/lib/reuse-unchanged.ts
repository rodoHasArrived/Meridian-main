function isPlainObject(value: unknown): value is Record<string, unknown> {
  if (value === null || typeof value !== "object") {
    return false;
  }
  const prototype: unknown = Object.getPrototypeOf(value);
  return prototype === Object.prototype || prototype === null;
}

/**
 * Returns `next`, with every part that equals the same part of `previous` replaced by the previous
 * reference. A repeated snapshot then keeps the identity of the rows and panels that did not change,
 * so memoized components skip them. Only plain objects and arrays are compared by content; anything
 * else, functions included, is compared by identity. Neither argument is modified.
 */
export function reuseUnchanged<T>(previous: unknown, next: T): T;
export function reuseUnchanged(previous: unknown, next: unknown): unknown {
  if (Object.is(previous, next)) {
    return previous;
  }

  if (Array.isArray(previous) && Array.isArray(next)) {
    let unchanged = previous.length === next.length;
    const merged = next.map((item, index) => {
      const kept = index < previous.length ? reuseUnchanged(previous[index], item) : item;
      unchanged &&= index < previous.length && Object.is(kept, previous[index]);
      return kept;
    });
    return unchanged ? previous : merged;
  }

  if (isPlainObject(previous) && isPlainObject(next)) {
    const keys = Object.keys(next);
    let unchanged = keys.length === Object.keys(previous).length;
    const merged: Record<string, unknown> = {};
    for (const key of keys) {
      const known = Object.hasOwn(previous, key);
      merged[key] = known ? reuseUnchanged(previous[key], next[key]) : next[key];
      unchanged &&= known && Object.is(merged[key], previous[key]);
    }
    return unchanged ? previous : merged;
  }

  return next;
}
