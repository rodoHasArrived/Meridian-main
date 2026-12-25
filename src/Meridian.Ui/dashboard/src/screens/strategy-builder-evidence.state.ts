// State and commands for the Strategy Builder's retained research: the thesis behind the saved
// definition, research the server runs and keeps for the saved revision, re-runs of it, and the
// readiness review. Every write runs as the builder's one request in flight and reuses the
// backtest and study settings already entered; decisions live in the evidence view-model.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  getStrategyBuilderResearch,
  recordStrategyBuilderEvidence,
  reproduceStrategyBuilderEvidence,
  saveStrategyBuilderThesis
} from "@/lib/api";
import { isAbortError, isApiError } from "@/lib/api-errors";
import type { StrategyBuilderEvidenceKind, StrategyBuilderEvidenceResult, StrategyBuilderResearchFile } from "@/types";
import { STUDY_SETTINGS_INVALID } from "@/screens/strategy-builder-screen.copy";
import type { StrategyBuilderState } from "@/screens/strategy-builder-screen.state";
import { describeBuilderError } from "@/screens/strategy-builder-screen.view-model";
import type { StrategyBuilderStudiesState } from "@/screens/strategy-builder-studies.state";
import {
  buildRecordEvidenceRequest,
  createThesisForm,
  evidenceKindLabel,
  EVIDENCE_KINDS,
  noteError,
  planThesis,
  recordBlocker,
  type ThesisForm
} from "@/screens/strategy-builder-evidence.view-model";

type BuilderSeam = Pick<StrategyBuilderState, "identity" | "dirty" | "busy" | "checkedBacktestRequest" | "runStudy">;
type StudiesSeam = Pick<
  StrategyBuilderStudiesState,
  "parameterPlan" | "sweepObjective" | "priorTrials" | "sweepPlan" | "walkForwardPlan" | "walkForwardObjective" | "slippagePlan" | "sourcePlan" | "tolerancePlan" | "sharedBlocker"
>;

export interface EvidenceNotice {
  tone: "success" | "warning" | "danger";
  text: string;
}

/** What is in flight: the thesis, one kind of research, or the re-run of one record. */
export type EvidenceActivity = "thesis" | StrategyBuilderEvidenceKind | `reproduce:${string}`;

