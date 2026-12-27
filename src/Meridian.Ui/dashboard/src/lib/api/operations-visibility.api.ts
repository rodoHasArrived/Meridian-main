// Clients for background work and recovery. None falls back to development data: a fixture here
// would read as a real schedule, a real backup or real missing dates.
import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { AutomationBoard, BackfillInterruptionRecovery, RecoveryStatus } from "@/types/operations-visibility";

const live = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });
const interruptionPath = (executionId: string) =>
  UI_API_ROUTES.BackfillExecutionInterruption.replace("{executionId}", encodeURIComponent(executionId));

export function getAutomationBoard(options: ApiRequestOptions = {}) {
  return apiGetJson<AutomationBoard>(UI_API_ROUTES.DiagnosticsAutomation, live(options));
}

export function getRecoveryStatus(options: ApiRequestOptions = {}) {
  return apiGetJson<RecoveryStatus>(UI_API_ROUTES.DiagnosticsRecovery, live(options));
}

export function getBackfillInterruption(executionId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<BackfillInterruptionRecovery>(interruptionPath(executionId), live(options));
}

export function resubmitInterruptedBackfill(executionId: string, confirmationCode: string, options: ApiRequestOptions = {}) {
  return apiPostJson<BackfillInterruptionRecovery>(interruptionPath(executionId), { confirmationCode }, live(options));
}
