import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import * as workstationApi from "@/lib/api";
import { VALUE_STATE_LABELS, formatDecimal, formatPercent, formatTimestamp } from "@/lib/format";
import type {
  PromotionEvaluationResult,
  RecordWalkForwardEvidenceRequest,
  StrategyRunWalkForwardEvidence
} from "@/types";

/**
 * Walk-forward evidence for the paper-to-live promotion gate.
 *
 * The promotion policy refuses live promotion until the paper run carries out-of-sample evidence
 * from a walk-forward analysis. The server endpoint that records it existed without any workstation
 * entry point, so a live promotion could only be unblocked with a hand-built API request. This module
 * lets the operator record the figures from a retained walk-forward report against the evaluated run
 * and then re-evaluates the gate. The server validates the metric domains, the permission, the
 * tenant scope and the retained-report reference; these checks only stop obviously incomplete input
 * before it leaves the browser.
 */

export interface WalkForwardEvidenceForm {
  outOfSampleSharpe: string;
  /** Entered in percent units (12.5 = 12.5%); sent as a fraction. */
  outOfSampleMaxDrawdownPercent: string;
  degradationRatio: string;
  windowCount: string;
  sourceReference: string;
}

export const emptyWalkForwardEvidenceForm: WalkForwardEvidenceForm = {
  outOfSampleSharpe: "",
  outOfSampleMaxDrawdownPercent: "",
  degradationRatio: "",
  windowCount: "",
  sourceReference: ""
};

export type WalkForwardEvidenceField = keyof WalkForwardEvidenceForm;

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

function parseFiniteNumber(value: string): number | null {
  const trimmed = value.trim();
  if (!trimmed) return null;
  const parsed = Number(trimmed);
  return Number.isFinite(parsed) ? parsed : null;
}

/** Returns the request the form describes, or a message naming the first problem. */
export function buildWalkForwardEvidenceRequest(
  form: WalkForwardEvidenceForm
): { request: RecordWalkForwardEvidenceRequest; error: null } | { request: null; error: string } {
  const sharpe = parseFiniteNumber(form.outOfSampleSharpe);
  if (sharpe === null) {
    return { request: null, error: "Enter the out-of-sample Sharpe ratio from the walk-forward report." };
  }

  const drawdownPercent = parseFiniteNumber(form.outOfSampleMaxDrawdownPercent);
  if (drawdownPercent === null || drawdownPercent < 0) {
    return { request: null, error: "Enter the out-of-sample max drawdown as a non-negative percentage." };
  }

  const degradation = parseFiniteNumber(form.degradationRatio);
  if (degradation === null) {
    return { request: null, error: "Enter the out-of-sample / in-sample degradation ratio (1.0 = no degradation)." };
  }

  const windows = parseFiniteNumber(form.windowCount);
  if (windows === null || !Number.isInteger(windows) || windows < 1) {
    return { request: null, error: "Enter how many walk-forward windows were evaluated (at least one)." };
  }

  const sourceReference = form.sourceReference.trim();
  if (!sourceReference) {
    return { request: null, error: "Name the retained walk-forward report the figures come from." };
  }

  return {
    request: {
      outOfSampleSharpeRatio: sharpe,
      // Percent entry is converted to the fraction the promotion policy compares (12.5 -> 0.125).
      outOfSampleMaxDrawdownPercent: drawdownPercent / 100,
      degradationRatio: degradation,
      windowCount: windows,
      sourceReference
    },
    error: null
  };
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
    { id: "source", label: "Retained report", value: evidence.sourceReference?.trim() || VALUE_STATE_LABELS.unavailable },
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
    statusText = "No walk-forward evidence is recorded on this run. Live promotion stays blocked until out-of-sample figures from a retained walk-forward report are recorded.";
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
    submitLabel: evidence ? "Replace evidence and re-evaluate" : "Record evidence and re-evaluate",
    helpText: "Copy the figures from the retained walk-forward report. Recording replaces any evidence already on the run; the policy then judges the new figures."
  };
}

export interface WalkForwardEvidenceServices {
  recordWalkForwardEvidence: (runId: string, request: RecordWalkForwardEvidenceRequest) => Promise<StrategyRunWalkForwardEvidence>;
}

const defaultWalkForwardEvidenceServices: WalkForwardEvidenceServices = {
  recordWalkForwardEvidence: (runId, request) => workstationApi.recordWalkForwardEvidence(runId, request)
};

export interface UseWalkForwardEvidenceRecorderOptions {
  evaluation: PromotionEvaluationResult | null;
  /** Re-runs the gate after evidence is recorded so the operator sees the policy's new verdict. */
  reevaluate: () => Promise<void>;
  disabled?: boolean;
  services?: WalkForwardEvidenceServices;
}

export function useWalkForwardEvidenceRecorder({
  evaluation,
  reevaluate,
  disabled = false,
  services = defaultWalkForwardEvidenceServices
}: UseWalkForwardEvidenceRecorderOptions) {
  const [form, setForm] = useState<WalkForwardEvidenceForm>(emptyWalkForwardEvidenceForm);
  const [busy, setBusy] = useState(false);
  const [errorText, setErrorText] = useState<string | null>(null);
  const [confirmation, setConfirmation] = useState<string | null>(null);
  const runId = evaluation?.runId ?? null;
  const mountedRef = useRef(true);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  // A different run starts from an empty form; typed figures never carry across runs.
  useEffect(() => {
    setForm(emptyWalkForwardEvidenceForm);
    setErrorText(null);
    setConfirmation(null);
  }, [runId]);

  const panel = useMemo(() => buildWalkForwardEvidencePanelState(evaluation), [evaluation]);

  const updateField = useCallback((field: WalkForwardEvidenceField, value: string) => {
    setForm((current) => ({ ...current, [field]: value }));
    setErrorText(null);
    setConfirmation(null);
  }, []);

  const submit = useCallback(async () => {
    if (!runId || busy || disabled) return;
    const built = buildWalkForwardEvidenceRequest(form);
    if (built.error !== null) {
      setErrorText(built.error);
      return;
    }

    setBusy(true);
    setErrorText(null);
    setConfirmation(null);
    try {
      const recorded = await services.recordWalkForwardEvidence(runId, built.request);
      if (!mountedRef.current) return;
      setConfirmation(`Recorded ${recorded.windowCount}-window walk-forward evidence on ${runId} from ${recorded.sourceReference ?? built.request.sourceReference}. Re-evaluating the gate.`);
      setForm(emptyWalkForwardEvidenceForm);
      await reevaluate();
    } catch (err) {
      // The typed figures stay in the form so the operator can correct and resubmit.
      if (mountedRef.current) {
        setErrorText(err instanceof Error && err.message.trim() ? err.message : "Recording walk-forward evidence failed.");
      }
    } finally {
      if (mountedRef.current) setBusy(false);
    }
  }, [busy, disabled, form, reevaluate, runId, services]);

  return {
    panel,
    form,
    busy,
    errorText,
    confirmation,
    canSubmit: Boolean(runId) && !busy && !disabled,
    updateField,
    submit
  };
}
