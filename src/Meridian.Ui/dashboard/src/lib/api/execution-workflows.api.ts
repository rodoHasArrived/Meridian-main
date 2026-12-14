import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import type { OrderSubmitRequest } from "@/types";

export type SessionIntent = "RegularOnly" | "QueueNextSession" | "ExtendedHours";
export interface ServerOrderPreview {
  fingerprint: string; evaluatedAt: string; expiresAt: string; canSubmit: boolean; requiresApproval: boolean;
  estimatedNotional?: number | null; estimatedFees?: number | null;
  reference?: { price: number; observedAt: string; source: string } | null;
  checks: Array<{ code: string; status: string; message: string }>;
}
export interface JournalEvent {
  eventId: string; kind: string; recordedAt: string; detail?: string;
  report?: { gatewayOrderId?: string; replacesOrderId?: string; filledQuantity: number; fillPrice?: number; commission?: number; fees?: number; timestamp: string };
  activityFill?: { fillId: string; quantity: number; price: number; commission?: number; filledAt: string };
}
export interface JournalOrder {
  attemptId?: string;
  orderId: string; scope: string; accountId: string; symbol: string; side: string; status: string;
  quantity: number; filledQuantity: number; strategyId?: string; runId?: string; tag?: string;
  createdAt: string; updatedAt: string; events: JournalEvent[];
  /** The reason the operator gave when submitting; null when none was given. */
  rationale?: string | null;
}
export interface JournalSummary {
  orders: number; fills: number; realizedPnl?: number | null; commissions?: number | null;
  fees?: number | null; slippage?: number | null; coverage: string; method: string; netRealizedPnl?: number | null;
  explicitSlippageCost?: number | null;
  netFillCashFlow?: number | null;
  cashReconciliation?: {
    openingBasis: number; closingBasis: number;
    openingDeferredCharges: number; closingDeferredCharges: number; residual: number;
  } | null;
  attributions?: Array<{ strategyId?: string; runId?: string; tag?: string; grossRealizedPnl: number; netRealizedPnl?: number | null }>;
}
/** Why an order's fills could or could not be measured against its dispatch quote. */
export type JournalExecutionQualityCoverage = "measured" | "unfilled" | "no-reference" | "stale-reference" | "fills-incomplete" | "unsupported-instrument";
/** All fields share one population with measured prices and fully reported charges. */
export interface JournalExecutionCost {
  coveredOrders: number; referenceValue: number; priceShortfall: number;
  commissions: number; fees: number; slippageCost: number;
  totalCost: number; totalCostBasisPoints: number;
  budgetAmount?: number | null; excessCost?: number | null;
}
export interface JournalExecutionQualityOrder {
  orderId: string; attemptId?: string | null; symbol: string; side: string; status: string;
  strategyId?: string | null; runId?: string | null; tag?: string | null;
  quantity: number; filledQuantity: number; unfilledQuantity: number; averageFillPrice?: number | null;
  referencePrice?: number | null; referenceObservedAt?: string | null; referenceSource?: string | null; referenceAgeSeconds?: number | null;
  /** Positive when the fills were worse than the dispatch quote; null unless coverage is "measured". */
  priceShortfall?: number | null; priceShortfallBasisPoints?: number | null;
  commissions?: number | null; fees?: number | null;
  secondsToFirstFill?: number | null; secondsToLastFill?: number | null; updatedAt: string;
  coverage: JournalExecutionQualityCoverage | string;
  slippageCost?: number | null; netFillCashFlow?: number | null;
  costCoverage?: string; cost?: JournalExecutionCost | null;
}
/** Price figures cover measured orders. Cost can cover fewer orders. */
export interface JournalExecutionQualityGroup {
  cost?: JournalExecutionCost | null;
  key?: string | null; filledOrders: number; measuredOrders: number; referenceValue: number;
  priceShortfall?: number | null; priceShortfallBasisPoints?: number | null; commissions?: number | null; fees?: number | null;
}
export interface JournalExecutionQuality {
  accountId?: string; runId?: string | null; budgetBasisPoints?: number | null;
  orders: JournalExecutionQualityOrder[]; total: JournalExecutionQualityGroup;
  byStrategy: JournalExecutionQualityGroup[]; bySymbol: JournalExecutionQualityGroup[]; method: string;
}
export interface ExecutionNotification {
  id: string; accountId: string; scope: string; severity: "critical" | "warning" | "info" | "success";
  title: string; detail: string; timestamp: string; orderId?: string | null;
}
export interface ExecutionAlertSettings {
  accountId: string; dailyLossLimitUsd?: number | null; staleOrderMinutes: number;
  webhookEnabled: boolean; webhookUrl?: string | null; version: number;
}

