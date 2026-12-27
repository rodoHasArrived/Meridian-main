// State and commands for the Strategy Builder's research studies. Each study reuses the backtest
// settings already entered and runs as the builder's one request in flight; decisions live in
// the studies view-model.
import { useCallback, useMemo, useState } from "react";
import {
  getStrategyBuilderDefinition,
  runStrategyBuilderCombination,
  runStrategyBuilderCostSensitivity,
  runStrategyBuilderDecisiveDays,
  runStrategyBuilderPeriods,
  runStrategyBuilderPlacebo,
  runStrategyBuilderProviderSensitivity,
  runStrategyBuilderSweep,
  runStrategyBuilderWalkForward
} from "@/lib/api";
import { isAbortError } from "@/lib/api-errors";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderCombinationResponse,
  StrategyBuilderCostSensitivityResponse,
  StrategyBuilderDecisiveDaysResponse,
  StrategyBuilderObjective,
  StrategyBuilderPeriodLength,
  StrategyBuilderPeriodResponse,
  StrategyBuilderPlaceboResponse,
  StrategyBuilderProviderSensitivityResponse,
  StrategyBuilderSweepResponse,
  StrategyBuilderWalkForwardRequest,
  StrategyBuilderWalkForwardResponse
} from "@/types";
import { STUDY_SETTINGS_INVALID } from "@/screens/strategy-builder-screen.copy";
import type { StrategyBuilderState } from "@/screens/strategy-builder-screen.state";
import { describeBuilderError, studyBacktestForm } from "@/screens/strategy-builder-screen.view-model";
import { useStrategyBuilderTrialCount } from "@/screens/strategy-builder-trial-count";
import {
  buildCombinationRequest,
  MAX_SLEEVES,
  planCombination,
  type SleeveDraft
} from "@/screens/strategy-builder-portfolio-studies.view-model";
import { DEFAULT_PLACEBO_DRAWS, DEFAULT_PLACEBO_SEED, parsePlaceboDraws, parsePlaceboSeed } from "@/screens/strategy-builder-placebo-study.view-model";
import { DEFAULT_PRICE_TOLERANCE_BASIS_POINTS, parsePriceTolerance, planSources } from "@/screens/strategy-builder-source-study.view-model";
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

export type StudyKind = "sweep" | "walkForward" | "costSensitivity" | "providerSensitivity" | "decisiveDays" | "periods" | "combination" | "placebo";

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

type BuilderSeam = Pick<StrategyBuilderState, "definition" | "fingerprint" | "backtestForm" | "busy" | "summary" | "checkedBacktestRequest" | "runStudy" | "saved"> & Partial<Pick<StrategyBuilderState, "identity">>;

