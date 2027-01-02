import { describe, expect, it, vi } from "vitest";
import type { TradeDataResponse } from "@/types";
import { buildLiveQuotesTradesSection } from "./live-quotes-screen.market";
import { liveQuoteTradeId, tradeSequence, tradeSourceTime, tradeVenueLabel } from "./live-quotes-screen.trade-evidence";

function print(reportingFacilityCode: string | null, nanosecondRemainder = 81): TradeDataResponse {
  return {
    symbol: "PREF", timestamp: "2026-12-07T02:00:00.1234567+00:00", price: 25, size: 100,
    sequenceNumber: 7, aggressor: "Unknown", streamId: "ALPACA", venue: "D", isOffExchange: true,
    origin: {
      feed: "sip", tradingDate: "2026-12-07", tradeId: "9007199254740993", tape: "C",
      exchange: null, reportingFacilityId: null, participantTime: null, reportingFacilityTime: null,
      reportingFacilityCode, nanosecondRemainder, isOffExchange: reportingFacilityCode === null ? null : true
    }
  };
}

function market(tradeHistory: TradeDataResponse[], selectedTradeId: string, selectTrade = vi.fn()) {
  return buildLiveQuotesTradesSection({
    activeSymbol: "PREF", tradeHistory, selectedTradeId, selectTrade, tradeTableLimit: 25,
    error: null, refreshing: false
  });
}

