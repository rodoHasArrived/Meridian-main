import type { ChartEvidence } from "@/components/charts/chart-evidence";
import type { TradeDataResponse } from "@/types";

export function liveQuoteTradeId(trade: TradeDataResponse): string {
  if (trade.arrivalId) return `arrival-${trade.arrivalId}`;
  if (trade.origin?.tradeId) {
    const { feed, tradingDate, exchange, reportingFacilityId, tape, tradeId } = trade.origin;
    return JSON.stringify([trade.streamId, trade.symbol, feed, tradingDate, exchange ? null : trade.venue,
      exchange?.id, reportingFacilityId, tape, tradeId, trade.timestamp]);
  }
  return `${trade.sequenceNumber}-${trade.timestamp}`;
}

export function tradeVenueLabel(trade: TradeDataResponse): string {
  const facility = trade.origin?.reportingFacilityId;
  const venue = trade.venue ?? trade.origin?.exchange?.mic;
  return facility == null ? venue ?? "Unreported" : [venue, `TRF ${facility}`].filter(Boolean).join(" · ");
}

export function tradeQuantityUnit(trade: TradeDataResponse): string {
  const feed = trade.origin?.feed;
  if (feed === "crypto:live" || trade.streamId?.startsWith("ALPACA:Crypto:")) return trade.symbol.split("/")[0] || "base units";
  if (feed === "options:live" || feed === "options:delayed" || trade.streamId?.startsWith("ALPACA:Options:")) return "contracts";
  return "shares";
}

export function liveTradeChartEvidence(trade: TradeDataResponse, price: number, selectTrade?: (id: string) => void, panelId?: string): ChartEvidence {
  const tradeId = liveQuoteTradeId(trade);
  return {
    id: `${trade.symbol}:${tradeId}`,
    label: `${trade.symbol} print ${trade.sequenceNumber}`,
    asOf: trade.timestamp,
    values: [{ series: `${trade.symbol} trade price`, value: price, unit: "Price per unit (currency unreported)", basis: "Price of the individual print received by the live pipeline." }],
    proof: selectTrade && panelId ? { href: `#${panelId}`, label: `Open trade print ${trade.sequenceNumber}`, onOpen: () => selectTrade(tradeId) } : null,
    sourceDetail: `Venue ${tradeVenueLabel(trade)} · stream ${trade.streamId ?? "unreported"}`
  };
}