export function useStrategyBuilderEvidence(builder: BuilderSeam, studies: StudiesSeam) {
  const { identity, dirty, busy, checkedBacktestRequest, runStudy } = builder;
  const definitionId = identity?.definitionId ?? null;
  const revision = identity?.revision ?? null;

  const [file, setFile] = useState<StrategyBuilderResearchFile | null>(null);
  const [loadedFor, setLoadedFor] = useState<string | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [thesisForm, setThesisForm] = useState<ThesisForm>(createThesisForm);
  const [thesisErrors, setThesisErrors] = useState<Partial<Record<keyof ThesisForm, string>>>({});
  const [note, setNote] = useState("");
  const [notice, setNotice] = useState<EvidenceNotice | null>(null);
  const [active, setActive] = useState<EvidenceActivity | null>(null);
  const loadSequence = useRef(0);
  const loader = useRef<AbortController | null>(null);

  /** Reads the research file; only the newest request may report. A definition with nothing kept yet reads as empty. */
  const load = useCallback(async (id: string) => {
    const sequence = ++loadSequence.current;
    loader.current?.abort();
    const controller = new AbortController();
    loader.current = controller;
    try {
      const next = await getStrategyBuilderResearch(id, undefined, { signal: controller.signal });
      if (sequence !== loadSequence.current) return;
      setFile(next);
      setLoadedFor(id);
      setLoadError(null);
    } catch (error) {
      if (sequence !== loadSequence.current || controller.signal.aborted || isAbortError(error)) return;
      setFile(null);
      setLoadedFor(id);
      setLoadError(isApiError(error) && error.status === 404
        ? "No research is kept for this definition yet."
        : describeBuilderError(error, "read", "The retained research could not be loaded."));
    }
  }, []);

  // A save moves the revision, and opening another definition moves both: either way, read again.
  useEffect(() => {
    if (!definitionId) {
      loadSequence.current += 1;
      loader.current?.abort();
      setFile(null);
      setLoadedFor(null);
      setLoadError(null);
      setNotice(null);
      return;
    }
    void load(definitionId);
  }, [definitionId, load, revision]);

  useEffect(() => () => loader.current?.abort(), []);

  // The form starts from the thesis on record, and again whenever a newer one is recorded.
  // Until this definition's file has loaded the form is blank, so another definition's thesis is never left in it.
  const thesisSequence = file?.definitionId === definitionId ? file?.thesis?.sequence ?? 0 : null;
  useEffect(() => {
    setThesisForm(createThesisForm(thesisSequence === null ? undefined : file?.thesis?.thesis));
    setThesisErrors({});
    // eslint-disable-next-line react-hooks/exhaustive-deps -- keyed on the recorded version, not the object.
  }, [definitionId, thesisSequence]);

  const updateThesisForm = useCallback((patch: Partial<ThesisForm>) => {
    setThesisForm((current) => ({ ...current, ...patch }));
  }, []);

  const waitingReason = busy !== null ? "Wait for the current request to finish." : null;
  const noteProblem = noteError(note);
  const blockers = useMemo(() => Object.fromEntries(EVIDENCE_KINDS.map((kind) => [kind, recordBlocker(kind, {
    dirty,
    sharedBlocker: studies.sharedBlocker,
    sweepBlocker: studies.sweepPlan.blocker,
    walkForwardBlocker: studies.walkForwardPlan.blocker,
    slippageError: studies.slippagePlan.error,
    toleranceError: studies.tolerancePlan.error,
    sourceError: studies.sourcePlan.error,
    noteError: noteProblem
  })])) as Record<StrategyBuilderEvidenceKind, string | null>, [
    dirty, noteProblem, studies.sharedBlocker, studies.slippagePlan.error, studies.sweepPlan.blocker, studies.tolerancePlan.error, studies.sourcePlan.error,
    studies.walkForwardPlan.blocker
  ]);

  /** Runs one write as the builder's request in flight, reports how it ended, and reads the file again. */
  const write = useCallback((
    activity: EvidenceActivity,
    id: string,
    send: (signal: AbortSignal | undefined) => Promise<StrategyBuilderEvidenceResult>,
    succeeded: (result: StrategyBuilderEvidenceResult) => string,
    fallback: string
  ) => {
    setActive(activity);
    void runStudy(async (signal) => {
      setNotice(null);
      try {
        const result = await send(signal);
        if (signal?.aborted) return;
        setNotice(result.status === "Recorded"
          ? { tone: "success", text: succeeded(result) }
          : { tone: result.status === "RevisionConflict" ? "warning" : "danger", text: result.error ?? fallback });
        if (result.status === "Recorded" && activity !== "thesis" && !activity.startsWith("reproduce:")) setNote("");
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setNotice({ tone: "danger", text: describeBuilderError(error, "manage", fallback) });
      }
      await load(id);
    }).finally(() => setActive(null));
  }, [load, runStudy]);

  /** The thesis can be saved only once the form holds this definition's own thesis (or its absence). */
  const thesisReady = definitionId !== null && loadedFor === definitionId && file?.definitionId === definitionId;
  const thesisBlocker = waitingReason ?? (thesisReady ? null : "Wait for this definition's research to load.");
  const saveThesis = useCallback(() => {
    if (!definitionId || busy !== null || !thesisReady) return;
    const plan = planThesis(thesisForm);
    setThesisErrors(plan.errors);
    if (!plan.ok) return;
    write("thesis", definitionId, (signal) => saveStrategyBuilderThesis(definitionId, plan.thesis, { signal }),
      (result) => `Thesis recorded as version ${result.thesis?.sequence ?? "new"}.`, "The thesis could not be recorded.");
  }, [busy, definitionId, thesisForm, thesisReady, write]);

  const record = useCallback((kind: StrategyBuilderEvidenceKind) => {
    if (!definitionId || !revision || blockers[kind]) return;
    const backtest = checkedBacktestRequest();
    const request = backtest && buildRecordEvidenceRequest(kind, revision, backtest, {
      ranges: studies.parameterPlan.ranges,
      sweepObjective: studies.sweepObjective,
      priorTrials: studies.priorTrials,
      walkForwardSettings: studies.walkForwardPlan.settings,
      walkForwardObjective: studies.walkForwardObjective,
      slippageLevels: studies.slippagePlan.levels,
      sources: studies.sourcePlan.sources,
      priceToleranceBasisPoints: studies.tolerancePlan.basisPoints
    }, note);
    if (!request) {
      setNotice({ tone: "danger", text: STUDY_SETTINGS_INVALID });
      return;
    }
    const label = evidenceKindLabel(kind);
    write(kind, definitionId, (signal) => recordStrategyBuilderEvidence(definitionId, request, { signal }),
      () => `${label} recorded for the saved revision.`, `The ${label.toLowerCase()} could not be recorded.`);
  }, [
    blockers, checkedBacktestRequest, definitionId, note, revision, studies.parameterPlan.ranges, studies.priorTrials,
    studies.slippagePlan.levels, studies.sweepObjective, studies.sourcePlan.sources, studies.tolerancePlan.basisPoints, studies.walkForwardObjective,
    studies.walkForwardPlan.settings, write
  ]);

  const reproduce = useCallback((evidenceId: string) => {
    if (!definitionId || busy !== null) return;
    write(`reproduce:${evidenceId}`, definitionId, (signal) => reproduceStrategyBuilderEvidence(definitionId, evidenceId, { signal }),
      (result) => result.check?.outcome === "Reproduced"
        ? "Run again: the result is the same."
        : result.check?.outcome === "Diverged"
          ? "Run again: the result is different. The review now reports the backtest as stale."
          : "The backtest could not be run again.",
      "The backtest could not be run again.");
  }, [busy, definitionId, write]);

  /** Reads the file again after something outside this hook added to it. */
  const refresh = useCallback(() => {
    if (definitionId) void load(definitionId);
  }, [definitionId, load]);

  const current = definitionId !== null && loadedFor === definitionId;
  return {
    /** Null until a definition is saved. */
    definitionId,
    revision,
    file: current ? file : null,
    loading: definitionId !== null && !current,
    loadError: current ? loadError : null,
    thesisForm, updateThesisForm, thesisErrors, saveThesis, thesisBlocker,
    note, setNote, noteError: noteProblem,
    blockers, waitingReason,
    sourcePlan: studies.sourcePlan, sourceTolerance: studies.tolerancePlan.basisPoints,
    /** The evidence write in flight, if any. */
    active: busy === "studying" ? active : null,
    notice,
    record, reproduce, refresh
  };
}

export type StrategyBuilderEvidenceState = ReturnType<typeof useStrategyBuilderEvidence>;