export function useStrategyBuilderStudies(builder: BuilderSeam) {
  const { definition, fingerprint, backtestForm, busy, summary, checkedBacktestRequest, runStudy, saved } = builder;
  /** The saved definition these runs are variants of; null while the definition is unsaved. */
  const countedDefinitionId = builder.identity?.definitionId ?? null;

  const [rangeDrafts, setRangeDrafts] = useState<ParameterRangeDrafts>({});
  const [sweepObjective, setSweepObjective] = useState<StrategyBuilderObjective>(DEFAULT_OBJECTIVE);
  /** Runs already tried on this data before the sweep, as typed; blank means none. */
  const [priorTrialsText, setPriorTrialsText] = useState("");
  const [walkForwardForm, setWalkForwardForm] = useState<WalkForwardForm>(createWalkForwardForm);
  const [walkForwardObjective, setWalkForwardObjective] = useState<StrategyBuilderObjective>(DEFAULT_OBJECTIVE);
  const [slippageLevels, setSlippageLevels] = useState(DEFAULT_SLIPPAGE_LEVELS);
  const [sourceText, setSourceText] = useState<string | null>(null);
  const sourcePlan = useMemo(() => planSources(sourceText), [sourceText]);
  const [toleranceText, setToleranceText] = useState(DEFAULT_PRICE_TOLERANCE_BASIS_POINTS);
  const [periodLength, setPeriodLength] = useState<StrategyBuilderPeriodLength>("Year");
  /** Capital for the editor's definition in a combination, as typed; blank means the backtest's starting cash. */
  const [ownCapitalText, setOwnCapitalText] = useState<string | null>(null);
  const [sleeveDrafts, setSleeveDrafts] = useState<SleeveDraft[]>([]);
  const [nextSleeveKey, setNextSleeveKey] = useState(1);
  const [placeboDrawsText, setPlaceboDrawsText] = useState(DEFAULT_PLACEBO_DRAWS);
  const [placeboSeedText, setPlaceboSeedText] = useState(DEFAULT_PLACEBO_SEED);

  const [active, setActive] = useState<StudyKind | null>(null);
  const [sweep, setSweep] = useState<StudySlot<StrategyBuilderSweepResponse>>(EMPTY_SLOT);
  const [walkForward, setWalkForward] = useState<StudySlot<StrategyBuilderWalkForwardResponse>>(EMPTY_SLOT);
  const [costSensitivity, setCostSensitivity] = useState<StudySlot<StrategyBuilderCostSensitivityResponse>>(EMPTY_SLOT);
  const [providerSensitivity, setProviderSensitivity] = useState<StudySlot<StrategyBuilderProviderSensitivityResponse>>(EMPTY_SLOT);
  const [decisiveDays, setDecisiveDays] = useState<StudySlot<StrategyBuilderDecisiveDaysResponse>>(EMPTY_SLOT);
  /** The two sources of the last disputed-day test, the one it started from first. */
  const [decisivePair, setDecisivePair] = useState<readonly [string, string] | null>(null);
  const [periods, setPeriods] = useState<StudySlot<StrategyBuilderPeriodResponse>>(EMPTY_SLOT);
  const [combination, setCombination] = useState<StudySlot<StrategyBuilderCombinationResponse>>(EMPTY_SLOT);
  const [placebo, setPlacebo] = useState<StudySlot<StrategyBuilderPlaceboResponse>>(EMPTY_SLOT);

  const parameterPlan = useMemo(() => planParameterRanges(definition, rangeDrafts), [definition, rangeDrafts]);
  const priorTrials = useMemo(() => parsePriorTrials(priorTrialsText), [priorTrialsText]);
  const sweepPlan = useMemo(() => planSweep(parameterPlan, priorTrials.error), [parameterPlan, priorTrials.error]);
  const walkForwardPlan = useMemo(
    () => planWalkForward(walkForwardForm, backtestForm.from, backtestForm.to, parameterPlan),
    [backtestForm.from, backtestForm.to, parameterPlan, walkForwardForm]
  );
  const slippagePlan = useMemo(() => parseSlippageLevels(slippageLevels), [slippageLevels]);
  const tolerancePlan = useMemo(() => parsePriceTolerance(toleranceText), [toleranceText]);
  const placeboDraws = useMemo(() => parsePlaceboDraws(placeboDrawsText), [placeboDrawsText]);
  const placeboSeed = useMemo(() => parsePlaceboSeed(placeboSeedText), [placeboSeedText]);
  const ownCapital = ownCapitalText ?? backtestForm.initialCash;
  const combinationPlan = useMemo(
    () => planCombination(definition, ownCapital, sleeveDrafts, saved),
    [definition, ownCapital, saved, sleeveDrafts]
  );

  /**
   * The backtest settings these studies reuse: window, cash, costs and corporate actions. The
   * benchmark is not one of them, so changing it alone leaves every study result current.
   */
  const settingsKey = useMemo(() => JSON.stringify(studyBacktestForm(backtestForm)), [backtestForm]);
  const walkInputs = JSON.stringify([settingsKey, rangeDrafts, walkForwardForm, walkForwardObjective]);
  /** A source comparison is stale once the sources, tolerance or settings change. */
  const providerInputs = JSON.stringify([sourceText, toleranceText.trim(), settingsKey]);
  /** A period study is stale once the period or the settings change. */
  const periodInputs = periodLength + settingsKey;
  /** A combination is stale once a sleeve, its capital or the settings change. */
  const combinationInputs = useMemo(() => JSON.stringify(combinationPlan.sleeves) + settingsKey, [combinationPlan.sleeves, settingsKey]);
  /** A placebo comparison is stale once the draws, the seed or the settings change. */
  const placeboInputs = JSON.stringify([placeboDraws.value, placeboSeed.value, settingsKey]);

  const addSleeve = useCallback(() => {
    setSleeveDrafts((current) => (current.length + 1 >= MAX_SLEEVES
      ? current
      : [...current, { key: nextSleeveKey, definitionId: "", capital: ownCapital }]));
    setNextSleeveKey((key) => key + 1);
  }, [nextSleeveKey, ownCapital]);

  const updateSleeve = useCallback((key: number, patch: Partial<Omit<SleeveDraft, "key">>) => {
    setSleeveDrafts((current) => current.map((draft) => (draft.key === key ? { ...draft, ...patch } : draft)));
  }, []);

  const removeSleeve = useCallback((key: number) => {
    setSleeveDrafts((current) => current.filter((draft) => draft.key !== key));
  }, []);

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
    fallback: string,
    /** What else the result depends on besides the definition, so a change to it marks the result stale. */
    inputs = ""
  ) => {
    const backtest = checkedBacktestRequest();
    if (!backtest) {
      setSlot({ outcome: null, error: STUDY_SETTINGS_INVALID });
      return;
    }
    const submitted = fingerprint + inputs;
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
      }, { signal, countFor: countedDefinitionId }),
      "The sweep could not be run."
    );
  }, [countedDefinitionId, parameterPlan.ranges, priorTrials.value, sharedBlocker, start, sweepObjective, sweepPlan.blocker]);

  /** The walk-forward study as entered. The page's own run and a background run send the same one. */
  const walkForwardRequest = useCallback(
    (backtest: StrategyBuilderBacktestRequest, settings: NonNullable<ReturnType<typeof planWalkForward>["settings"]>): StrategyBuilderWalkForwardRequest =>
      ({ backtest, parameters: parameterPlan.ranges, ...settings, objective: walkForwardObjective }),
    [parameterPlan.ranges, walkForwardObjective]
  );

  /** The study for a background run, or null while it cannot run. Leaves this page's own study and busy state alone. */
  const prepareBackgroundWalkForward = useCallback(() => {
    if (sharedBlocker || walkForwardPlan.blocker || !walkForwardPlan.settings) return null;
    const backtest = checkedBacktestRequest();
    if (!backtest) {
      setWalkForward({ outcome: null, error: STUDY_SETTINGS_INVALID });
      return null;
    }
    return walkForwardRequest(backtest, walkForwardPlan.settings);
  }, [checkedBacktestRequest, sharedBlocker, walkForwardPlan.blocker, walkForwardPlan.settings, walkForwardRequest]);

  const runWalkForward = useCallback(() => {
    if (sharedBlocker || walkForwardPlan.blocker || !walkForwardPlan.settings) return;
    const settings = walkForwardPlan.settings;
    start(
      "walkForward",
      setWalkForward,
      (backtest, signal) => runStrategyBuilderWalkForward(walkForwardRequest(backtest, settings), { signal }),
      "The walk-forward study could not be run.",
      walkInputs
    );
  }, [sharedBlocker, start, walkForwardPlan.blocker, walkForwardPlan.settings, walkForwardRequest, walkInputs]);

  const runCostSensitivity = useCallback(() => {
    if (sharedBlocker || slippagePlan.error) return;
    start(
      "costSensitivity",
      setCostSensitivity,
      (backtest, signal) => runStrategyBuilderCostSensitivity({ backtest, slippageBasisPoints: slippagePlan.levels }, { signal }),
      "The cost sensitivity study could not be run."
    );
  }, [sharedBlocker, slippagePlan.error, slippagePlan.levels, start]);

  const runProviderSensitivity = useCallback(() => {
    const priceToleranceBasisPoints = tolerancePlan.basisPoints;
    if (sharedBlocker || sourcePlan.error || priceToleranceBasisPoints === null) return;
    start(
      "providerSensitivity",
      setProviderSensitivity,
      (backtest, signal) => {
        // A disputed-day test explains one comparison; a new comparison replaces both.
        setDecisiveDays(EMPTY_SLOT);
        return runStrategyBuilderProviderSensitivity({ backtest, priceToleranceBasisPoints, ...(sourcePlan.sources && { sources: sourcePlan.sources }) }, { signal });
      },
      "The source comparison could not be run.",
      providerInputs
    );
  }, [providerInputs, sharedBlocker, sourcePlan, start, tolerancePlan.basisPoints]);

  const runDecisiveDays = useCallback((baseSource: string, otherSource: string) => {
    const priceToleranceBasisPoints = tolerancePlan.basisPoints;
    if (sharedBlocker || priceToleranceBasisPoints === null) return;
    setDecisivePair([baseSource, otherSource]);
    start(
      "decisiveDays",
      setDecisiveDays,
      (backtest, signal) => runStrategyBuilderDecisiveDays({ backtest, baseSource, otherSource, priceToleranceBasisPoints }, { signal }),
      "The disputed days could not be tested.",
      providerInputs
    );
  }, [providerInputs, sharedBlocker, start, tolerancePlan.basisPoints]);

  const runPeriods = useCallback(() => {
    if (sharedBlocker) return;
    start(
      "periods",
      setPeriods,
      (backtest, signal) => runStrategyBuilderPeriods({ backtest, period: periodLength }, { signal }),
      "The period study could not be run.",
      periodInputs
    );
  }, [periodInputs, periodLength, sharedBlocker, start]);

  const runCombination = useCallback(() => {
    if (sharedBlocker || combinationPlan.blocker) return;
    start(
      "combination",
      setCombination,
      async (backtest, signal) => {
        // The saved definitions are read when the study runs, so it combines what is stored now.
        const definitions = new Map<string, Awaited<ReturnType<typeof getStrategyBuilderDefinition>>["definition"]>();
        for (const sleeve of combinationPlan.sleeves) {
          if (sleeve.definitionId === null || definitions.has(sleeve.definitionId)) continue;
          const stored = await getStrategyBuilderDefinition(sleeve.definitionId, { signal });
          if (stored?.definition) definitions.set(sleeve.definitionId, stored.definition);
        }
        return runStrategyBuilderCombination(buildCombinationRequest(backtest, combinationPlan, definitions), { signal });
      },
      "The combination could not be run.",
      combinationInputs
    );
  }, [combinationInputs, combinationPlan, sharedBlocker, start]);

  const runPlacebo = useCallback(() => {
    const draws = placeboDraws.value;
    const seed = placeboSeed.value;
    if (sharedBlocker || draws === null || seed === null) return;
    start(
      "placebo",
      setPlacebo,
      (backtest, signal) => runStrategyBuilderPlacebo({ backtest, draws, seed }, { signal }),
      "The placebo comparison could not be run.",
      placeboInputs
    );
  }, [placeboDraws.value, placeboInputs, placeboSeed.value, sharedBlocker, start]);

  // Read again whenever a command starts or finishes: a backtest or a sweep may have added variants.
  const trialCount = useStrategyBuilderTrialCount(countedDefinitionId, busy ?? "idle");

  return {
    trialCount,
    /** The saved definition sweeps are counted and kept for; null while the definition is unsaved. */
    countedDefinitionId,
    walkScope: {
      from: backtestForm.from, to: backtestForm.to, sealed: Boolean(backtestForm.workingSetId?.trim()),
      hasRules: definition.rules.length > 0
    },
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
    walkForward: viewSlot(walkForward, fingerprint + walkInputs),
    costSensitivity: viewSlot(costSensitivity, fingerprint),
    toleranceText, setToleranceText, tolerancePlan, sourceText, setSourceText, sourcePlan,
    providerSensitivity: viewSlot(providerSensitivity, fingerprint + providerInputs),
    decisiveDays: { ...viewSlot(decisiveDays, fingerprint + providerInputs), pair: decisivePair },
    periodLength, setPeriodLength,
    periods: viewSlot(periods, fingerprint + periodInputs),
    savedDefinitions: saved,
    ownCapital, setOwnCapital: setOwnCapitalText,
    sleeveDrafts, addSleeve, updateSleeve, removeSleeve, combinationPlan,
    combination: viewSlot(combination, fingerprint + combinationInputs),
    placeboDrawsText, setPlaceboDrawsText, placeboDraws, placeboSeedText, setPlaceboSeedText, placeboSeed,
    placebo: viewSlot(placebo, fingerprint + placeboInputs),
    runSweep, runWalkForward, prepareBackgroundWalkForward, runCostSensitivity, runProviderSensitivity, runDecisiveDays, runPeriods, runCombination, runPlacebo
  };
}

export type StrategyBuilderStudiesState = ReturnType<typeof useStrategyBuilderStudies>;
