import type { ChartEvidence } from "@/components/charts/chart-evidence";
import type { TradeDataResponse } from "@/types";

export function tradeSequence(trade: TradeDataResponse): string | null {
  if (Number.isSafeInteger(trade.sequenceNumber)) return String(trade.sequenceNumber);
  // Older servers did not send the exact digits. A corrected trade ID can differ from its sequence.
  return trade.sequenceNumberText ?? null;
}

export function tradePrintLabel(trade: TradeDataResponse): string {
  if (!Number.isSafeInteger(trade.sequenceNumber) && trade.origin?.tradeId) return trade.origin.tradeId;
  return tradeSequence(trade) ?? "unidentified";
}

export function isOffExchangeReport(trade: TradeDataResponse): boolean {
  return trade.isOffExchange ?? trade.origin?.isOffExchange ?? false;
}

export function liveQuoteTradeId(trade: TradeDataResponse): string {
  if (trade.arrivalId) return `arrival-${trade.arrivalId}`;
  // On legacy responses retain distinguishable numbers for selection only. A rounded
  // sequence cannot prove the original digits and must never be displayed as exact.
  const sequenceKey = tradeSequence(trade) ?? `legacy:${trade.sequenceNumber}`;
  if (trade.origin) {
    const { feed, tradingDate, exchange, reportingFacilityId, reportingFacilityCode, nanosecondRemainder, tape, tradeId } = trade.origin;
    // TradeOrigin.UtpPrintScope uses the reported sub-market (including the ADF space)
    // or the finer SIP clock when that sub-market is missing.
    return JSON.stringify([trade.streamId, trade.symbol, feed, tradingDate, exchange ? null : trade.venue,
      exchange?.id, reportingFacilityId, tape, tradeId, tradeId ? null : sequenceKey, trade.timestamp,
      reportingFacilityCode, reportingFacilityCode == null ? nanosecondRemainder ?? 0 : null]);
  }
  return `${sequenceKey}-${trade.timestamp}`;
}

export function tradeVenueLabel(trade: TradeDataResponse): string {
  const facility = trade.origin?.reportingFacilityId;
  const venue = trade.venue ?? trade.origin?.exchange?.mic;
  if (facility == null && venue === "D" && trade.streamId?.toUpperCase() === "ALPACA"
    && isOffExchangeReport(trade)) {
    const code = trade.origin?.reportingFacilityCode;
    return code == null ? "FINRA (D)" : `FINRA (D) · ${code === " " ? "ADF" : code}`;
  }
  return facility == null ? venue ?? "Unreported" : [venue, `TRF ${facility}`].filter(Boolean).join(" · ");
}

/** Join the two source digits to the .NET tick without a millisecond Date conversion. */
export function tradeSourceTime(trade: TradeDataResponse): string {
  const tail = trade.origin?.nanosecondRemainder;
  if (tail == null || !Number.isInteger(tail) || tail < 0 || tail > 99) return trade.timestamp;
  return trade.timestamp.replace(/(T\d{2}:\d{2}:\d{2})(?:\.(\d{1,7}))?(Z|[+-]\d{2}:\d{2})$/,
    (_, time, fraction = "", zone) => `${time}.${fraction.padEnd(7, "0")}${String(tail).padStart(2, "0")}${zone}`);
}

export function tradeQuantityUnit(trade: TradeDataResponse): string {
  const feed = trade.origin?.feed;
  if (feed === "crypto:live" || trade.streamId?.startsWith("ALPACA:Crypto:")) return trade.symbol.split("/")[0] || "base units";
  if (feed === "options:live" || feed === "options:delayed" || trade.streamId?.startsWith("ALPACA:Options:")) return "contracts";
  return "shares";
}

export function liveTradeChartEvidence(trade: TradeDataResponse, price: number, selectTrade?: (id: string) => void, panelId?: string): ChartEvidence {
  const tradeId = liveQuoteTradeId(trade);
  const print = tradePrintLabel(trade);
  const reported = isOffExchangeReport(trade);
  const venue = tradeVenueLabel(trade);
  return {
    id: `${trade.symbol}:${tradeId}`,
    label: `${trade.symbol} print ${print}${reported ? ` · ${venue}` : ""}`,
    asOf: tradeSourceTime(trade),
    values: [{ series: `${trade.symbol} trade price`, value: price, unit: "Price per unit (currency unreported)", basis: "Price of the individual print received by the live pipeline." }],
    proof: selectTrade && panelId ? { href: `#${panelId}`, label: `Open trade print ${print}`, onOpen: () => selectTrade(tradeId) } : null,
    sourceDetail: `${reported ? "Reported by" : "Venue"} ${venue} · stream ${trade.streamId ?? "unreported"}`
  };
}
