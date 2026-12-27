import { describe, expect, it } from "vitest";
import { reuseUnchanged } from "@/lib/reuse-unchanged";

describe("reuseUnchanged", () => {
  it("returns the previous value when nothing changed", () => {
    const previous = { quotes: [{ symbol: "AAPL", bid: 1 }], detail: null };
    expect(reuseUnchanged(previous, structuredClone(previous))).toBe(previous);
  });

  it("keeps unchanged rows and replaces only what changed", () => {
    const previous = { at: 1, rows: [{ id: "a", tags: ["x"] }, { id: "b", tags: ["y"] }] };
    const next = { at: 2, rows: [{ id: "a", tags: ["x"] }, { id: "b", tags: ["z"] }] };
    const result = reuseUnchanged(previous, next);

    expect(result).toEqual(next);
    expect(result.rows).not.toBe(previous.rows);
    expect(result.rows[0]).toBe(previous.rows[0]);
    expect(result.rows[1]).not.toBe(previous.rows[1]);
  });

  it("does not mistake an added, removed, or explicitly undefined member for no change", () => {
    expect(reuseUnchanged([1, 2], [1])).toEqual([1]);
    expect(reuseUnchanged([1], [1, undefined])).toEqual([1, undefined]);
    expect(Object.keys(reuseUnchanged({ a: 1, b: 2 }, { a: 1 }))).toEqual(["a"]);
    expect("b" in reuseUnchanged<object>({ a: 1, c: 1 }, { a: 1, b: undefined })).toBe(true);
    expect(reuseUnchanged({ a: 1 }, null)).toBeNull();
    expect(reuseUnchanged({ 0: 1 }, [1])).toEqual([1]);
  });

  it("compares functions and class instances by identity", () => {
    const first = { onOpen: () => 1 };
    const second = { onOpen: () => 1 };
    expect(reuseUnchanged(first, second).onOpen).toBe(second.onOpen);
    const date = new Date(0);
    expect(reuseUnchanged({ date: new Date(0) }, { date }).date).toBe(date);
  });

  it("leaves both arguments unmodified", () => {
    const previous = Object.freeze({ rows: Object.freeze([Object.freeze({ id: 1 })]) });
    const next = Object.freeze({ rows: Object.freeze([Object.freeze({ id: 1 }), Object.freeze({ id: 2 })]) });
    expect(reuseUnchanged(previous, next)).toEqual(next);
  });
});
