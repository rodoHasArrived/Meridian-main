// Mirrors Meridian.Contracts.Api.OptionsModels. Decimal fields arrive as JSON numbers from the
// options endpoints; they are rendered as received and never used for basket or order authority.
import type { ProviderProvenanceSource } from "./provider-provenance";

export type OptionsDecimal = number | string;

export interface OptionObservationComponent {
  sourceTimestamp: string | null; timestampNanoseconds: string | null; timeframe: string | null;
  sourceTimestampText?: string | null; feed?: string | null; receiptTimestamp?: string | null;
  isDelayed?: boolean; isIndicative?: boolean;
}
export interface OptionDeliverableObservation {
  type: string; symbol: string; assetId: string; amount: OptionsDecimal; allocationPercentage: OptionsDecimal;
  settlementType: string; settlementMethod: string; delayedSettlement: boolean;
}
export interface OptionObservationMetadata {
  receiptTimestamp: string; provenance: ProviderProvenanceSource;
  quote: OptionObservationComponent; underlying: OptionObservationComponent;
  trade?: OptionObservationComponent | null; day?: OptionObservationComponent | null;
  dailyClose?: OptionsDecimal | null; previousClose?: OptionsDecimal | null; requestId?: string | null;
  responseStatus?: string | null; openInterestSourceDate?: string | null; contractReceiptTimestamp?: string | null;
  contractNativeId?: string | null; underlyingNativeId?: string | null; deliverables?: OptionDeliverableObservation[] | null;
  isDelayed?: boolean; isIndicative?: boolean;
}
export interface OptionChainObservationMetadata {
  receiptTimestamp: string; provenance: ProviderProvenanceSource; referencePages: number; snapshotPages: number;
  underlying?: OptionObservationComponent | null; underlyingSourceSymbol?: string | null;
  requestedStrikeRange?: number | null;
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
  bidPrice: OptionsDecimal; bidSize: number; askPrice: OptionsDecimal; askSize: number;
  lastPrice: OptionsDecimal | null; midPrice: OptionsDecimal | null; spread: OptionsDecimal; underlyingPrice: OptionsDecimal;
  impliedVolatility: OptionsDecimal | null; delta: OptionsDecimal | null; gamma: OptionsDecimal | null;
  theta: OptionsDecimal | null; vega: OptionsDecimal | null; openInterest: number | null; volume: number | null;
  isInTheMoney: boolean; moneyness: OptionsDecimal; notionalValue: OptionsDecimal | null;
  sequenceNumber: number; source: string; timestamp: string;
  observation?: OptionObservationMetadata | null;
  multiplier?: number | null; currency?: string | null; instrumentType?: string | null;
}
export interface OptionsChainResponse {
  underlyingSymbol: string; underlyingPrice: OptionsDecimal; expiration: string; daysToExpiration: number;
  instrumentType: string; atTheMoneyStrike: OptionsDecimal | null; putCallVolumeRatio: OptionsDecimal | null;
  putCallOpenInterestRatio: OptionsDecimal | null; calls: OptionQuoteDto[]; puts: OptionQuoteDto[];
  totalContracts: number; timestamp: string;
  observation?: OptionChainObservationMetadata | null;
}
