import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import type { StatusBannerTone } from "@/components/ui/status-banner";
import type { ToastApi } from "@/components/ui/toast";
import { useRequestLifecycle } from "@/hooks/use-request-lifecycle";
import { useActivityLog } from "@/lib/activity-log/store";
import { describeApiError, isApiError } from "@/lib/api-errors";
import type { QualityCompositeGapResponse, QualityGapRemediationResponse } from "@/types";
import type { CellActionApi, QualityGapCellContext } from "./data-screen.cell-actions";
import type { DataQualityPanelModel, DataQualityPanelViewModel } from "./data-screen.data-quality.view-model";

export interface GapNotice {
  title: string;
  tone: StatusBannerTone;
  detail: string;
}

interface GapResult {
  target: QualityGapCellContext;
  status: "accepted" | "completed" | "failed" | "unknown";
  notice: GapNotice;
  observedAt: string | null;
}

// AutoGapRemediationService normalizes the provider on the receipt. The
// dashboard retains the spelling originally supplied by the streaming feed.
function providerKey(provider: string | null) {
  return provider?.trim().toLowerCase();
}

function matchesGap(target: QualityGapCellContext, gap: QualityCompositeGapResponse) {
  return gap.gapId === target.gapId && gap.symbol === target.symbol && providerKey(gap.provider) === providerKey(target.provider) &&
    gap.eventType === target.eventType && gap.from === target.from && gap.to === target.to;
}

/** The remediation service expands the selected interval to inclusive UTC dates. */
export function gapBackfillRange(gap: Pick<QualityGapCellContext, "from" | "to">): string | null {
  const start = new Date(gap.from);
  const end = new Date(gap.to);
  if (!(start <= end)) return null;
  const first = start.toISOString().slice(0, 10);
  const last = end.toISOString().slice(0, 10);
  return first === last ? `full UTC day ${first}` : `full UTC days ${first} through ${last}`;
}

export function gapActionDisabledReason(target: QualityGapCellContext, panel?: DataQualityPanelViewModel) {
  if (!target.canBackfill) return target.disabledReason ?? "Server policy has disabled remediation for this gap.";
  if (!gapBackfillRange(target)) return "The gap date range is invalid.";
  if (!target.provider?.trim()) return "The originating provider is unavailable.";
  if (!target.dashboardVersion || !target.gapId || (panel && (
    panel.loading || panel.error || panel.model?.dashboardVersion !== target.dashboardVersion ||
    !panel.model.openGaps.some((gap) => matchesGap(target, gap) && gap.canBackfill)
  ))) return "Refresh the data quality dashboard and select the current gap.";
  return null;
}

function describeGap(target: QualityGapCellContext) {
  return `${target.symbol} · ${target.provider} · ${target.eventType} · ${target.from} to ${target.to} · Gap ${target.gapId} · Revision ${target.dashboardVersion}.`;
}

function classifyResponse(target: QualityGapCellContext, response: QualityGapRemediationResponse & { httpStatus?: number }): Pick<GapResult, "status" | "notice"> {
  if (response?.gapId !== target.gapId || response.symbol !== target.symbol || providerKey(response.provider) !== providerKey(target.provider) ||
      (response.dashboardVersion != null && response.dashboardVersion !== target.dashboardVersion) ||
      (response.gapStart != null && response.gapStart !== target.from) ||
      (response.gapEnd != null && response.gapEnd !== target.to)) {
    return { status: "unknown", notice: {
      title: "Backfill outcome unknown", tone: "warning", detail: `The response did not match the selected gap. Check its status before retrying. ${describeGap(target)}`
    } };
  }
  // The service backfills UTC dates. Retain both the precise source gap and
  // the actual backfill dates, which may cover a wider interval.
  const detail = response.from && response.to && response.from !== target.from
    ? `${describeGap(target)} Backfill dates ${response.from} to ${response.to} UTC.`
    : describeGap(target);
  if (response.status === "Skipped") {
    return { status: "failed", notice: { title: "Backfill skipped", tone: "warning", detail: `${response.message} ${detail}` } };
  }
  if (["FailedTransient", "FailedPermanent", "Cancelled"].includes(response.status)) {
    return { status: "failed", notice: { title: "Backfill unsuccessful", tone: "danger", detail: `${response.message} ${detail}` } };
  }
  if (response.httpStatus === 202 || response.status === "None") {
    return { status: "accepted", notice: { title: "Request accepted · Backfill pending", tone: "info", detail } };
  }
  if (response.status === "Completed" && (response.httpStatus == null || response.httpStatus === 200)) {
    return { status: "completed", notice: { title: "Backfill completed · Verification pending", tone: "info", detail } };
  }
  return { status: "unknown", notice: {
    title: "Backfill outcome unknown", tone: "warning", detail: `Check the gap before retrying. ${detail}`
  } };
}

