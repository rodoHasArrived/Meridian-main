// State and commands for the Strategy Builder's research studies. Each study reuses the backtest
// settings already entered and runs as the builder's one request in flight; decisions live in
// the studies view-model.
import { useCallback, useMemo, useState } from "react";
import { runStrategyBuilderCostSensitivity, runStrategyBuilderSweep, runStrategyBuilderWalkForward } from "@/lib/api";
import { isAbortError } from "@/lib/api-errors";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderCostSensitivityResponse,
  StrategyBuilderObjective,
  StrategyBuilderSweepResponse,
  StrategyBuilderWalkForwardResponse
} from "@/types";
import { STUDY_SETTINGS_INVALID } from "@/screens/strategy-builder-screen.copy";
import type { StrategyBuilderState } from "@/screens/strategy-builder-screen.state";
import { describeBuilderError } from "@/screens/strategy-builder-screen.view-model";
import {
  createParameterRangeDraft,
  createWalkForwardForm,
  DEFAULT_OBJECTIVE,
  DEFAULT_SLIPPAGE_LEVELS,
  parsePriorTrials,
  parseSlippageLevels,
  planParameterRanges,
  planSweep,
  planWalkForward,
  type ParameterRangeDraft,
  type ParameterRangeDrafts,
  type WalkForwardForm
} from "@/screens/strategy-builder-studies.view-model";

export type StudyKind = "sweep" | "walkForward" | "costSensitivity";

interface StudyOutcome<T> {
  /** Fingerprint of the definition the study ran on. */
  fingerprint: string;
  response: T;
}

interface StudySlot<T> {
  outcome: StudyOutcome<T> | null;
  /** Why the request failed, or why it was not sent. */
  error: string | null;
}

const EMPTY_SLOT = { outcome: null, error: null };

function viewSlot<T>(
  slot: StudySlot<T>,
  fingerprint: string
) {
  return {
    result: slot.outcome?.response ?? null,
    /** The definition changed after `result` was produced. */
    stale: slot.outcome !== null && slot.outcome.fingerprint !== fingerprint,
    error: slot.error
  };
}

type BuilderSeam = Pick<StrategyBuilderState, "definition" | "fingerprint" | "backtestForm" | "busy" | "summary" | "checkedBacktestRequest" | "runStudy">;

