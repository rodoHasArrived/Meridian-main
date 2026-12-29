import { useCallback, useEffect, useRef } from "react";
import { useToast } from "@/components/ui/toast";
import { useActivityLog } from "@/lib/activity-log/store";
import { ApiError, describeApiError } from "@/lib/api-errors";
import type {
  BackfillExecutionHistoryRow, BackfillPreviewResult, BackfillSubmissionReceipt, BackfillTriggerResult
} from "@/types";

export function backfillSucceeded(result: BackfillTriggerResult): boolean {
  return result.httpStatus !== 202 && result.success === true && !result.error;
}

export function backfillResultMessage(result: BackfillTriggerResult): string {
  if (result.httpStatus === 202) return "Backfill request accepted. Completion pending.";
  return backfillSucceeded(result)
    ? "Backfill completed. Verification pending."
    : ["Backfill unsuccessful.", result.error].filter(Boolean).join(" ");
}

class BackfillAdmissionError extends Error {}

export function backfillRequestError(error: unknown) {
  if (error instanceof BackfillAdmissionError) return { summary: error.message, details: [] };
  const display = describeApiError(error, "Check backfill history before retrying.");
  const title = error instanceof ApiError && error.status === 403
    ? "Backfill permission denied."
    : error instanceof ApiError && error.status === 409
      ? "Backfill conflict."
      : "Backfill request failed.";
  const reason = error instanceof ApiError && (error.status === 403 || error.status === 409)
    ? error.message
    : display.summary;
  return { summary: `${title} ${reason}`, details: display.details.filter(line => line !== reason) };
}

/** Match the queue's compact GUID to the idempotency key sent with the reviewed request. */
export function validateBackfillSubmission(
  receipt: BackfillSubmissionReceipt | Pick<BackfillTriggerResult, "success" | "error" | "httpStatus">,
  submissionId: string,
  provider: string
): BackfillSubmissionReceipt {
  if ("success" in receipt && receipt.success === false && receipt.httpStatus !== 202) {
    throw new BackfillAdmissionError(["Backfill unsuccessful.", receipt.error].filter(Boolean).join(" "));
  }
  if (!("executionId" in receipt) || receipt.executionId !== submissionId.replaceAll("-", "").toLowerCase()
      || typeof receipt.provider !== "string" || receipt.provider.toLowerCase() !== provider.toLowerCase()
      || !receipt.status?.trim() || !receipt.quota || !Number.isFinite(Date.parse(receipt.scheduledAt))) {
    throw new BackfillAdmissionError("Backfill outcome unknown. Check backfill history before retrying.");
  }
  // The queue can return an existing job on retry. Only retained execution history confirms its terminal state.
  if (receipt.httpStatus === 202 && !["Queued", "Scheduled", "Running", "Throttled"].includes(receipt.status)) {
    return { ...receipt, status: "Accepted" };
  }
  return receipt;
}

type NoticeTone = "warning" | "danger" | "info";

export function buildBackfillSubmissionNotice(status: string, reason?: string | null): { message: string; tone: NoticeTone } {
  switch (status) {
    case "Completed":
      return { message: "Backfill completed. Verification pending.", tone: "warning" };
    case "Failed":
    case "Cancelled":
    case "Canceled":
    case "Skipped":
      return { message: [`Backfill ${status.toLowerCase()}.`, reason].filter(Boolean).join(" "), tone: "danger" };
    case "Accepted":
      return { message: "Backfill request accepted. Completion pending.", tone: "info" };
    case "Queued":
    case "Scheduled":
    case "Running":
    case "Throttled":
      return { message: `Backfill request accepted. Status ${status}.`, tone: "info" };
    default:
      return { message: "Backfill outcome unknown. Check backfill history before retrying.", tone: "warning" };
  }
}

/** Keep each job's activity entry in sync with retained execution evidence. */
export function useBackfillNotices(
  preview: BackfillPreviewResult | null,
  submission: BackfillSubmissionReceipt | null,
  latest: BackfillExecutionHistoryRow | undefined
) {
  const toast = useToast();
  const { record } = useActivityLog();
  const lastNotice = useRef<string | null>(null);
  const notify = useCallback((message: string, tone: NoticeTone, jobId?: string) => {
    if (!preview) return;
    const symbols = preview.symbols.map(row => row.symbol).join(", ");
    const detail = [symbols, preview.provider, `${preview.from} to ${preview.to}`, jobId].filter(Boolean).join(" · ");
    toast[tone](message, detail);
    record({
      ...(jobId ? { id: `backfill-${jobId}` } : {}),
      kind: "data.backfill", title: message, detail, tone: tone === "info" ? "default" : tone,
      route: "/data/backfills", routeLabel: "Backfills"
    });
  }, [preview, record, toast]);

  const notice = submission ? buildBackfillSubmissionNotice(latest?.status ?? submission.status, latest?.errorMessage) : null;
  const message = notice?.message;
  const tone = notice?.tone;
  const jobId = submission?.executionId;
  useEffect(() => {
    if (!message || !tone || !jobId) return;
    const key = JSON.stringify([jobId, message]);
    if (lastNotice.current === key) return;
    lastNotice.current = key;
    notify(message, tone, jobId);
  }, [jobId, message, notify, tone]);

  return { notify, submissionNotice: notice };
}
