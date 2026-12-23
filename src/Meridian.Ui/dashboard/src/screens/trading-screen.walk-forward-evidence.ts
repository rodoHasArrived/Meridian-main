import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import * as workstationApi from "@/lib/api";
import { VALUE_STATE_LABELS, formatDecimal, formatPercent, formatTimestamp } from "@/lib/format";
import type {
  CreateWalkForwardReportRequest,
  PromotionEvaluationResult,
  RecordWalkForwardEvidenceRequest,
  RetainedWalkForwardReport,
  StrategyRunWalkForwardEvidence,
  WalkForwardCandidateRun,
  WalkForwardReportList
} from "@/types";

/**
 * Walk-forward evidence for the paper-to-live promotion gate.
 *
 * The promotion policy refuses live promotion until the paper run carries out-of-sample evidence.
 * The operator names retained backtests of the same strategy revision as training and test windows;
 * the server derives and retains the report, attaches it to the run, and the gate is evaluated
 * again. No figure is entered here. These checks only stop incomplete input before it is sent.
 */

export interface WalkForwardWindowForm {
  trainingRunId: string;
  testRunId: string;
}

export const emptyWalkForwardWindow: WalkForwardWindowForm = { trainingRunId: "", testRunId: "" };

export interface WalkForwardEvidenceRow {
  id: string;
  label: string;
  value: string;
}

export interface WalkForwardEvidencePanelState {
  visible: boolean;
  title: string;
  statusText: string;
  statusTone: "success" | "warning" | "danger";
  recordedRows: WalkForwardEvidenceRow[];
  submitLabel: string;
  helpText: string;
}

/** Returns the request the chosen windows describe, or a message naming the first problem. */
export function buildWalkForwardReportRequest(
  windows: WalkForwardWindowForm[],
  candidates: WalkForwardCandidateRun[]
): { request: CreateWalkForwardReportRequest; error: null } | { request: null; error: string } {
  const byId = new Map(candidates.map((candidate) => [candidate.runId, candidate]));
  for (const [index, window] of windows.entries()) {
    const training = byId.get(window.trainingRunId);
    const test = byId.get(window.testRunId);
    if (!training || !test) {
      return { request: null, error: `Choose a training and a test backtest for window ${index + 1}.` };
    }
    // ISO dates compare chronologically as text.
    if (training.to >= test.from) {
      return { request: null, error: `Window ${index + 1}: the training backtest must end before the test backtest starts.` };
    }
  }

  return { request: { windows: windows.map((window) => ({ ...window })) }, error: null };
}

export function describeWalkForwardCandidate(candidate: WalkForwardCandidateRun): string {
  return `${candidate.from} to ${candidate.to} · Sharpe ${formatDecimal(candidate.sharpeRatio, 2)} · ${candidate.runId}`;
}

export function buildWalkForwardEvidenceRows(evidence: StrategyRunWalkForwardEvidence): WalkForwardEvidenceRow[] {
  return [
    { id: "oos-sharpe", label: "Out-of-sample Sharpe", value: formatDecimal(evidence.outOfSampleSharpeRatio, 2) },
    {
      id: "oos-drawdown",
      label: "Out-of-sample max DD",
      value: formatPercent(evidence.outOfSampleMaxDrawdownPercent * 100, { minimumFractionDigits: 1, maximumFractionDigits: 2 })
    },
    { id: "degradation", label: "Degradation ratio", value: formatDecimal(evidence.degradationRatio, 2) },
    { id: "windows", label: "Windows", value: String(evidence.windowCount) },
    { id: "source", label: "Retained report", value: evidence.reportId?.trim() || evidence.sourceReference?.trim() || VALUE_STATE_LABELS.unavailable },
    { id: "recorded-at", label: "Recorded", value: formatTimestamp(evidence.recordedAt) }
  ];
}

/** Hidden unless the evaluated promotion needs, or already carries, walk-forward evidence. */
export function buildWalkForwardEvidencePanelState(
  evaluation: PromotionEvaluationResult | null
): WalkForwardEvidencePanelState {
  const evidence = evaluation?.walkForwardEvidence ?? null;
  const required = evaluation?.requiresWalkForwardEvidence === true;
  const visible = Boolean(evaluation && evaluation.found !== false && (required || evidence));
  const walkForwardBlocked = (evaluation?.blockingReasons ?? []).some((reason) => /walk-forward|out-of-sample/i.test(reason));

  let statusText: string;
  let statusTone: WalkForwardEvidencePanelState["statusTone"];
  if (!evidence) {
    statusText = "No walk-forward evidence is recorded on this run. Live promotion stays blocked until a report derived from retained backtests of this revision is recorded.";
    statusTone = "danger";
  } else if (walkForwardBlocked) {
    statusText = "Recorded walk-forward evidence does not meet the out-of-sample thresholds. See the blocking reasons above.";
    statusTone = "warning";
  } else {
    statusText = "Recorded walk-forward evidence meets the out-of-sample thresholds.";
    statusTone = "success";
  }

  return {
    visible,
    title: "Walk-forward evidence",
    statusText,
    statusTone,
    recordedRows: evidence ? buildWalkForwardEvidenceRows(evidence) : [],
    submitLabel: evidence ? "Derive a new report and re-evaluate" : "Derive report and re-evaluate",
    helpText: "Choose backtests of this exact strategy revision. The server computes every figure from what they retained. The new report replaces any evidence already on the run."
  };
}