export function useStrategyBuilderStudies(builder: BuilderSeam) {
  const { definition, fingerprint, backtestForm, busy, summary, checkedBacktestRequest, runStudy } = builder;

  const [rangeDrafts, setRangeDrafts] = useState<ParameterRangeDrafts>({});
  const [sweepObjective, setSweepObjective] = useState<StrategyBuilderObjective>(DEFAULT_OBJECTIVE);
  /** Runs already tried on this data before the sweep, as typed; blank means none. */
  const [priorTrialsText, setPriorTrialsText] = useState("");
  const [walkForwardForm, setWalkForwardForm] = useState<WalkForwardForm>(createWalkForwardForm);
  const [walkForwardObjective, setWalkForwardObjective] = useState<StrategyBuilderObjective>(DEFAULT_OBJECTIVE);
  const [slippageLevels, setSlippageLevels] = useState(DEFAULT_SLIPPAGE_LEVELS);

  const [active, setActive] = useState<StudyKind | null>(null);
  const [sweep, setSweep] = useState<StudySlot<StrategyBuilderSweepResponse>>(EMPTY_SLOT);
  const [walkForward, setWalkForward] = useState<StudySlot<StrategyBuilderWalkForwardResponse>>(EMPTY_SLOT);
  const [costSensitivity, setCostSensitivity] = useState<StudySlot<StrategyBuilderCostSensitivityResponse>>(EMPTY_SLOT);

  const parameterPlan = useMemo(() => planParameterRanges(definition, rangeDrafts), [definition, rangeDrafts]);
  const priorTrials = useMemo(() => parsePriorTrials(priorTrialsText), [priorTrialsText]);
  const sweepPlan = useMemo(() => planSweep(parameterPlan, priorTrials.error), [parameterPlan, priorTrials.error]);
  const walkForwardPlan = useMemo(
    () => planWalkForward(walkForwardForm, backtestForm.from, backtestForm.to, parameterPlan),
    [backtestForm.from, backtestForm.to, parameterPlan, walkForwardForm]
  );
  const slippagePlan = useMemo(() => parseSlippageLevels(slippageLevels), [slippageLevels]);

  const updateRangeDraft = useCallback((name: string, patch: Partial<ParameterRangeDraft>) => {
    setRangeDrafts((current) => ({ ...current, [name]: { ...(current[name] ?? createParameterRangeDraft()), ...patch } }));
  }, []);

  const updateWalkForwardForm = useCallback((patch: Partial<WalkForwardForm>) => {
    setWalkForwardForm((current) => ({ ...current, ...patch }));
  }, []);

  /** Why no study can start right now, whichever one it is; each adds what is wrong with its own inputs. */
  const sharedBlocker = busy === "studying" ? "A study is running."
    : busy !== null ? "Wait for the current request to finish."
    : summary.checking ? "Wait for the definition to be checked."
    : !summary.runnable ? "The definition is not runnable. Fix its errors first."
    : null;

  const start = useCallback(<T,>(
    kind: StudyKind,
    setSlot: (slot: StudySlot<T>) => void,
    send: (backtest: StrategyBuilderBacktestRequest, signal: AbortSignal | undefined) => Promise<T>,
    fallback: string
  ) => {
    const backtest = checkedBacktestRequest();
    if (!backtest) {
      setSlot({ outcome: null, error: STUDY_SETTINGS_INVALID });
      return;
    }
    const submitted = fingerprint;
    setActive(kind);
    void runStudy(async (signal) => {
      setSlot(EMPTY_SLOT);
      try {
        const response = await send(backtest, signal);
        if (!signal?.aborted) setSlot({ outcome: { fingerprint: submitted, response }, error: null });
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setSlot({ outcome: null, error: describeBuilderError(error, "manage", fallback) });
      }
    }).finally(() => setActive(null));
  }, [checkedBacktestRequest, fingerprint, runStudy]);

  const runSweep = useCallback(() => {
    if (sharedBlocker || sweepPlan.blocker) return;
    start(
      "sweep",
      setSweep,
      (backtest, signal) => runStrategyBuilderSweep({
        backtest,
        parameters: parameterPlan.ranges,
        objective: sweepObjective,
        ...(priorTrials.value > 0 ? { priorTrials: priorTrials.value } : {})
      }, { signal }),
      "The sweep could not be run."
    );
  }, [parameterPlan.ranges, priorTrials.value, sharedBlocker, start, sweepObjective, sweepPlan.blocker]);

  const runWalkForward = useCallback(() => {
    const settings = walkForwardPlan.settings;
    if (sharedBlocker || walkForwardPlan.blocker || !settings) return;
    start(
      "walkForward",
      setWalkForward,
      (backtest, signal) => runStrategyBuilderWalkForward(
        { backtest, parameters: parameterPlan.ranges, ...settings, objective: walkForwardObjective },
        { signal }
      ),
      "The walk-forward study could not be run."
    );
  }, [parameterPlan.ranges, sharedBlocker, start, walkForwardObjective, walkForwardPlan.blocker, walkForwardPlan.settings]);

  const runCostSensitivity = useCallback(() => {
    if (sharedBlocker || slippagePlan.error) return;
    start(
      "costSensitivity",
      setCostSensitivity,
      (backtest, signal) => runStrategyBuilderCostSensitivity({ backtest, slippageBasisPoints: slippagePlan.levels }, { signal }),
      "The cost sensitivity study could not be run."
    );
  }, [sharedBlocker, slippagePlan.error, slippagePlan.levels, start]);

  return {
    parameterNames: Object.keys(definition.parameters),
    parameterDefaults: definition.parameters,
    rangeDrafts, updateRangeDraft, parameterPlan,
    sweepObjective, setSweepObjective, sweepPlan,
    priorTrialsText, setPriorTrialsText, priorTrialsError: priorTrials.error, priorTrials: priorTrials.value,
    walkForwardForm, updateWalkForwardForm, walkForwardObjective, setWalkForwardObjective, walkForwardPlan,
    slippageLevels, setSlippageLevels, slippagePlan,
    sharedBlocker,
    /** The study in flight, if any. */
    running: busy === "studying" ? active : null,
    sweep: viewSlot(sweep, fingerprint),
    walkForward: viewSlot(walkForward, fingerprint),
    costSensitivity: viewSlot(costSensitivity, fingerprint),
    runSweep, runWalkForward, runCostSensitivity
  };
}

export type StrategyBuilderStudiesState = ReturnType<typeof useStrategyBuilderStudies>;