describe("FINRA print evidence in Live Quotes", () => {
  it("keeps the ADF space, a reported facility and an unknown sub-market distinct", () => {
    const prints = [print(" "), print("Q"), print(null)];
    const ids = prints.map(liveQuoteTradeId);
    expect(new Set(ids).size).toBe(3);
    const view = market(prints, ids[1]!);
    expect(view.tradeDisplayRows.map(row => row.expanded)).toEqual([false, true, false]);
    expect(view.tradeDisplayRows[0]!.selectAriaLabel).toContain("FINRA (D) · ADF");
    expect(view.selectedTradeDetail?.subtitle).toContain("FINRA (D) · Q");
    expect(view.tradeDisplayRows[2]!.venueLabel).toBe("FINRA (D)");
    expect(new Set(view.priceChart.sparkline!.observations.slice(0, 3).map(point => point.label)).size).toBe(3);
    expect(view.selectedTradeDetail?.fields).toContainEqual({ label: "Trade ID", value: "9007199254740993" });
    expect(liveQuoteTradeId(print("Q", 82))).toBe(ids[1]);
  });

  it("links each chart point to the correct print even after the tape reorders", () => {
    const first = print(null, 81);
    const second = print(null, 82);
    const selectTrade = vi.fn();
    const id = liveQuoteTradeId(second);
    const view = market([first, second], id, selectTrade);
    expect(view.tradeDisplayRows.map(row => row.expanded)).toEqual([false, true]);
    const points = view.priceChart.sparkline!.observations.slice(0, 2);
    expect(new Set(points.map(point => point.id)).size).toBe(2);
    const time = "2026-12-07T02:00:00.123456782+00:00";
    const point = points.find(p => p.asOf === time)!;
    point.proof!.onOpen!();
    expect(selectTrade).toHaveBeenCalledWith(id);
    const refreshed = market([second, first], id);
    expect(refreshed.tradeDisplayRows.map(row => row.expanded)).toEqual([true, false]);
    expect(refreshed.selectedTradeDetail?.fields).toContainEqual({ label: "Source time", value: time });
    expect(refreshed.tradeDisplayRows[0]!.selectAriaLabel).toContain(time);
  });

  it("does not assign FINRA to an unresolved participant or lose a retained arrival ID", () => {
    const row = print(null);
    expect(tradeVenueLabel({ ...row, streamId: "OTHER", isOffExchange: undefined })).toBe("D");
    expect(liveQuoteTradeId({ ...row, arrivalId: "local" })).toBe("arrival-local");
  });

  it("names the reporter in both the accessible row and chart proof", () => {
    const trade = print(" ");
    const view = market([trade], liveQuoteTradeId(trade));
    expect(view.tradeDisplayRows[0]!.ariaLabel).toContain("reported by FINRA (D) · ADF");
    expect(view.priceChart.sparkline!.observations[0]!.sourceDetail).toContain("Reported by FINRA (D) · ADF");
  });

  it("shows the exact source clock when the two reported digits are zero", () => {
    const trade = print(null, 0);
    expect(tradeSourceTime(trade)).toBe("2026-12-07T02:00:00.123456700+00:00");
    expect(tradeSourceTime({ ...trade, timestamp: "2026-12-07T02:00:00Z" })).toBe("2026-12-07T02:00:00.000000000Z");
    expect(tradeSourceTime({ ...trade, origin: { ...trade.origin!, nanosecondRemainder: null } })).toBe(trade.timestamp);
    expect(tradeSourceTime({ ...print(null, 4), timestamp: "2026-12-07T02:00:00.1Z" })).toBe("2026-12-07T02:00:00.100000004Z");
  });

  it("retains source precision when the provider supplied no trade identifier", () => {
    const row = print(null);
    const origin = { ...row.origin!, tradeId: null };
    const key = liveQuoteTradeId({ ...row, origin });
    expect(liveQuoteTradeId({ ...row, origin: { ...origin, nanosecondRemainder: 82 } })).not.toBe(key);
    expect(liveQuoteTradeId({ ...row, sequenceNumber: 8, origin })).not.toBe(key);
  });

  it("keeps distinguishable legacy sequences selectable without displaying an unsafe number", () => {
    const row = print(null);
    for (const origin of [null, { ...row.origin!, tradeId: null }]) {
      const rows = ["9007199254740992", "9007199254740994"]
        .map(raw => ({ ...row, origin, sequenceNumber: Number(raw) }));
      expect(rows.map(tradeSequence)).toEqual([null, null]);
      const view = market(rows, liveQuoteTradeId(rows[1]!));
      expect(view.tradeDisplayRows.map(item => item.expanded)).toEqual([false, true]);
      expect(view.selectedTradeDetail?.fields).toContainEqual({ label: "Sequence", value: "Not available" });
      expect(view.selectedTradeDetail?.title).not.toContain("9007199254740994");
    }
  });

  it("keeps an exact sequence separate from a corrected identifier across every view", () => {
    const sequenceNumberText = "9007199254740993";
    const row = print("Q");
    const trade = { ...row, sequenceNumber: Number(sequenceNumberText), sequenceNumberText,
      origin: { ...row.origin!, tradeId: "9007199254740995", amendmentId: "correction" } };
    const view = market([trade], liveQuoteTradeId(trade));
    expect(view.selectedTradeDetail?.fields).toContainEqual({ label: "Sequence", value: sequenceNumberText });
    expect(view.selectedTradeDetail?.title).toContain(trade.origin.tradeId);
    expect(view.tradeDisplayRows[0]!.selectAriaLabel).toContain(trade.origin.tradeId);
    expect(view.priceChart.sparkline!.observations[0]!.proof?.label).toContain(trade.origin.tradeId);
    expect(JSON.stringify([view.selectedTradeDetail, view.tradeDisplayRows, view.priceChart])).not.toContain("9007199254740992");
    const legacyTrade = { ...trade, sequenceNumberText: undefined };
    expect(tradeSequence(legacyTrade)).toBeNull();
    const legacy = market([legacyTrade], liveQuoteTradeId(trade));
    expect(legacy.selectedTradeDetail?.fields).toContainEqual({ label: "Sequence", value: "Not available" });
    const unnumbered = { ...trade, origin: null };
    expect(liveQuoteTradeId(unnumbered)).not.toBe(liveQuoteTradeId({ ...unnumbered, sequenceNumberText: "9007199254740992" }));
  });
});
