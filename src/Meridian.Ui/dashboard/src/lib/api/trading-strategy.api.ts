import type { RunPortfolioDrillInSummary } from "@/types/run-portfolio-drill-in";
import type { StrategyRunSummary } from "@/types/workstation-6";
import { workstationRunPortfolioDrillInEndpoint } from "@/lib/workstation-endpoints";
// Promotion, order, paper session, strategy lifecycle, replay, and strategy run endpoints.
// Re-exported through @/lib/api.
import type { ApprovePromotionRequest, RejectPromotionRequest } from "./promotion.contracts";
import type { StrategyRunRecord } from "@/types";
import type { StrategySweepResultGroup } from "@/types/workstation-6";
import type { EquityCurveSummary, LedgerJournalLine, LedgerSummary, LedgerTrialBalanceLine, OrderResult, OrderSubmitRequest, PaperSessionSummary, PromotionApprovalReadiness, PromotionDecisionResult, PromotionEvaluationResult, PromotionRecord, CreateWalkForwardReportRequest, RecordWalkForwardEvidenceRequest, RetainedWalkForwardReport, StrategyRunWalkForwardEvidence, WalkForwardReportList, RiskRuleConfig, RiskRuleConfigUpdateRequest, RiskRuleStatus, StrategyRunSummaryApiRecord, RunAttributionSummary, RunCashFlowSummary, RunComparisonRow, RunDiff, RunFillSummary, ReplayFileRecord, ReplayStatus, StrategyRunContinuityDto, StrategyRunReviewPacket, TradingActionResult, CreateExecutionManualOverrideRequest, ExecutionManualOverride, StrategyInterventionPreview, VerifiedOperationOutcome } from "@/types";
import { EXECUTION_API_ENDPOINTS, PROMOTION_API_ENDPOINTS, REPLAY_API_ENDPOINTS, executionManualOverrideClearEndpoint, executionOrderCancelEndpoint, executionPositionCloseEndpoint, executionSessionCloseEndpoint, riskRuleConfigEndpoint, riskRuleStatusEndpoint, portfolioRunCashFlowsEndpoint, promotionEvaluateEndpoint, replayFilesEndpoint, replaySessionActionEndpoint, strategyActionEndpoint, workstationRunAttributionEndpoint, workstationRunCompareEndpoint, workstationRunContinuityEndpoint, workstationRunDiffEndpoint, workstationRunEquityCurveEndpoint, workstationRunFillsEndpoint, workstationRunHistoryEndpoint, workstationRunLedgerEndpoint, workstationRunLedgerJournalEndpoint, workstationRunLedgerTrialBalanceEndpoint, workstationRunReconciliationEndpoint, workstationRunReconciliationHistoryEndpoint, workstationRunReviewPacketEndpoint, workstationRunSweepsEndpoint, workstationRunTimelineEndpoint, RISK_API_ENDPOINTS, type LedgerJournalQueryOptions, type LedgerTrialBalanceQueryOptions } from "@/lib/workstation-endpoints";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import { isApiError } from "@/lib/api-errors";
import { orderRequestBody } from "@/lib/order-request";
import { getJson, postJson, putJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { sendForOperationReceipt } from "@/lib/api/verified-operation-receipt";
import { strategyInterventionPreviewEndpoint, workstationStrategyRunEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import { promotionLiveAuthorizationRevokeEndpoint, promotionWalkForwardEvidenceEndpoint, promotionWalkForwardReportsEndpoint } from "@/lib/workstation-endpoints";

// --- Promotion workflow ---

export function evaluatePromotion(runId: string) {
  return getJson<PromotionEvaluationResult>(promotionEvaluateEndpoint(runId));
}

export function approvePromotion(request: ApprovePromotionRequest) {
  return postJson<PromotionDecisionResult>(PROMOTION_API_ENDPOINTS.approve, request);
}

/**
 * Runs the approval checks over a draft and reports every refusal. Decides nothing: the server
 * reserves no decision and writes no audit entry for this read.
 */
export function getPromotionApprovalReadiness(request: ApprovePromotionRequest, options?: ApiRequestOptions) {
  return postJson<PromotionApprovalReadiness>(PROMOTION_API_ENDPOINTS.readiness, request, options);
}

export function rejectPromotion(request: RejectPromotionRequest) {
  return postJson<PromotionDecisionResult>(PROMOTION_API_ENDPOINTS.reject, request);
}

export function getPromotionHistory() {
  return getJson<PromotionRecord[]>(PROMOTION_API_ENDPOINTS.history, { allowDevelopmentFallback: false });
}

/** Reports retained for a run, and the backtests of its exact revision that a new report can use. */
export function getWalkForwardReports(runId: string, options?: ApiRequestOptions) {
  return getJson<WalkForwardReportList>(promotionWalkForwardReportsEndpoint(runId), options);
}

/** Derives and retains a report from the named backtests; every figure is computed by the server. */
export function createWalkForwardReport(runId: string, request: CreateWalkForwardReportRequest) {
  return postJson<RetainedWalkForwardReport>(promotionWalkForwardReportsEndpoint(runId), request);
}

/** Attaches a retained walk-forward report to the run it was derived for. */
export function recordWalkForwardEvidence(runId: string, request: RecordWalkForwardEvidenceRequest) {
  return postJson<StrategyRunWalkForwardEvidence>(promotionWalkForwardEvidenceEndpoint(runId), request);
}

export function revokeLiveAuthorization(authorizationId: string, reason: string) {
  return postJson<{ authorizationId: string; actor: string; reason: string; revokedAt: string }>(
    promotionLiveAuthorizationRevokeEndpoint(authorizationId), { reason }
  );
}

// --- Order management ---

export async function submitOrder(request: OrderSubmitRequest): Promise<OrderResult> {
  try {
    return await postJson<OrderResult>(EXECUTION_API_ENDPOINTS.ordersSubmit, orderRequestBody(request), {
      previewRevision: request.previewRevision
    });
  } catch (error) {
    if (request.intentId && isApiError(error) && error.responseBody && (error.status === 400 || error.status === 409)) {
      try {
        const result = JSON.parse(error.responseBody) as OrderResult | null;
        if (result?.intentId === request.intentId && result.success === false && result.intentStatus) return result;
      } catch {
        // The response did not contain a typed intent receipt.
      }
    }
    throw error;
  }
}

export function cancelOrder(orderId: string) {
  return postJson<TradingActionResult>(executionOrderCancelEndpoint(orderId));
}

export async function cancelAllOrders(): Promise<TradingActionResult> {
  try {
    return await postJson<TradingActionResult>(EXECUTION_API_ENDPOINTS.ordersCancelAll);
  } catch (error) {
    // A failed sweep can return a structured recovery receipt. Never infer completion
    // from a failed HTTP response or turn a permission denial into an action result.
    if (isApiError(error) && error.responseBody && [409, 502].includes(error.status)) {
      let receipt: Partial<TradingActionResult> | null;
      try {
        receipt = JSON.parse(error.responseBody);
      } catch {
        throw error;
      }
      if (typeof receipt?.actionId === "string" && receipt.actionId.trim()
        && typeof receipt.occurredAt === "string" && typeof receipt.message === "string"
        && (receipt.status === "Partial" || receipt.status === "Failed" || receipt.status === "Unknown")
        && Array.isArray(receipt.stillWorking)) {
        return receipt as TradingActionResult;
      }
    }
    throw error;
  }
}

export function closePosition(positionKey: string, fundAccountId?: string | null) {
  const normalizedFundAccountId = normalizeFundAccountGuid(fundAccountId);
  return postJson<TradingActionResult>(
    executionPositionCloseEndpoint(),
    {
      positionKey,
      ...(normalizedFundAccountId ? { fundAccountId: normalizedFundAccountId } : {})
    }
  );
}

// --- Paper session management ---

export function getExecutionSessions() {
  return getJson<PaperSessionSummary[]>(EXECUTION_API_ENDPOINTS.sessions);
}

export function createPaperSession(strategyId: string, strategyName: string | null, initialCash: number) {
  return postJson<PaperSessionSummary>(EXECUTION_API_ENDPOINTS.sessionsCreate, {
    strategyId,
    strategyName,
    initialCash
  });
}

export function closePaperSession(sessionId: string) {
  return postJson<TradingActionResult>(executionSessionCloseEndpoint(sessionId));
}

export function getRiskRules() {
  return getJson<RiskRuleStatus[]>(RISK_API_ENDPOINTS.rules);
}

export function getRiskRuleStatus(ruleName: string) {
  return getJson<RiskRuleStatus>(riskRuleStatusEndpoint(ruleName));
}

export function getRiskRuleConfig(ruleName: string) {
  return getJson<RiskRuleConfig>(riskRuleConfigEndpoint(ruleName));
}

export function createExecutionManualOverride(request: CreateExecutionManualOverrideRequest) {
  return postJson<ExecutionManualOverride>(EXECUTION_API_ENDPOINTS.manualOverrides, request);
}

export function clearExecutionManualOverride(overrideId: string) {
  return postJson<TradingActionResult>(executionManualOverrideClearEndpoint(overrideId));
}

export function updateRiskRuleConfig(ruleName: string, request: RiskRuleConfigUpdateRequest) {
  return putJson<RiskRuleConfig>(riskRuleConfigEndpoint(ruleName), request);
}

// --- Strategy lifecycle ---

/** Resolves with the receipt for a completed and for a refused command; see sendForOperationReceipt. */
export function pauseStrategy(strategyId: string) {
  return sendForOperationReceipt(() => postJson<VerifiedOperationOutcome>(strategyActionEndpoint(strategyId, "pause")));
}

export function stopStrategy(strategyId: string) {
  return sendForOperationReceipt(() => postJson<VerifiedOperationOutcome>(strategyActionEndpoint(strategyId, "stop")));
}

export function getStrategyInterventionPreview(strategyId: string, action: "pause" | "stop", options: ApiRequestOptions = {}) {
  return getJson<StrategyInterventionPreview>(strategyInterventionPreviewEndpoint(strategyId, action), { ...options, allowDevelopmentFallback: false });
}

// --- Replay controls ---

export function getReplayFiles(symbol?: string) {
  return getJson<{ files: ReplayFileRecord[]; total: number; timestamp: string }>(replayFilesEndpoint(symbol));
}

export function startReplay(filePath: string, speedMultiplier = 1) {
  return postJson<{ sessionId: string; filePath: string; status: string; speedMultiplier: number }>(
    REPLAY_API_ENDPOINTS.start,
    { filePath, speedMultiplier }
  );
}

export function pauseReplay(sessionId: string) {
  return postJson<{ sessionId: string; status: string; eventsProcessed: number }>(replaySessionActionEndpoint(sessionId, "pause"));
}

export function resumeReplay(sessionId: string) {
  return postJson<{ sessionId: string; status: string; eventsProcessed: number }>(replaySessionActionEndpoint(sessionId, "resume"));
}

export function stopReplay(sessionId: string) {
  return postJson<{ sessionId: string; status: string; eventsProcessed: number }>(replaySessionActionEndpoint(sessionId, "stop"));
}

export function seekReplay(sessionId: string, positionMs: number) {
  return postJson<{ sessionId: string; positionMs: number; status: string }>(replaySessionActionEndpoint(sessionId, "seek"), { positionMs });
}

export function setReplaySpeed(sessionId: string, speedMultiplier: number) {
  return postJson<{ sessionId: string; speedMultiplier: number; status: string }>(
    replaySessionActionEndpoint(sessionId, "speed"),
    { speedMultiplier }
  );
}

export function getReplayStatus(sessionId: string) {
  return getJson<ReplayStatus>(replaySessionActionEndpoint(sessionId, "status"));
}

// --- Strategy runs ---

export function getStrategyRuns(
  strategyId: string,
  type?: "backtest" | "paper" | "live",
  options: { signal?: AbortSignal } = {}
) {
  const params = type ? `?type=${encodeURIComponent(type)}` : "";
  // Retained runs are financial evidence: a failed read must surface, never a development fixture.
  return getJson<StrategyRunSummaryApiRecord[]>(
    `/api/strategies/${encodeURIComponent(strategyId)}/runs${params}`,
    { signal: options.signal, allowDevelopmentFallback: false }
  );
}

// --- Multi-run comparison and diff ---

export function compareRuns(runIds: string[]) {
  return postJson<RunComparisonRow[]>(workstationRunCompareEndpoint(), { runIds });
}

export function diffRuns(baseRunId: string, targetRunId: string) {
  return postJson<RunDiff>(workstationRunDiffEndpoint(), { baseRunId, targetRunId });
}

// --- Run detail drill-ins ---

export function getRunAttribution(runId: string, signal?: AbortSignal) {
  return getJson<RunAttributionSummary>(workstationRunAttributionEndpoint(runId), { signal, allowDevelopmentFallback: false });
}

export function getRunFills(runId: string, symbol?: string, signal?: AbortSignal) {
  return getJson<RunFillSummary>(workstationRunFillsEndpoint(runId, symbol), { signal, allowDevelopmentFallback: false });
}

export function getRunEquityCurve(runId: string, signal?: AbortSignal) {
  return getJson<EquityCurveSummary>(workstationRunEquityCurveEndpoint(runId), { signal, allowDevelopmentFallback: false });
}

export function getRunCashFlows(runId: string, signal?: AbortSignal) {
  return getJson<RunCashFlowSummary>(portfolioRunCashFlowsEndpoint(runId), { signal, allowDevelopmentFallback: false });
}

export function getRunLedger(runId: string) {
  return getJson<LedgerSummary>(workstationRunLedgerEndpoint(runId));
}

export function getRunTrialBalance(runId: string, accountTypeOrOptions?: string | LedgerTrialBalanceQueryOptions, request?: ApiRequestOptions) {
  return getJson<LedgerTrialBalanceLine[]>(workstationRunLedgerTrialBalanceEndpoint(runId, accountTypeOrOptions), request);
}

export function getRunLedgerJournal(runId: string, options: LedgerJournalQueryOptions = {}, request?: ApiRequestOptions) {
  return getJson<LedgerJournalLine[]>(workstationRunLedgerJournalEndpoint(runId, options), request);
}

export function getRunContinuity(runId: string) {
  return getJson<StrategyRunContinuityDto>(workstationRunContinuityEndpoint(runId));
}

export function getRunReviewPacketPath(runId: string, fundAccountId?: string) {
  return workstationRunReviewPacketEndpoint(runId, fundAccountId);
}

/** One run by id, for a link to a run the strategy library does not list. A run that cannot be read is an error, never a sample. */
export function getStrategyRunRecord(runId: string, options: ApiRequestOptions = {}) {
  return getJson<StrategyRunRecord>(workstationStrategyRunEndpoint(runId), { ...options, allowDevelopmentFallback: false });
}

export function getRunReviewPacket(runId: string, fundAccountId?: string) {
  return getJson<StrategyRunReviewPacket>(getRunReviewPacketPath(runId, fundAccountId), { allowDevelopmentFallback: false });
}

export function getRunReconciliation(runId: string) {
  return getJson<unknown>(workstationRunReconciliationEndpoint(runId));
}

export function getRunReconciliationHistory(runId: string) {
  return getJson<unknown>(workstationRunReconciliationHistoryEndpoint(runId));
}

export function getRunHistory(options: { mode?: string; status?: string; limit?: number } = {}) {
  return getJson<StrategyRunSummary[]>(workstationRunHistoryEndpoint(options), { allowDevelopmentFallback: false });
}

export function getRunTimeline(options: { mode?: string; status?: string; strategyId?: string; limit?: number } = {}) {
  return getJson<unknown>(workstationRunTimelineEndpoint(options));
}

export function getRunSweeps(limit?: number) {
  return getJson<StrategySweepResultGroup[]>(workstationRunSweepsEndpoint(limit), { allowDevelopmentFallback: false });
}

export function getRunPortfolioDrillIn(runId: string, signal?: AbortSignal) {
  return getJson<RunPortfolioDrillInSummary>(workstationRunPortfolioDrillInEndpoint(runId), {
    signal, allowDevelopmentFallback: false
  });
}
