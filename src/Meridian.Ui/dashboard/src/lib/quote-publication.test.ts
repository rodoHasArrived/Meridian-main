import { describe, expect, it } from "vitest";
import type { QuotesSnapshotItem } from "@/types/market-data";
import { isNewerPublication, isOlderSnapshot, quoteFeedLabel, retainLatestQuote } from "./quote-publication";

const quote: QuotesSnapshotItem = {
  symbol: "PREF", streamId: "POLYGON", sequenceNumber: 900, isProviderSequence: true,
  timestamp: "2026-12-07T14:30:04.001Z", bidPrice: 24.80, bidSize: 300, askPrice: 25.20, askSize: 100,
  midPrice: 25, spread: 0.40, lastTradeTimestamp: null, lastPrice: null, lastSize: null, session: null, venue: null,
  origin: { feed: "stocks:live", sizeUnit: "Shares", bidExchange: null, askExchange: null,
    participantTime: null, indicators: null, condition: null, tape: 1 }
};

describe("quote receipt ordering", () => {
  it("does not relabel a delayed print with the current book's live feed", () => {
    const prior = { ...quote, lastPrice: 25, lastSize: 10, lastTradeTimestamp: quote.timestamp };
    const delayed = {
      ...prior, origin: { ...quote.origin!, feed: "stocks:delayed" },
      timestamp: "2026-12-07T14:15:04.001Z", lastPrice: 28
    };
    expect(retainLatestQuote(delayed, prior)).toMatchObject({
      origin: { feed: "stocks:live" }, lastPrice: null, lastSize: null, lastTradeTimestamp: null, session: null
    });
  });

  it("keeps a withdrawal when a delayed response brings a newer print and an older BBO", () => {
    const empty = { ...quote, timestamp: "2026-12-07T14:30:04.002Z", sequenceNumber: 901,
      bidPrice: 0, bidSize: 0, askPrice: 0, askSize: 0, midPrice: null, spread: null };
    const print = { ...quote, lastTradeTimestamp: "2026-12-07T14:30:05.000Z", lastPrice: 25, lastSize: 0.5 };
    expect(retainLatestQuote(print, empty)).toMatchObject({ bidPrice: 0, askPrice: 0, lastPrice: 25, lastSize: 0.5 });
    expect(retainLatestQuote(quote, empty)).toEqual(empty);
    expect(retainLatestQuote({ ...quote, timestamp: "2026-12-07T14:30:04.003Z" }, empty)).toMatchObject({ askPrice: 25.20 });
  });

  it("orders snapshots to 100 ns while keeping execution time independent of publication time", () => {
    const current = "2026-12-07T14:30:04.0020002+00:00";
    expect(isOlderSnapshot("2026-12-07T09:30:04.0020001-05:00", current)).toBe(true);
    expect(isOlderSnapshot("2026-12-07T14:30:04.0020003Z", current)).toBe(false);
    expect(isOlderSnapshot("invalid", current)).toBe(true);
    const newerBook = { ...quote, timestamp: current, lastPrice: 25, lastTradeTimestamp: quote.timestamp, lastSize: 1000 };
    expect(retainLatestQuote(quote, newerBook)).toMatchObject({ timestamp: current, lastPrice: null, lastSize: null });
    const correction = { ...quote, lastPrice: 24.75, lastSize: 800, lastTradeTimestamp: quote.timestamp };
    expect(retainLatestQuote(correction, newerBook)).toMatchObject({ timestamp: current, lastPrice: 24.75, lastSize: 800 });
    const fallback = { ...correction, lastTradeTimestamp: "2026-12-07T14:30:00Z" };
    expect(retainLatestQuote(fallback, newerBook).lastTradeTimestamp).toBe(fallback.lastTradeTimestamp);
  });

  it("keeps a genuine reopening later in the same .NET tick and rejects a repeated withdrawal", () => {
    const withdrawn = {
      ...quote, isProviderSequence: false, askPrice: 0, askSize: 0, midPrice: null, spread: null,
      origin: { ...quote.origin!, feed: "iex", nanosecondRemainder: 30 }
    };
    const open = { ...quote, isProviderSequence: false, origin: { ...withdrawn.origin, nanosecondRemainder: 90 } };
    expect(isNewerPublication(open, withdrawn)).toBe(true);
    expect(isNewerPublication(withdrawn, open)).toBe(false);
    expect(retainLatestQuote(withdrawn, open).askPrice).toBe(open.askPrice);
    expect(retainLatestQuote(open, withdrawn).askPrice).toBe(open.askPrice);
  });

  it("only uses sequences from the same feed to reopen a side at the same instant", () => {
    const bidOnly = { ...quote, askPrice: 0, askSize: 0, midPrice: null, spread: null, sequenceNumber: 1 };
    const delayed = { ...quote, origin: { ...quote.origin!, feed: "stocks:delayed" } };
    expect(isNewerPublication(delayed, bidOnly)).toBe(false);
    expect(isNewerPublication(quote, bidOnly)).toBe(true);
    expect(isNewerPublication({ ...quote, isProviderSequence: false }, bidOnly)).toBe(false);
    expect(isNewerPublication(quote, { ...bidOnly, isProviderSequence: undefined })).toBe(false);
    expect(isNewerPublication(quote, { ...bidOnly, isProviderSequence: null })).toBe(false);
    expect(isNewerPublication({ ...quote, isProviderSequence: null }, bidOnly)).toBe(false);
    expect(isNewerPublication({ ...quote, sequenceNumber: 2 ** 53 }, bidOnly)).toBe(false);
    expect(quoteFeedLabel(delayed, "Unknown")).toBe("POLYGON · stocks:delayed");
  });
});