function describeFailure(target: QualityGapCellContext, error: unknown): GapNotice {
  const status = isApiError(error) ? error.status : null;
  const detail = `${describeApiError(error, "Check the gap before retrying.").summary} ${describeGap(target)}`;
  if (status === 409) return { title: "Backfill conflict or skipped", tone: "warning", detail };
  if (status === 403) return { title: "Permission denied", tone: "danger", detail };
  if (!status) return { title: "Backfill outcome unknown", tone: "warning", detail };
  return { title: "Backfill unsuccessful", tone: "danger", detail };
}

/** The dashboard retains only the latest 500 gaps. Omission can never prove resolution. */
function noticeFor(result: GapResult, model?: DataQualityPanelModel | null): GapNotice {
  const { target, observedAt, notice } = result;
  if (result.status !== "completed" || !observedAt || !model?.dashboardObservedAt ||
      !model.dashboardVersion || model.dashboardVersion === target.dashboardVersion ||
      !(Date.parse(model.dashboardObservedAt) > Date.parse(observedAt))) return notice;

  const evidence = model.gapEvidence.filter((gap) => matchesGap(target, gap));
  const detail = `${notice.detail} Checked revision ${model.dashboardVersion} at ${model.dashboardObservedAt}.`;
  if (evidence.some((gap) => gap.status === "Open") ||
      model.symbols.some((row) => row.openGaps.some((gap) => matchesGap(target, gap)))) {
    return { title: "Backfill completed · Gap remains open", tone: "warning", detail };
  }
  if (evidence.some((gap) => gap.status === "Resolved")) {
    return { title: "Verified resolved", tone: "success", detail };
  }
  return notice;
}

export function useGapRemediation(
  toast: ToastApi,
  submit: CellActionApi["remediateQualityGap"],
  panel?: DataQualityPanelViewModel,
  refresh?: () => void
) {
  const { status, start, succeed, fail, finish } = useRequestLifecycle({ operation: "quality-gap-remediation" });
  const { record } = useActivityLog();
  const [result, setResult] = useState<GapResult | null>(null);
  const published = useRef<{ result: GapResult; title: string; toastId: string; activityId: string } | null>(null);
  const model = panel?.model;
  // A manual refresh may finish while the POST is outstanding. Only evidence observed
  // after the receipt may advance the result from completion to verification.
  const latestObservation = useRef(model?.dashboardObservedAt);
  useLayoutEffect(() => {
    latestObservation.current = model?.dashboardObservedAt;
  }, [model]);
  const notice = useMemo(() => result ? noticeFor(result, model) : null, [result, model]);

  // Update the existing receipt when fresh evidence arrives, including a later manual refresh.
  useEffect(() => {
    if (!notice || !result) return;
    const previous = published.current?.result === result ? published.current : null;
    if (previous?.title === notice.title) return;
    if (previous) toast.dismiss(previous.toastId);
    const toastId = toast[notice.tone](notice.title, notice.detail);
    const activityId = record({
      id: previous?.activityId, kind: "quality.gap.remediate", route: "/data", routeLabel: "Data quality",
      title: notice.title, detail: notice.detail, tone: notice.tone === "info" ? "default" : notice.tone
    });
    published.current = { result, title: notice.title, toastId, activityId };
  }, [notice, result, toast, record]);

  const run = useCallback(async (target: QualityGapCellContext) => {
    const disabledReason = gapActionDisabledReason(target, panel);
    if (disabledReason) {
      toast.warning("Remediation unavailable", disabledReason);
      return;
    }
    const token = start({ busyMode: "drop" });
    if (!token) return;
    let needsRefresh = false;
    try {
      const response = await submit(target.symbol, { gapId: target.gapId, dashboardVersion: target.dashboardVersion });
      if (!token.isCurrent()) return;
      const outcome = classifyResponse(target, response);
      setResult({ target, observedAt: latestObservation.current ?? null, ...outcome });
      needsRefresh = outcome.status === "accepted" || outcome.status === "completed";
      succeed(token);
    } catch (error) {
      if (!token.isCurrent()) return;
      setResult({ target, observedAt: null, status: "failed", notice: describeFailure(target, error) });
      fail(token, error, { retry: false });
    } finally {
      finish(token);
    }
    if (needsRefresh) refresh?.();
  }, [panel, toast, start, submit, succeed, refresh, fail, finish]);

  return { run, notice, running: status.inFlight };
}
