import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  OptionsChainResponse, OptionsExpirationsResponse, OptionsSummaryResponse, OptionsTrackedUnderlyingsResponse
} from "@/types/options-chain.types";

// Provider-backed market data: never substitute development fixtures for an unavailable provider.
const authoritative = (options: ApiRequestOptions) => ({ ...options, allowDevelopmentFallback: false });
const underlying = (route: string, symbol: string) => route.replace("{underlyingSymbol}", encodeURIComponent(symbol));

export function getOptionsSummary(options: ApiRequestOptions = {}) {
  return apiGetJson<OptionsSummaryResponse>(UI_API_ROUTES.OptionsSummary, authoritative(options));
}
export function getTrackedOptionUnderlyings(options: ApiRequestOptions = {}) {
  return apiGetJson<OptionsTrackedUnderlyingsResponse>(UI_API_ROUTES.OptionsTrackedUnderlyings, authoritative(options));
}
export function getOptionExpirations(symbol: string, options: ApiRequestOptions = {}) {
  return apiGetJson<OptionsExpirationsResponse>(underlying(UI_API_ROUTES.OptionsExpirations, symbol), authoritative(options));
}
/** Served from the chain cache when present; otherwise the service fetches one provider snapshot. */
export function getOptionChain(symbol: string, expiration: string, strikeRange: number, options: ApiRequestOptions = {}) {
  const query = new URLSearchParams({ expiration, strikeRange: String(strikeRange) });
  return apiGetJson<OptionsChainResponse>(`${underlying(UI_API_ROUTES.OptionsChains, symbol)}?${query}`, authoritative(options));
}
/** Always asks the provider for a new snapshot, replacing the cached chain. */
export function refreshOptionChain(symbol: string, expiration: string, strikeRange: number, options: ApiRequestOptions = {}) {
  return apiPostJson<OptionsChainResponse>(UI_API_ROUTES.OptionsRefresh,
    { underlyingSymbol: symbol, expiration, strikeRange }, authoritative(options));
}
