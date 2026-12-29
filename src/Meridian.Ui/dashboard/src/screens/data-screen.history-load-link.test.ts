import { describe, expect, it } from "vitest";
import { readHistoryLoadLink } from "./data-screen.history-load-link";

describe("readHistoryLoadLink", () => {
  it("reads the symbols and provider, and keeps unrelated parameters", () => {
    expect(readHistoryLoadLink("?load=history&provider=synthetic&symbols=spy,%20BRK.B&view=all")).toEqual({
      symbols: "SPY, BRK.B",
      provider: "synthetic",
      remainingSearch: "?view=all"
    });
  });

  it("opens an empty form when nothing is suggested", () => {
    expect(readHistoryLoadLink("?load=history")).toEqual({ symbols: "", provider: null, remainingSearch: "" });
  });

  it("drops values that are not symbols or a provider id", () => {
    expect(readHistoryLoadLink("?load=history&provider=%3Cscript%3E&symbols=../etc,SPY,%3Cb%3E")).toMatchObject({
      symbols: "SPY",
      provider: null
    });
  });

  it.each(["", "?symbols=SPY", "?load=other&symbols=SPY"])("ignores %s", (search) => {
    expect(readHistoryLoadLink(search)).toBeNull();
  });
});
