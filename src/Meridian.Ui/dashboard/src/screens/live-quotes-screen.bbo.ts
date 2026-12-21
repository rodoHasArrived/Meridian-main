import { formatCount as formatCountValue, formatNumber, VALUE_STATE_LABELS } from "@/lib/format";
import type { QuotesResponse } from "@/types/market-data";

export const LIVE_QUOTES_EMPTY_VALUE = VALUE_STATE_LABELS.unavailable;

export interface LiveQuotesMetricRowViewModel {
  id: string;
  label: string;
  value: string;
}

export interface LiveQuotesBboPanelViewModel {
  id: "bid" | "ask";
  label: string;
  price: number;
  priceLabel: string;
  sizeLabel: string;
  seedSide: "Buy" | "Sell";
  seedLabel: string;
  tone: "positive" | "negative";
}

type LiveBbo = NonNullable<QuotesResponse["quote"]>;

export function quoteVenue(quote: LiveBbo): string | null {
  const origin = quote.origin;
  if (quote.bidPrice <= 0 && quote.askPrice <= 0) return null;
  if (!origin) return quote.venue;
  const bid = quote.bidPrice > 0 ? origin.bidExchange?.mic ?? origin.bidExchangeCode : null;
  const ask = quote.askPrice > 0 ? origin.askExchange?.mic ?? origin.askExchangeCode : null;
  if (!bid && !ask) return quote.venue;
  if (bid === ask) return bid ?? null;
  if (!bid) return `Ask ${ask}`;
  if (!ask) return `Bid ${bid}`;
  return `${bid} / ${ask}`;
}

export function formatMarketPrice(value: number | null | undefined, fractionDigits = 4): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return LIVE_QUOTES_EMPTY_VALUE;
  }
  return formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: fractionDigits, fallback: LIVE_QUOTES_EMPTY_VALUE });
}

export function formatMarketSize(value: number | null | undefined): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return LIVE_QUOTES_EMPTY_VALUE;
  }
  return Number.isInteger(value) ? formatCountValue(value)
    : formatNumber(value, { maximumFractionDigits: 6, fallback: LIVE_QUOTES_EMPTY_VALUE });
}

export function formatPriceSize(price: number | null | undefined, size: number | null | undefined): string {
  if (!price || price <= 0) return LIVE_QUOTES_EMPTY_VALUE;
  const priceLabel = formatMarketPrice(price);
  const sizeLabel = formatMarketSize(size);
  if (priceLabel === LIVE_QUOTES_EMPTY_VALUE || sizeLabel === LIVE_QUOTES_EMPTY_VALUE) {
    return LIVE_QUOTES_EMPTY_VALUE;
  }

  return `${priceLabel} x ${sizeLabel}`;
}

export function buildBboPanels(symbol: string, quoteRow: QuotesResponse["quote"] | null): LiveQuotesBboPanelViewModel[] {
  if (!quoteRow) {
    return [];
  }

  const origin = quoteRow.origin;
  const unit = origin?.sizeUnit;
  const units = unit === 1 || unit === "RoundLots" ? "round lots" : unit === 2 || unit === "Shares" ? "shares" : "reported units";
  const sizeLabel = (size: number, venue: string | null | undefined) =>
    `${formatMarketSize(size)} ${units}${venue ? " · " + venue : ""}`;
  return [
    {
      id: "bid",
      label: "Bid",
      price: quoteRow.bidPrice,
      priceLabel: quoteRow.bidPrice > 0 ? formatMarketPrice(quoteRow.bidPrice) : "No bid",
      sizeLabel: quoteRow.bidPrice > 0 ? sizeLabel(quoteRow.bidSize, origin?.bidExchange?.mic ?? origin?.bidExchangeCode) : LIVE_QUOTES_EMPTY_VALUE,
      seedSide: "Sell",
      seedLabel: `Sell ${symbol} at bid ${formatMarketPrice(quoteRow.bidPrice)}`,
      tone: "positive"
    },
    {
      id: "ask",
      label: "Ask",
      price: quoteRow.askPrice,
      priceLabel: quoteRow.askPrice > 0 ? formatMarketPrice(quoteRow.askPrice) : "No ask",
      sizeLabel: quoteRow.askPrice > 0 ? sizeLabel(quoteRow.askSize, origin?.askExchange?.mic ?? origin?.askExchangeCode) : LIVE_QUOTES_EMPTY_VALUE,
      seedSide: "Buy",
      seedLabel: `Buy ${symbol} at ask ${formatMarketPrice(quoteRow.askPrice)}`,
      tone: "negative"
    }
  ];
}

export function buildQuoteMetrics(quoteRow: QuotesResponse["quote"] | null): LiveQuotesMetricRowViewModel[] {
  if (!quoteRow) {
    return [];
  }

  const twoSided = quoteRow.bidPrice > 0 && quoteRow.askPrice > 0;
  return [
    { id: "mid", label: "Mid", value: formatMarketPrice(twoSided ? quoteRow.midPrice : null) },
    { id: "spread", label: "Spread", value: formatMarketPrice(twoSided ? quoteRow.spread : null) },
    { id: "sequence", label: "Sequence", value: formatMarketSize(quoteRow.sequenceNumber) },
    { id: "stream", label: "Stream", value: quoteRow.streamId ?? LIVE_QUOTES_EMPTY_VALUE }
  ];
}
