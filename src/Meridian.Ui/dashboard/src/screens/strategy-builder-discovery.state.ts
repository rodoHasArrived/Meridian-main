// State and commands for the Strategy Builder's discovery panel: the screen form, its result,
// a comparison of ticked candidates, saved screens and research populations. Screening and
// comparing need strategy view permission; saving, freezing and backtesting a population need
// manage, and the service answers 403 otherwise. Nothing here places or stages an order.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useLocation } from "react-router-dom";
import {
  checkStrategyBuilderDiscoverySourceStability,
  checkStrategyBuilderPopulationReadiness,
  compareStrategyBuilderDiscoveryCandidates,
  createStrategyBuilderPopulation,
  deleteStrategyBuilderDiscoverySavedScreen,
  getStrategyBuilderDiscoveryPortfolioContext,
  getStrategyBuilderDiscoverySavedScreens,
  getStrategyBuilderPopulations,
  reviewStrategyBuilderDiscoveryScreenRuns,
  runStrategyBuilderDiscoveryScreen,
  runStrategyBuilderDiscoverySavedScreen,
  saveStrategyBuilderDiscoveryScreen,
  scanStrategyBuilderPopulation,
  setStrategyBuilderDiscoveryMonitor
} from "@/lib/api";
import { isApiError } from "@/lib/api-errors";
import { utcToday } from "@/lib/local-date";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderDiscoveryCompareResponse,
  StrategyBuilderDiscoveryPortfolioResponse,
  StrategyBuilderDiscoveryRequest,
  StrategyBuilderDiscoveryResponse,
  StrategyBuilderDiscoverySavedRun,
  StrategyBuilderDiscoverySavedScreen,
  StrategyBuilderDiscoveryStabilityResponse,
  StrategyBuilderPopulationReadinessResponse,
  StrategyBuilderPopulationScanResponse,
  StrategyBuilderResearchPopulation
} from "@/types";
import { describeBuilderError } from "@/screens/strategy-builder-screen.view-model";
import {
  comparedFundamentals,
  createCriterionDraft,
  createDiscoveryForm,
  createRankDraft,
  MAX_COMPARED,
  planDiscovery,
  planIssuerLimit,
  type CriterionDraft,
  type DiscoveryForm,
  type RankDraft
} from "@/screens/strategy-builder-discovery.view-model";
import { planWarmupBars } from "@/screens/strategy-builder-population-readiness";

export type DiscoveryActivity = "screening" | "comparing" | "checking-sources" | "relating-holdings" | "saving" | "running" | "monitoring" | "reviewing" | "freezing" | "backtesting" | "checking-readiness" | "deleting";

export interface DiscoveryNotice {
  tone: "success" | "info" | "danger";
  text: string;
}

export interface DiscoverySeam {
  /** The backtest the builder's settings describe, or null after marking what is wrong with them. */
  checkedBacktestRequest: () => StrategyBuilderBacktestRequest | null;
  /** Puts symbols into the universe scan's list. */
  listInUniverseScan: (symbols: string[]) => void;
}

