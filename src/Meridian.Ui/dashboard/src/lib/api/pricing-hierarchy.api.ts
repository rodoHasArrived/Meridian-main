import { apiGetJson, apiPostJson, apiPutJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export interface PricingSourceEntry {
  priority: number;
  sourceId: string;
  sourceDisplayName: string;
  maxDaysStale: number;
}
export interface PricingSourceHierarchy {
  securityId: string;
  accountId: string | null;
  entries: PricingSourceEntry[];
  asOf: string;
  updatedBy: string;
}
/** The authenticated server supplies UpdatedBy. */
export type PricingHierarchyWrite = Omit<PricingSourceHierarchy, "updatedBy">;

function endpoint(securityId: string) {
  return UI_API_ROUTES.SecurityMasterPricingHierarchy.replace("{securityId:guid}", encodeURIComponent(securityId));
}

export async function getPricingHierarchy(securityId: string, accountId: string | null, options: ApiRequestOptions = {}): Promise<PricingSourceHierarchy> {
  const query = new URLSearchParams();
  if (accountId) query.set("accountId", accountId);
  const result = await apiGetJson<PricingSourceHierarchy>(`${endpoint(securityId)}${query.size ? `?${query}` : ""}`, { ...options, allowDevelopmentFallback: false });
  if (result.securityId.toLowerCase() !== securityId.toLowerCase() || (result.accountId || null) !== accountId) {
    throw new Error("The returned pricing hierarchy belongs to another security or account.");
  }
  return result;
}

export function savePricingHierarchy(request: PricingHierarchyWrite, options: ApiRequestOptions = {}): Promise<void> {
  return apiPutJson<void>(endpoint(request.securityId), request, { ...options, allowDevelopmentFallback: false });
}

/** Quote basis of a source observation. Unspecified legacy observations cannot drive a selection. */
export type SourcePriceUnit = "CurrencyPerUnit" | "PercentOfPar" | "Unspecified";
/** Provider-declared quotation facts. Convention must be Per100Face exactly when the unit is PercentOfPar. */
export interface SourcePriceQuotation {
  basis: "Clean" | "Dirty";
  convention: "Per100Face" | "CurrencyPerUnit";
  status: "Bid" | "Ask" | "Mid" | "Evaluated" | "Trade";
  settlementDate: string;
  settlementBasis: string;
}
/** Exact decimals travel as text in both directions. */
export interface SourcePriceObservation {
  sourceId: string;
  price: string;
  priceAsOf: string;
  pctDiffFromGoldenCopy: string | null;
  unit: SourcePriceUnit;
  quotation?: SourcePriceQuotation;
  /** Currency the source states for the price; GBX is pence. Absent when the source did not say. */
  quoteCurrency?: string;
}
export interface PriceSelection {
  securityId: string;
  goldenCopyPrice: string;
  priceKind: string;
  selectedSource: string;
  priceAsOf: string;
  isStaleFallback: boolean;
  daysStale: number | null;
  comparisonPrices: SourcePriceObservation[];
  unit: SourcePriceUnit;
  evaluatedAsOf: string | null;
  hierarchyAsOf: string | null;
  knowledgeAsOf: string | null;
  selectionReceiptId: string | null;
  hierarchySnapshot: PricingSourceHierarchy | null;
  quotation?: SourcePriceQuotation;
  /** Currency the source states for the price; GBX is pence. Absent when the source did not say. */
  quoteCurrency?: string;
}
/** The authenticated server supplies RecordedBy. */
export interface RecordSourcePriceRequest {
  securityId: string;
  sourceId: string;
  price: string;
  priceAsOf: string;
  unit: Exclude<SourcePriceUnit, "Unspecified">;
  quotation?: SourcePriceQuotation;
  /** Currency the source states for the price; GBX is pence. Absent when the source did not say. */
  quoteCurrency?: string;
}

function route(template: string, securityId: string) {
  return template.replace("{securityId:guid}", encodeURIComponent(securityId));
}

function requireSecurity(selection: PriceSelection, securityId: string): PriceSelection {
  if (selection.securityId.toLowerCase() !== securityId.toLowerCase()) {
    throw new Error("The returned price selection belongs to another security.");
  }
  return selection;
}

/** Retains one dated source observation; a retained observation is never replaced. */
export function recordSourcePrice(request: RecordSourcePriceRequest, options: ApiRequestOptions = {}): Promise<void> {
  return apiPostJson<void>(route(UI_API_ROUTES.SecurityMasterRecordRawPrice, request.securityId), request, { ...options, allowDevelopmentFallback: false });
}

/** Latest retained observation per source for the security, across every account's hierarchy. */
export function getLatestSourcePrices(securityId: string, options: ApiRequestOptions = {}): Promise<SourcePriceObservation[]> {
  return apiGetJson<SourcePriceObservation[]>(route(UI_API_ROUTES.SecurityMasterPriceComparison, securityId), { ...options, allowDevelopmentFallback: false });
}

/** Evaluates the account hierarchy at explicit UTC cutoffs. The server retains a replayable receipt for each evaluation. */
export async function evaluatePriceSelection(
  securityId: string, accountId: string, cutoffs: { asOf: string; knownAt: string | null }, options: ApiRequestOptions = {}
): Promise<PriceSelection> {
  const query = new URLSearchParams({ accountId, asOf: cutoffs.asOf });
  if (cutoffs.knownAt) query.set("knownAt", cutoffs.knownAt);
  const result = await apiGetJson<PriceSelection>(`${route(UI_API_ROUTES.SecurityMasterPriceGoldenCopy, securityId)}?${query}`, { ...options, allowDevelopmentFallback: false });
  return requireSecurity(result, securityId);
}

/** Replays an exact retained selection in the same security and account scope without evaluating again. */
export async function replayPriceSelection(securityId: string, accountId: string, receiptId: string, options: ApiRequestOptions = {}): Promise<PriceSelection> {
  const query = new URLSearchParams({ accountId, receiptId });
  const result = await apiGetJson<PriceSelection>(`${route(UI_API_ROUTES.SecurityMasterPriceGoldenCopy, securityId)}?${query}`, { ...options, allowDevelopmentFallback: false });
  return requireSecurity(result, securityId);
}
