// Mirrors Meridian.Contracts.Api.OptionsModels. Decimal fields arrive as JSON numbers from the
// options endpoints; they are rendered as received and never used for basket or order authority.
export type OptionsDecimal = number | string;

export interface OptionComponentObservation {
  observedAt: string | null;
  /** Source nanoseconds are serialized as a string to preserve every integer digit. */
  unixNanoseconds: string | null;
  timeframe: string | null;
}
export interface OptionObservationProvenance {
  retrievedAt: string; quote: OptionComponentObservation | null; trade: OptionComponentObservation | null;
  underlying: OptionComponentObservation | null; dailyBar: OptionComponentObservation | null;
  dailyClose: OptionsDecimal | null; previousClose: OptionsDecimal | null;
  openInterestSession: string | null; requestId: string | null;
}

export interface OptionsSummaryResponse {
  trackedContracts: number; trackedChains: number; trackedUnderlyings: number;
  contractsWithGreeks: number; contractsWithOpenInterest: number; providerAvailable: boolean;
  timestamp: string; providerId: string | null; providerDisplayName: string | null;
  providerMode: string; isFallbackProvider: boolean; providerStatusMessage: string | null;
}
export interface OptionsTrackedUnderlyingsResponse { underlyings: string[]; count: number; timestamp: string }
export interface OptionsExpirationsResponse { underlyingSymbol: string; expirations: string[]; count: number; timestamp: string }
export interface OptionQuoteDto {
  symbol: string; underlyingSymbol: string; strike: OptionsDecimal; right: string; expiration: string; style: string;
  bidPrice: OptionsDecimal | null; bidSize: number | null; askPrice: OptionsDecimal | null; askSize: number | null;
  lastPrice: OptionsDecimal | null; midPrice: OptionsDecimal | null; spread: OptionsDecimal | null; underlyingPrice: OptionsDecimal;
  impliedVolatility: OptionsDecimal | null; delta: OptionsDecimal | null; gamma: OptionsDecimal | null;
  theta: OptionsDecimal | null; vega: OptionsDecimal | null; openInterest: number | null; volume: number | null;
  isInTheMoney: boolean; moneyness: OptionsDecimal; notionalValue: OptionsDecimal | null;
  sequenceNumber: number; source: string; timestamp: string;
  observation?: OptionObservationProvenance | null;
}
export interface OptionsChainResponse {
  underlyingSymbol: string; underlyingPrice: OptionsDecimal; expiration: string; daysToExpiration: number;
  instrumentType: string; atTheMoneyStrike: OptionsDecimal | null; putCallVolumeRatio: OptionsDecimal | null;
  putCallOpenInterestRatio: OptionsDecimal | null; calls: OptionQuoteDto[]; puts: OptionQuoteDto[];
  totalContracts: number; timestamp: string;
  observation?: OptionObservationProvenance | null;
}
