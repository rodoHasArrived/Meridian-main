import { afterEach, expect, it, vi } from "vitest";
import { getJson } from "./http-client";

afterEach(() => vi.unstubAllGlobals());

/** A 200 whose body fails after the headers arrived. */
function answerThatBreaks(error: Error) {
  vi.stubGlobal("fetch", vi.fn(async () => new Response(new ReadableStream({
    start(controller) {
      controller.enqueue(new TextEncoder().encode('{"readable":'));
      controller.error(error);
    }
  }), { status: 200 })));
}

it.each([
  ["cancelled", new DOMException("The operation was aborted.", "AbortError")],
  ["cut off by a host that went away", new TypeError("network error")]
])("reports an answer that was %s as a failure, not as empty data", async (_, error) => {
  answerThatBreaks(error);
  await expect(getJson("/api/example")).rejects.toBe(error);
});

it("still reads an empty success body as no data", async () => {
  vi.stubGlobal("fetch", vi.fn(async () => new Response("", { status: 200 })));
  await expect(getJson("/api/example")).resolves.toBeNull();
});
