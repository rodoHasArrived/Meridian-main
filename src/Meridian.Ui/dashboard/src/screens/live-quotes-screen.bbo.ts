import { VALUE_STATE_LABELS } from "@/lib/format";
import { formatMarketPrice, formatMarketSize, formatPriceSize, quoteSideSize } from "@/lib/quote-publication";
import type { QuotesResponse } from "@/types/market-data";

export { formatMarketPrice, formatMarketSize, formatPriceSize };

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

function sideVenue(quote: LiveBbo, side: "bid" | "ask"): string | null {
  const origin = quote.origin;
  const exchange = side === "bid" ? origin?.bidExchange : origin?.askExchange;
  const code = side === "bid" ? origin?.bidExchangeCode : origin?.askExchangeCode;
  return exchange?.mic ?? code ?? (exchange ? `ID ${exchange.id}` : null);
}

export function quoteVenue(quote: LiveBbo): string | null {
  const origin = quote.origin;
  if (quote.bidPrice <= 0 && quote.askPrice <= 0) return null;
  if (!origin) return quote.venue;
  const bid = quote.bidPrice > 0 ? sideVenue(quote, "bid") : null;
  const ask = quote.askPrice > 0 ? sideVenue(quote, "ask") : null;
  if (!bid && !ask) return quote.venue;
  if (bid === ask) return bid ?? null;
  if (!bid) return `Ask ${ask}`;
  if (!ask) return `Bid ${bid}`;
  return `${bid} / ${ask}`;
}

export function buildBboPanels(symbol: string, quoteRow: QuotesResponse["quote"] | null): LiveQuotesBboPanelViewModel[] {
  if (!quoteRow) {
    return [];
  }

  const origin = quoteRow.origin;
  const unit = origin?.sizeUnit;
  const units = unit === 1 || unit === "RoundLots" ? "round lots"
    : unit === 2 || unit === "Shares" ? "shares"
    : unit === 3 || unit === "BaseAsset" ? symbol.split("/")[0] || "base units"
    : unit === 4 || unit === "Contracts" ? "contracts" : "reported units";
  const sizeLabel = (side: "bid" | "ask") => {
    const size = quoteSideSize(quoteRow, side);
    const venue = sideVenue(quoteRow, side);
    const amount = size === null ? LIVE_QUOTES_EMPTY_VALUE : `${formatMarketSize(size)} ${units}`;
    return venue ? `${amount} · ${venue}` : amount;
  };
  return [
    {
      id: "bid",
      label: "Bid",
      price: quoteRow.bidPrice,
      priceLabel: quoteRow.bidPrice > 0 ? formatMarketPrice(quoteRow.bidPrice, quoteRow.symbol) : "No bid",
      sizeLabel: quoteRow.bidPrice > 0 ? sizeLabel("bid") : LIVE_QUOTES_EMPTY_VALUE,
      seedSide: "Sell",
      seedLabel: `Sell ${symbol} at bid ${formatMarketPrice(quoteRow.bidPrice, quoteRow.symbol)}`,
      tone: "positive"
    },
    {
      id: "ask",
      label: "Ask",
      price: quoteRow.askPrice,
      priceLabel: quoteRow.askPrice > 0 ? formatMarketPrice(quoteRow.askPrice, quoteRow.symbol) : "No ask",
      sizeLabel: quoteRow.askPrice > 0 ? sizeLabel("ask") : LIVE_QUOTES_EMPTY_VALUE,
      seedSide: "Buy",
      seedLabel: `Buy ${symbol} at ask ${formatMarketPrice(quoteRow.askPrice, quoteRow.symbol)}`,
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
    { id: "mid", label: "Mid", value: formatMarketPrice(twoSided ? quoteRow.midPrice : null, quoteRow.symbol) },
    { id: "spread", label: "Spread", value: formatMarketPrice(twoSided ? quoteRow.spread : null, quoteRow.symbol) },
    { id: "sequence", label: "Sequence", value: formatMarketSize(quoteRow.sequenceNumber) },
    { id: "stream", label: "Stream", value: quoteRow.streamId ?? LIVE_QUOTES_EMPTY_VALUE }
  ];
}