export function useStrategyBuilderDiscovery(seam: DiscoverySeam) {
  const { checkedBacktestRequest, listInUniverseScan } = seam;
  const [form, setForm] = useState<DiscoveryForm>(() => createDiscoveryForm(utcToday()));
  const [activity, setActivity] = useState<DiscoveryActivity | null>(null);
  const [notice, setNotice] = useState<DiscoveryNotice | null>(null);
  const [result, setResult] = useState<StrategyBuilderDiscoveryResponse | null>(null);
  /** The request behind `result`: what Save and Freeze keep, so they keep what was seen. */
  const [resultRequest, setResultRequest] = useState<StrategyBuilderDiscoveryRequest | null>(null);
  const [selected, setSelected] = useState<string[]>([]);
  const [comparison, setComparison] = useState<StrategyBuilderDiscoveryCompareResponse | null>(null);
  const [savedScreens, setSavedScreens] = useState<StrategyBuilderDiscoverySavedScreen[] | null>(null);
  const [savedRun, setSavedRun] = useState<StrategyBuilderDiscoverySavedRun | null>(null);
  const [populations, setPopulations] = useState<StrategyBuilderResearchPopulation[] | null>(null);
  const [populationScan, setPopulationScan] = useState<StrategyBuilderPopulationScanResponse | null>(null);
  const [checked, setChecked] = useState<{
    response: StrategyBuilderPopulationReadinessResponse;
    settings: DiscoverySeam["checkedBacktestRequest"];
    warmup: string;
  } | null>(null);
  /** Bars a readiness check requires before the backtest window; blank for none. */
  const [warmupBars, setWarmupBars] = useState("");
  // The builder memoizes the request callback on the form and strategy definition.
  // Keep the original inputs with the response, even if a previous check finishes late.
  const readiness = checked?.settings === checkedBacktestRequest && checked.warmup === warmupBars ? checked.response : null;
  const [listError, setListError] = useState<string | null>(null);
  const [stability, setStability] = useState<StrategyBuilderDiscoveryStabilityResponse | null>(null);
  const [sourceOptions, setSourceOptions] = useState<string[]>([]);
  const [selectedSources, setSelectedSources] = useState<string[]>([]);
  const [portfolio, setPortfolio] = useState<StrategyBuilderDiscoveryPortfolioResponse | null>(null);
  /** Issuer limit as a percentage of gross exposure; blank for none. */
  const [issuerLimit, setIssuerLimit] = useState("");
  const [flagHeld, setFlagHeld] = useState(false);
  /** Freeze with a source cross-check kept on the population. */
  const [crossCheckOnFreeze, setCrossCheckOnFreeze] = useState(false);

  const plan = useMemo(() => planDiscovery(form), [form]);

  const { hash, key } = useLocation();
  const reviewNavigation = hash === "#discovery-saved-screens" ? key : null;
  const listVersion = useRef(0);
  const refreshLists = useCallback(async () => {
    const version = ++listVersion.current;
    try {
      const [screens, frozen] = await Promise.all([getStrategyBuilderDiscoverySavedScreens(), getStrategyBuilderPopulations()]);
      if (version !== listVersion.current) return;
      setSavedScreens(screens);
      setPopulations(frozen);
      setListError(null);
    } catch (error) {
      if (version !== listVersion.current) return;
      setListError(describeBuilderError(error, "read", "Saved screens and populations could not be loaded."));
    }
  }, []);

  useEffect(() => {
    void refreshLists();
  }, [refreshLists, reviewNavigation]);

  const run = useCallback(async (kind: DiscoveryActivity, task: () => Promise<void>, failure: string) => {
    setActivity(kind);
    setNotice(null);
    try {
      await task();
    } catch (error) {
      const reads: DiscoveryActivity[] = ["screening", "comparing", "checking-sources", "relating-holdings", "checking-readiness"];
      setNotice({
        tone: "danger",
        text: kind === "relating-holdings" && isApiError(error) && error.status === 403
          ? "Holdings are trade data: your role needs permission to view trades to relate candidates to them."
          : describeBuilderError(error, reads.includes(kind) ? "read" : "manage", failure)
      });
    } finally {
      setActivity(null);
    }
  }, []);

  const update = useCallback((patch: Partial<DiscoveryForm>) => setForm((current) => ({ ...current, ...patch })), []);
  const updateCriterion = useCallback((index: number, patch: Partial<CriterionDraft>) => {
    setForm((current) => ({ ...current, criteria: current.criteria.map((row, position) => (position === index ? { ...row, ...patch } : row)) }));
  }, []);
  const addCriterion = useCallback(() => setForm((current) => ({ ...current, criteria: [...current.criteria, createCriterionDraft()] })), []);
  const removeCriterion = useCallback((index: number) => {
    setForm((current) => ({ ...current, criteria: current.criteria.filter((_, position) => position !== index) }));
  }, []);
  const updateRank = useCallback((index: number, patch: Partial<RankDraft>) => {
    setForm((current) => ({ ...current, ranking: current.ranking.map((row, position) => (position === index ? { ...row, ...patch } : row)) }));
  }, []);
  const addRank = useCallback(() => setForm((current) => ({ ...current, ranking: [...current.ranking, createRankDraft()] })), []);
  const removeRank = useCallback((index: number) => {
    setForm((current) => ({ ...current, ranking: current.ranking.filter((_, position) => position !== index) }));
  }, []);

  const screen = useCallback(() => {
    if (!plan.ok) return;
    const request = plan.request;
    void run("screening", async () => {
      const response = await runStrategyBuilderDiscoveryScreen(request);
      if (response.error) {
        setNotice({ tone: "danger", text: response.error });
        return;
      }
      setResult(response);
      setResultRequest(request);
      setSourceOptions([]);
      setSelectedSources([]);
      setSelected([]);
      setComparison(null);
      setStability(null);
      setPortfolio(null);
    }, "The screen could not be run.");
  }, [plan, run]);

  const toggleSelected = useCallback((symbol: string) => {
    setSelected((current) => current.includes(symbol)
      ? current.filter((value) => value !== symbol)
      : current.length >= MAX_COMPARED ? current : [...current, symbol]);
  }, []);

  const compare = useCallback(() => {
    if (!resultRequest || selected.length < 2) return;
    const fundamentals = comparedFundamentals(resultRequest);
    const request = { symbols: selected, asOf: resultRequest.asOf, window: 252, priceBasis: resultRequest.priceBasis, barSource: resultRequest.barSource, ...(fundamentals.length > 0 ? { fundamentals } : {}) };
    void run("comparing", async () => {
      const response = await compareStrategyBuilderDiscoveryCandidates(request);
      if (response.error) setNotice({ tone: "danger", text: response.error });
      setComparison(response.error ? null : response);
    }, "The candidates could not be compared.");
  }, [resultRequest, run, selected]);

  const toggleSource = useCallback((source: string) => {
    setSelectedSources(current => current.includes(source)
      ? current.filter(value => value !== source)
      : current.length < 4 ? [...current, source] : current);
    setStability(null);
  }, []);

  const checkSources = useCallback(() => {
    if (!resultRequest || (sourceOptions.length > 0 && selectedSources.length < 2)) return;
    void run("checking-sources", async () => {
      const response = await checkStrategyBuilderDiscoverySourceStability({
        screen: resultRequest,
        ...(sourceOptions.length > 0 ? { sources: selectedSources } : {})
      });
      if (response.error) {
        setNotice({ tone: "danger", text: response.error });
        // Use the full provider survey, including sources absent from the ranked screen rows.
        if (response.sources?.length > 4) {
          setSourceOptions(response.sources);
          setSelectedSources([]);
        }
      }
      setStability(response.error ? null : response);
    }, "The shortlist could not be checked against each source.");
  }, [resultRequest, run, selectedSources, sourceOptions]);

  const issuerLimitPlan = useMemo(() => planIssuerLimit(issuerLimit), [issuerLimit]);

  const relateHoldings = useCallback(() => {
    if (!result?.rows || !issuerLimitPlan.ok) return;
    const request = { symbols: result.rows.map((row) => row.symbol), asOf: result.asOf, maxIssuerShare: issuerLimitPlan.share, flagHeldPositions: flagHeld };
    void run("relating-holdings", async () => {
      const response = await getStrategyBuilderDiscoveryPortfolioContext(request);
      if (response.error) setNotice({ tone: "danger", text: response.error });
      setPortfolio(response.error ? null : response);
    }, "The candidates could not be related to current holdings.");
  }, [flagHeld, issuerLimitPlan, result, run]);

  const save = useCallback((name: string) => {
    if (!resultRequest) return;
    void run("saving", async () => {
      const saved = await saveStrategyBuilderDiscoveryScreen(name, resultRequest);
      setNotice({ tone: "success", text: `Saved "${saved.name}". Each run chooses its own date.` });
      await refreshLists();
    }, "The screen could not be saved.");
  }, [refreshLists, resultRequest, run]);

  const runSaved = useCallback((screenId: string) => {
    void run("running", async () => {
      const outcome = await runStrategyBuilderDiscoverySavedScreen(screenId, form.asOf || undefined);
      setSavedRun(outcome);
      await refreshLists();
    }, "The saved screen could not be run.");
  }, [form.asOf, refreshLists, run]);

  const setMonitored = useCallback((screenId: string, enabled: boolean) => {
    void run("monitoring", async () => {
      const saved = await setStrategyBuilderDiscoveryMonitor(screenId, enabled);
      setNotice({
        tone: "success",
        text: enabled
          ? `"${saved.name}" is rerun once a day as of the previous day. Changes to its shortlist appear in the operator inbox; nothing is ordered.`
          : `"${saved.name}" is no longer rerun daily.`
      });
      await refreshLists();
    }, "Monitoring could not be changed.");
  }, [refreshLists, run]);

  const markReviewed = useCallback((screenId: string, through: string) => {
    void run("reviewing", async () => {
      const saved = await reviewStrategyBuilderDiscoveryScreenRuns(screenId, through);
      setNotice({ tone: "success", text: `Marked the runs of "${saved.name}" reviewed.` });
      await refreshLists();
    }, "The runs could not be marked reviewed.");
  }, [refreshLists, run]);

  const removeSaved = useCallback((screenId: string) => {
    void run("deleting", async () => {
      await deleteStrategyBuilderDiscoverySavedScreen(screenId);
      setSavedRun((current) => (current?.saved.screenId === screenId ? null : current));
      await refreshLists();
    }, "The saved screen could not be deleted.");
  }, [refreshLists, run]);

  const freeze = useCallback((name: string) => {
    if (!resultRequest) return;
    void run("freezing", async () => {
      const population = await createStrategyBuilderPopulation(name, resultRequest, {
        crossCheckSources: crossCheckOnFreeze,
        ...(crossCheckOnFreeze && selectedSources.length >= 2 ? { sources: selectedSources } : {})
      });
      const dependent = population.sourceCheck?.members.filter((member) => member.stability === "DependsOnSource").length ?? 0;
      setNotice({
        tone: "success",
        text: `Froze "${population.name}": ${population.members.length} members as of ${population.screen.asOf}.`
          + (population.sourceCheck ? ` Cross-checked against ${population.sourceCheck.sources.join(", ")}: ${dependent === 1 ? "1 member depends" : `${dependent} members depend`} on the source.` : "")
      });
      await refreshLists();
    }, "The shortlist could not be frozen.");
  }, [crossCheckOnFreeze, refreshLists, resultRequest, run, selectedSources]);

  const warmupPlan = useMemo(() => planWarmupBars(warmupBars), [warmupBars]);

  /** Backtests a population; with `readyOnly`, members whose history cannot support the window are left out with reasons. */
  const backtestPopulation = useCallback((populationId: string, readyOnly = false) => {
    const backtest = checkedBacktestRequest();
    if (!backtest) {
      setNotice({ tone: "danger", text: "Fix the backtest settings above before backtesting a population." });
      return;
    }
    if (readyOnly && !warmupPlan.ok) {
      setNotice({ tone: "danger", text: warmupPlan.error ?? "Warm-up is not valid." });
      return;
    }
    if (readyOnly && (!readiness || readiness.populationId !== populationId
      || readiness.request.from !== backtest.from || readiness.request.to !== backtest.to
      || (readiness.request.warmupBars ?? 0) !== warmupPlan.bars || (backtest.barSources?.length ?? 0) > 1
      || (readiness.request.barSource ?? null) !== (backtest.barSources?.[0] ?? null))) {
      setNotice({ tone: "danger", text: "Check readiness again for the current backtest settings." });
      return;
    }
    const gate = readyOnly ? { excludeNotReady: true, warmupBars: warmupPlan.bars } : {};
    void run("backtesting", async () => {
      const response = await scanStrategyBuilderPopulation(populationId, { backtest, ...gate });
      if (response.scan.error) setNotice({ tone: "danger", text: response.scan.error });
      setPopulationScan(response);
    }, "The population could not be backtested.");
  }, [checkedBacktestRequest, run, warmupPlan, readiness]);

  /** Checks each member's stored as-traded history against the backtest window in the builder's settings. */
  const checkReadiness = useCallback((populationId: string) => {
    const backtest = checkedBacktestRequest();
    if (!backtest) {
      setNotice({ tone: "danger", text: "Fix the backtest settings above: readiness is checked against their window." });
      return;
    }
    if (!warmupPlan.ok) {
      setNotice({ tone: "danger", text: warmupPlan.error ?? "Warm-up is not valid." });
      return;
    }
    if ((backtest.barSources?.length ?? 0) > 1) {
      setNotice({ tone: "danger", text: "Readiness is checked against one bar source. Name at most one source in the backtest settings." });
      return;
    }
    const request = { from: backtest.from, to: backtest.to, warmupBars: warmupPlan.bars, priceBasis: "AsTraded" as const, barSource: backtest.barSources?.[0] ?? null };
    void run("checking-readiness", async () => {
      const response = await checkStrategyBuilderPopulationReadiness(populationId, request);
      if (response.error) setNotice({ tone: "danger", text: response.error });
      setChecked(response.error ? null : { response, settings: checkedBacktestRequest, warmup: warmupBars });
    }, "Readiness could not be checked.");
  }, [checkedBacktestRequest, run, warmupPlan, warmupBars]);

  const sendToUniverseScan = useCallback((population: StrategyBuilderResearchPopulation) => {
    listInUniverseScan(population.members.map((member) => member.symbol));
    setNotice({ tone: "info", text: `The universe scan now lists the ${population.members.length} members of "${population.name}".` });
  }, [listInUniverseScan]);

  return {
    form, update, updateCriterion, addCriterion, removeCriterion, updateRank, addRank, removeRank,
    plan, activity, notice, result, screen,
    selected, toggleSelected, comparison, compare,
    stability, sourceOptions, selectedSources, toggleSource, checkSources,
    portfolio, relateHoldings, issuerLimit, setIssuerLimit, issuerLimitPlan, flagHeld, setFlagHeld,
    savedScreens, savedRun, save, runSaved, removeSaved, setMonitored, markReviewed,
    populations, populationScan, freeze, crossCheckOnFreeze, setCrossCheckOnFreeze, backtestPopulation, sendToUniverseScan,
    readiness, checkReadiness, warmupBars, setWarmupBars, warmupPlan,
    listError
  };
}

export type StrategyBuilderDiscoveryState = ReturnType<typeof useStrategyBuilderDiscovery>;
