import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import type { OrderCommandOrigin, OrderSubmitRequest } from "@/types";
import type { OrderTimeline } from "@/types/order-timeline";
import { equalExactDecimals } from "@/lib/exact-financial-value";
import { isPositiveOrderDecimal, orderRequestBody } from "@/lib/order-request";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export type SessionIntent = "RegularOnly" | "QueueNextSession" | "ExtendedHours";
export interface OrderImpact {
  fundAccountId: string | null;
  symbol: string;
  securityId?: string | null;
  side: OrderSubmitRequest["side"];
  orderType: OrderSubmitRequest["type"];
  executionMode: string;
  quantity: string;
  currentQuantity?: string | null;
  projectedQuantity?: string | null;
  price?: string | null;
  priceBasis?: string | null;
  observedAt?: string | null;
  currency?: string | null;
  unit?: string | null;
  contractMultiplier?: string | null;
  estimatedNotional?: string | null;
  unavailableReason?: string | null;
  revision: string;
}
export interface ServerOrderPreview {
  impact?: OrderImpact | null;
  fingerprint: string; evaluatedAt: string; expiresAt: string; canSubmit: boolean; requiresApproval: boolean;
  estimatedNotional?: number | null; estimatedFees?: number | null;
  reference?: { price: number; observedAt: string; source: string } | null;
  checks: Array<{ code: string; status: string; message: string }>;
}
export interface JournalEvent {
  eventId: string; kind: string; recordedAt: string; detail?: string;
  state?: { origin?: OrderCommandOrigin | null } | null;
  report?: { gatewayOrderId?: string; replacesOrderId?: string; rejectReason?: string | null; filledQuantity: number; fillPrice?: number; commission?: number; fees?: number; timestamp: string };
  activityFill?: { fillId: string; quantity: number; price: number; commission?: number; filledAt: string };
}
export interface JournalOrder {
  attemptId?: string;
  orderId: string; scope: string; accountId: string; symbol: string; side: string; status: string;
  quantity: number; filledQuantity: number; strategyId?: string; runId?: string; tag?: string;
  createdAt: string; updatedAt: string; events: JournalEvent[];
  /** The reason the operator gave when submitting; null when none was given. */
  rationale?: string | null;
  strategyDecision?: JournalStrategyDecision | null;
}
/** One call of a strategy. Orders with the same decisionId were placed in the same call. */
export interface JournalStrategyDecision {
  decisionId: string; runId: string; activationId: string; sequence: number; trigger: string; triggeredAt: string;
  triggerSymbol?: string | null;
  data?: { source?: string | null; sequence?: number | null; contentSha256: string; agreement?: JournalDecisionAgreement | null } | null;
}
/** The provider comparison known when the order was placed. Absent on orders retained before it was recorded. */
export interface JournalDecisionAgreement {
  status: "disputed" | "within-tolerance" | "not-compared"; comparedAt?: string | null;
  dispute?: {
    field: string; sourceValue: string; otherProvider: string; otherValue: string;
    differencePercent?: number | null; tolerancePercent?: number | null;
  } | null;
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
/** Why an order's fills could or could not also be measured from the price its strategy run was acting on. */
export type JournalDecisionCoverage = "measured" | "no-decision-price" | "decision-after-dispatch" | "dispatch-unmeasured";
/** Filled quantity measured from the decision price. decisionShortfall = decisionToDispatchCost + the order's priceShortfall. */
export interface JournalDecisionShortfall {
  price: number; observedAt: string; source: string; secondsToDispatch: number; decisionValue: number;
  decisionToDispatchCost: number; decisionToDispatchBasisPoints: number;
  decisionShortfall: number; decisionShortfallBasisPoints: number;
}
/** Covers only measured orders that retain a usable decision price, so dispatchToFillCost can be less than the group's priceShortfall. */
export interface JournalDecisionShortfallGroup {
  measuredOrders: number; decisionValue: number; decisionToDispatchCost: number; dispatchToFillCost: number;
  decisionShortfall: number; decisionShortfallBasisPoints: number;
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
  /** Null for an order with no retained fill. */
  decisionCoverage?: JournalDecisionCoverage | string | null; decision?: JournalDecisionShortfall | null;
}
/** Price figures cover measured orders. Cost can cover fewer orders. */
export interface JournalExecutionQualityGroup {
  cost?: JournalExecutionCost | null;
  decision?: JournalDecisionShortfallGroup | null;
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

/** Different decimal scales may still describe the same quantity. Never compare rounded numbers. */
export function isOrderImpactForDraft(impact: OrderImpact, request: OrderSubmitRequest): boolean {
  return typeof impact?.revision === "string" && /^[!-~]+$/.test(impact.revision)
    && (impact.fundAccountId == null || typeof impact.fundAccountId === "string")
    && (impact.securityId == null || typeof impact.securityId === "string")
    && typeof impact.executionMode === "string" && !!impact.executionMode.trim()
    && typeof impact.symbol === "string"
    && (impact.fundAccountId?.toLowerCase() ?? null) === (request.fundAccountId?.toLowerCase() ?? null)
    && (!request.securityId || impact.securityId?.toLowerCase() === request.securityId.toLowerCase())
    && impact.symbol?.trim().toUpperCase() === request.symbol.trim().toUpperCase()
    && impact.side === request.side && impact.orderType === request.type
    && typeof impact.quantity === "string" && isPositiveOrderDecimal(impact.quantity)
    && equalExactDecimals(impact.quantity, request.quantity);
}

export async function previewExecutionOrder(request: OrderSubmitRequest, signal?: AbortSignal): Promise<ServerOrderPreview> {
  const result = await apiPostJson<ServerOrderPreview>("/api/execution/orders/preview", orderRequestBody(request), { signal });
  if (typeof result?.canSubmit !== "boolean" || !Array.isArray(result.checks) || typeof result.requiresApproval !== "boolean"
    || (result.canSubmit && result.checks.length === 0)
    || result.checks.some(check => typeof check?.status !== "string" || typeof check.message !== "string"
      || (result.canSubmit && !["passed", "warning", "approval"].includes(check.status.toLowerCase())))
    || typeof result.fingerprint !== "string" || !result.fingerprint.trim() || !Number.isFinite(Date.parse(result.expiresAt))
    || (result.impact ? !isOrderImpactForDraft(result.impact, request) : result.canSubmit)) {
    throw new Error("The preview did not establish the current order and account. Run checks again.");
  }
  return result;
}
/** A smaller size of a blocked ticket that passes the checks, or why none is offered. Grants no authority. */
export interface OrderSizeSuggestion {
  status: "Found" | "NoneFound" | "NotOffered" | string;
  requestedQuantity: string;
  quantity?: string | null;
  /** True only when every larger size up to the requested one was checked and refused. */
  isLargest: boolean;
  sizesChecked: number;
  detail: string;
}
export async function findPassingOrderSize(request: OrderSubmitRequest, signal?: AbortSignal): Promise<OrderSizeSuggestion> {
  const result = await apiPostJson<OrderSizeSuggestion>(UI_API_ROUTES.ExecutionOrderPreviewSize, orderRequestBody(request),
    { signal, allowDevelopmentFallback: false });
  if (typeof result?.detail !== "string" || typeof result.requestedQuantity !== "string"
    || !isPositiveOrderDecimal(result.requestedQuantity) || !equalExactDecimals(result.requestedQuantity, request.quantity)
    || (result.status === "Found" && !isPositiveOrderDecimal(result.quantity))) {
    throw new Error("The size check did not answer for this order. Try again.");
  }
  return result;
}
export function getJournal(accountId: string, filters: { symbol?: string; strategy?: string; tag?: string; from?: string; to?: string; status?: string } = {}, options: ApiRequestOptions = {}) {
  const query = new URLSearchParams({ accountId });
  Object.entries(filters).forEach(([key, value]) => { if (value) query.set(key, value); });
  return apiGetJson<JournalOrder[]>(`/api/execution/journal/orders?${query}`, { ...options, allowDevelopmentFallback: false });
}
/** One order's retained life, intent to booking; an unestablished broker outcome is "OutcomeUnknown". An ID can be used more than once: name the attempt to read that one. */
export function getOrderTimeline(accountId: string, orderId: string, options: ApiRequestOptions = {}, attemptId?: string) {
  const query = new URLSearchParams({ accountId });
  if (attemptId) query.set("attemptId", attemptId);
  return apiGetJson<OrderTimeline>(
    `${UI_API_ROUTES.ExecutionJournalOrderTimeline.replace("{orderId}", encodeURIComponent(orderId))}?${query}`,
    { ...options, allowDevelopmentFallback: false });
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
  /** 9 PM to 4 AM ET. Absent from hosts that predate the overnight session. */
  supportsOvernightTrading?: boolean | null;
  /** 1 PM to 5 PM ET on early-close days. Absent from hosts that predate the declaration. */
  supportsEarlyCloseLateSession?: boolean | null;
  assetClasses: string[]; markets: string[];
}
export function getExecutionOrderTerms(options: ApiRequestOptions = {}) {
  return apiGetJson<ExecutionOrderTerms>(UI_API_ROUTES.ExecutionOrderTerms, { ...options, allowDevelopmentFallback: false });
}