export interface WalkForwardEvidenceServices {
  getWalkForwardReports: (runId: string, signal: AbortSignal) => Promise<WalkForwardReportList>;
  createWalkForwardReport: (runId: string, request: CreateWalkForwardReportRequest) => Promise<RetainedWalkForwardReport>;
  recordWalkForwardEvidence: (runId: string, request: RecordWalkForwardEvidenceRequest) => Promise<StrategyRunWalkForwardEvidence>;
}

const defaultWalkForwardEvidenceServices: WalkForwardEvidenceServices = {
  getWalkForwardReports: (runId, signal) => workstationApi.getWalkForwardReports(runId, { signal }),
  createWalkForwardReport: (runId, request) => workstationApi.createWalkForwardReport(runId, request),
  recordWalkForwardEvidence: (runId, request) => workstationApi.recordWalkForwardEvidence(runId, request)
};

export interface UseWalkForwardEvidenceRecorderOptions {
  evaluation: PromotionEvaluationResult | null;
  /** Re-runs the gate after evidence is recorded so the operator sees the policy's new verdict. */
  reevaluate: () => Promise<void>;
  disabled?: boolean;
  services?: WalkForwardEvidenceServices;
}

function errorMessage(err: unknown, fallback: string): string {
  return err instanceof Error && err.message.trim() ? err.message : fallback;
}

export function useWalkForwardEvidenceRecorder({
  evaluation,
  reevaluate,
  disabled = false,
  services = defaultWalkForwardEvidenceServices
}: UseWalkForwardEvidenceRecorderOptions) {
  const [windows, setWindows] = useState<WalkForwardWindowForm[]>([emptyWalkForwardWindow]);
  const [list, setList] = useState<WalkForwardReportList | null>(null);
  const [busy, setBusy] = useState(false);
  const [errorText, setErrorText] = useState<string | null>(null);
  const [confirmation, setConfirmation] = useState<string | null>(null);
  const runId = evaluation?.runId ?? null;
  const mountedRef = useRef(true);
  const panel = useMemo(() => buildWalkForwardEvidencePanelState(evaluation), [evaluation]);
  const visible = panel.visible;

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  // A different run starts from an empty form; chosen windows never carry across runs.
  useEffect(() => {
    setWindows([emptyWalkForwardWindow]);
    setList(null);
    setErrorText(null);
    setConfirmation(null);
    if (!runId || !visible) return;

    const controller = new AbortController();
    services.getWalkForwardReports(runId, controller.signal).then(
      (loaded) => {
        if (!controller.signal.aborted) setList(loaded);
      },
      (err: unknown) => {
        if (!controller.signal.aborted) setErrorText(errorMessage(err, "Loading walk-forward reports failed."));
      }
    );
    return () => controller.abort();
  }, [runId, services, visible]);

  const updateWindow = useCallback((index: number, patch: Partial<WalkForwardWindowForm>) => {
    setWindows((current) => current.map((window, position) => (position === index ? { ...window, ...patch } : window)));
    setErrorText(null);
    setConfirmation(null);
  }, []);
  const addWindow = useCallback(() => setWindows((current) => [...current, emptyWalkForwardWindow]), []);
  const removeWindow = useCallback((index: number) => {
    setWindows((current) => (current.length > 1 ? current.filter((_, position) => position !== index) : current));
    setErrorText(null);
  }, []);

  const attach = useCallback(async (obtainReport: (id: string) => Promise<RetainedWalkForwardReport>) => {
    if (!runId || busy || disabled) return;
    setBusy(true);
    setErrorText(null);
    setConfirmation(null);
    try {
      const report = await obtainReport(runId);
      if (!mountedRef.current) return;
      // A retained report stays listed even when attaching it fails, so it can be attached again.
      setList((current) => current && !current.reports.some((item) => item.reportId === report.reportId)
        ? { ...current, reports: [...current.reports, report] }
        : current);
      const recorded = await services.recordWalkForwardEvidence(runId, { reportId: report.reportId });
      if (!mountedRef.current) return;
      setConfirmation(`Recorded ${recorded.windowCount}-window walk-forward evidence on ${runId}. Re-evaluating the gate.`);
      await reevaluate();
    } catch (err) {
      // The chosen windows stay in the form so the operator can correct and resubmit.
      if (mountedRef.current) setErrorText(errorMessage(err, "Recording walk-forward evidence failed."));
    } finally {
      if (mountedRef.current) setBusy(false);
    }
  }, [busy, disabled, reevaluate, runId, services]);

  const submit = useCallback(async () => {
    const built = buildWalkForwardReportRequest(windows, list?.candidates ?? []);
    if (built.error !== null) {
      setErrorText(built.error);
      return;
    }

    await attach((id) => services.createWalkForwardReport(id, built.request));
  }, [attach, list, services, windows]);

  const attachReport = useCallback(
    (report: RetainedWalkForwardReport) => attach(() => Promise.resolve(report)),
    [attach]
  );

  return {
    panel,
    windows,
    candidates: list?.candidates ?? [],
    reports: list?.reports ?? [],
    loaded: list !== null,
    attachedReportId: evaluation?.walkForwardEvidence?.reportId ?? null,
    busy,
    errorText,
    confirmation,
    canSubmit: Boolean(runId) && !busy && !disabled && (list?.candidates.length ?? 0) > 1,
    updateWindow,
    addWindow,
    removeWindow,
    submit,
    attachReport
  };
}
