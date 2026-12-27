import type {
  BackfillBatchReceiptSummary,
  BackfillQuotaEstimate,
  BackfillQuotaReceipt,
  BackfillRemediationSla,
  BackfillRoutingAttempt,
} from "./workstation-7";

export interface BackfillExecutionHistoryRow {
  executionId: string;
  scheduleName: string;
  trigger: string;
  scheduleId: string;
  status: string;
  startedAt: string;
  completedAt: string | null;
  symbolsProcessed: number;
  barsDownloaded: number;
  errorMessage: string | null;
  fromDate: string;
  toDate: string;
  symbols: string[];
  autoRemediationTriggerReason: string | null;
  autoRemediationAttemptCount: number;
  autoRemediationLastOutcome: string | null;
  autoRemediationIdempotencyKey: string | null;
  autoRemediationSla: BackfillRemediationSla | null;
  requestedProvider?: string | null;
  scheduledAt?: string | null;
  throttledUntil?: string | null;
  submissionEstimate?: BackfillQuotaEstimate | null;
  quotaReceipt?: BackfillQuotaReceipt | null;
  batchReceipts?: BackfillBatchReceiptSummary[] | null;
  routingAttempts?: BackfillRoutingAttempt[] | null;
  /** True when the host stopped while this job was running. */
  interruptedByRestart?: boolean;
}

export interface BackfillExecutionHistoryResponse {
  executions: BackfillExecutionHistoryRow[];
  total: number;
  autoRemediation: {
    total: number;
    withReason: number;
    lastOutcome: string | null;
    defaultProvider: string;
  };
  timestamp: string;
}