export function previewExecutionOrder(request: OrderSubmitRequest, signal?: AbortSignal): Promise<ServerOrderPreview> {
  return apiPostJson<ServerOrderPreview>("/api/execution/orders/preview", {
    ...request, type: request.type === "Stop" ? "StopMarket" : request.type,
    ...(request.type === "Stop" ? { stopPrice: request.limitPrice, limitPrice: null } : {})
  }, { signal, allowDevelopmentFallback: false });
}
export function getJournal(accountId: string, filters: { symbol?: string; strategy?: string; tag?: string; from?: string; to?: string; status?: string } = {}, options: ApiRequestOptions = {}) {
  const query = new URLSearchParams({ accountId });
  Object.entries(filters).forEach(([key, value]) => { if (value) query.set(key, value); });
  return apiGetJson<JournalOrder[]>(`/api/execution/journal/orders?${query}`, { ...options, allowDevelopmentFallback: false });
}
export function getJournalOrder(accountId: string, orderId: string, options: ApiRequestOptions = {}, attemptId?: string) {
  const query = new URLSearchParams({ accountId });
  if (attemptId) query.set("attemptId", attemptId);
  return apiGetJson<JournalOrder>(`/api/execution/journal/orders/${encodeURIComponent(orderId)}?${query}`, { ...options, allowDevelopmentFallback: false });
}
export function getJournalSummary(accountId: string, options: ApiRequestOptions = {}, window: { from?: string; to?: string } = {}) {
  const query = new URLSearchParams({ accountId });
  Object.entries(window).forEach(([key, value]) => { if (value) query.set(key, value); });
  return apiGetJson<JournalSummary>(`/api/execution/journal/summary?${query}`, { ...options, allowDevelopmentFallback: false });
}
export function getJournalExecutionQuality(accountId: string, options: ApiRequestOptions = {}, window: {
  from?: string; to?: string; runId?: string;
  /** Pass decimal input verbatim so the server receives the declared precision, including a zero budget. */
  budgetBasisPoints?: string;
} = {}) {
  const query = new URLSearchParams({ accountId });
  Object.entries(window).forEach(([key, value]) => { if (value) query.set(key, value); });
  return apiGetJson<JournalExecutionQuality>(`/api/execution/journal/execution-quality?${query}`, { ...options, allowDevelopmentFallback: false });
}
export function getExecutionNotifications(accountId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<ExecutionNotification[]>(`/api/execution/notifications?accountId=${encodeURIComponent(accountId)}`, { ...options, allowDevelopmentFallback: false });
}
export function getExecutionAlertSettings(accountId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<ExecutionAlertSettings>(`/api/execution/alert-settings?accountId=${encodeURIComponent(accountId)}`, { ...options, allowDevelopmentFallback: false });
}
export function saveExecutionAlertSettings(settings: ExecutionAlertSettings) {
  return apiPostJson<void>("/api/execution/alert-settings", settings, { allowDevelopmentFallback: false });
}

/**
 * What the routed gateway declares it accepts. A null flag means the gateway declared nothing
 * about that term; it is neither "accepts" nor "does not accept".
 */
export interface ExecutionOrderTerms {
  gatewayId: string; brokerName: string; mode: string;
  basis: "BrokerageAdapterDeclaration" | "GatewayDeclaration" | string;
  /** Terms order admission refuses on; empty when none is enforced. Short sales are never among them. */
  termsEnforcedAtAdmission: string[];
  orderTypes: string[]; timeInForce: string[];
  supportsOrderModification: boolean;
  supportsExtendedHours: boolean | null; supportsFractionalShares: boolean | null; supportsShortSelling: boolean | null;
  assetClasses: string[]; markets: string[];
}
export function getExecutionOrderTerms(options: ApiRequestOptions = {}) {
  return apiGetJson<ExecutionOrderTerms>("/api/execution/order-terms", { ...options, allowDevelopmentFallback: false });
}
