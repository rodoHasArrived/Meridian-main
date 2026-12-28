// State and commands for the Strategy Builder's scans: the shared universe, the three scans, and
// the saved scans kept on the server. Each scan runs as the builder's one request in flight;
// decisions live in the scans view-model. Reading saved scans and stored symbols needs strategy
// view or manage permission; every scan, save, run and delete needs manage, and the service
// answers 403 otherwise.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  deleteStrategyBuilderSavedScan,
  getStrategyBuilderSavedScans,
  getStrategyBuilderScanSymbols,
  runStrategyBuilderPairStatistics,
  runStrategyBuilderSavedScan,
  runStrategyBuilderSignalScan,
  runStrategyBuilderUniverseScan,
  saveStrategyBuilderScan
} from "@/lib/api";
import { requestConfirmation } from "@/lib/request-confirmation";
import { isAbortError, isApiError } from "@/lib/api-errors";
import { pluralizeCount } from "@/lib/format";
import { utcToday } from "@/lib/local-date";
import type {
  StrategyBuilderObjective,
  StrategyBuilderPairStatisticsResponse,
  StrategyBuilderSavedScan,
  StrategyBuilderSavedScanRun,
  StrategyBuilderSignalScanRequest,
  StrategyBuilderSignalScanResponse,
  StrategyBuilderUniverseScanResponse
} from "@/types";
import { SCAN_SETTINGS_INVALID } from "@/screens/strategy-builder-screen.copy";
import type { StrategyBuilderState } from "@/screens/strategy-builder-screen.state";
import { describeBuilderError, isRealDate } from "@/screens/strategy-builder-screen.view-model";
import {
  buildSignalScanRequest,
  createCandidateDraft,
  createPairsDraft,
  createPairStatisticsForm,
  createUniverseDraft,
  DEFAULT_LOOKBACK_DAYS,
  planPairStatistics,
  planSignalScan,
  planUniverse,
  type CandidateDraft,
  type PairsDraft,
  type PairStatisticsForm,
  type SignalScanForm,
  type UniverseDraft
} from "@/screens/strategy-builder-scans.view-model";
import { DEFAULT_OBJECTIVE } from "@/screens/strategy-builder-studies.view-model";

export type ScanKind = "universe" | "signals" | "pairs";

/** What is in flight: one of the scans, a saved scan being run, or a saved scan being saved or deleted. */
export type ScanActivity = ScanKind | "savedRun" | "saving" | "deleting";

interface ScanSlot<T> {
  /** Fingerprint of the definition the scan ran on. */
  fingerprint: string | null;
  response: T | null;
  /** Why the request failed, or why it was not sent. */
  error: string | null;
}

const EMPTY_SLOT = { fingerprint: null, response: null, error: null };

function viewSlot<T>(
  slot: ScanSlot<T>,
  fingerprint: string
) {
  return {
    result: slot.response,
    /** The definition changed after `result` was produced. */
    stale: slot.response !== null && slot.fingerprint !== null && slot.fingerprint !== fingerprint,
    error: slot.error
  };
}

export interface ScanNotice {
  tone: "success" | "info" | "danger";
  text: string;
}

/** What a "use every symbol with stored bars" request found, shown under the list it filled. */
export interface StoredSymbolsNote {
  target: "universe" | "pairs";
  tone: "info" | "danger";
  text: string;
}

export interface SavedScanRunOutcome {
  run: StrategyBuilderSavedScanRun;
  /** The day the run before this one evaluated; null on a first run. */
  previousAsOf: string | null;
}

type BuilderSeam = Pick<
  StrategyBuilderState,
  "definition" | "aliases" | "fingerprint" | "backtestForm" | "busy" | "summary" | "checkedBacktestRequest" | "runExclusive"
>;

export function useStrategyBuilderScans(builder: BuilderSeam) {
  const { definition, aliases, fingerprint, backtestForm, busy, summary, checkedBacktestRequest, runExclusive } = builder;

  const [universeDraft, setUniverseDraft] = useState<UniverseDraft>(createUniverseDraft);
  const [objective, setObjective] = useState<StrategyBuilderObjective>(DEFAULT_OBJECTIVE);
  const [signalForm, setSignalForm] = useState<SignalScanForm>(() => ({ asOf: utcToday(), lookbackDays: DEFAULT_LOOKBACK_DAYS }));
  const [pairForm, setPairForm] = useState<PairStatisticsForm>(createPairStatisticsForm);
  const [pairsDraft, setPairsDraft] = useState<PairsDraft>(createPairsDraft);

  const [activity, setActivity] = useState<ScanActivity | null>(null);
  const [universe, setUniverse] = useState<ScanSlot<StrategyBuilderUniverseScanResponse>>(EMPTY_SLOT);
  const [signals, setSignals] = useState<ScanSlot<StrategyBuilderSignalScanResponse>>(EMPTY_SLOT);
  /** The request behind the signal result on screen: what "Save this scan" keeps. */
  const [signalRequest, setSignalRequest] = useState<StrategyBuilderSignalScanRequest | null>(null);
  const [pairs, setPairs] = useState<ScanSlot<StrategyBuilderPairStatisticsResponse>>(EMPTY_SLOT);

  const [loadingSymbols, setLoadingSymbols] = useState<"universe" | "pairs" | null>(null);
  const [symbolsNote, setSymbolsNote] = useState<StoredSymbolsNote | null>(null);

  const [saved, setSaved] = useState<StrategyBuilderSavedScan[] | null>(null);
  const [savedError, setSavedError] = useState<string | null>(null);
  const [saveName, setSaveName] = useState("");
  const [runAsOf, setRunAsOf] = useState(utcToday);
  const [savedRun, setSavedRun] = useState<SavedScanRunOutcome | null>(null);
  /** Why the last save, run or delete of a saved scan failed, or what it did. */
  const [savedNotice, setSavedNotice] = useState<ScanNotice | null>(null);
  /** What saving the scan on screen did, shown beside its Save button. */
  const [saveNotice, setSaveNotice] = useState<ScanNotice | null>(null);

  const lifetime = useRef<AbortController | null>(null);

  const refreshSaved = useCallback(async () => {
    const signal = lifetime.current?.signal;
    try {
      const items = await getStrategyBuilderSavedScans({ signal });
      if (signal?.aborted) return;
      setSaved(items);
      setSavedError(null);
    } catch (error) {
      if (signal?.aborted || isAbortError(error)) return;
      setSavedError(describeBuilderError(error, "read", "The saved scans could not be loaded."));
    }
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    lifetime.current = controller;
    void refreshSaved();
    return () => controller.abort();
  }, [refreshSaved]);

  // --- Plans ---

  const universePlan = useMemo(() => planUniverse(aliases, universeDraft), [aliases, universeDraft]);
  const signalPlan = useMemo(() => planSignalScan(signalForm), [signalForm]);
  const pairPlan = useMemo(
    () => planPairStatistics(pairForm, pairsDraft, { from: backtestForm.from, to: backtestForm.to }),
    [backtestForm.from, backtestForm.to, pairForm, pairsDraft]
  );
  /** The backtest window, when both of its days are real: what the universe scan reads stored bars for. */
  const backtestWindow = useMemo(
    () => (isRealDate(backtestForm.from) && isRealDate(backtestForm.to) && backtestForm.from <= backtestForm.to
      ? { from: backtestForm.from, to: backtestForm.to }
      : null),
    [backtestForm.from, backtestForm.to]
  );
  const pairWindow = useMemo(
    () => (isRealDate(pairPlan.from) && isRealDate(pairPlan.to) && pairPlan.from <= pairPlan.to ? { from: pairPlan.from, to: pairPlan.to } : null),
    [pairPlan.from, pairPlan.to]
  );

  // --- Editing the universe ---

  const updateUniverse = useCallback((patch: Partial<UniverseDraft>) => {
    setUniverseDraft((current) => ({ ...current, ...patch }));
    if (patch.symbolsText !== undefined) setSymbolsNote((note) => (note?.target === "universe" ? null : note));
  }, []);

  const updateCandidate = useCallback((index: number, patch: Partial<Pick<CandidateDraft, "label">> & { symbol?: { alias: string; value: string } }) => {
    setUniverseDraft((current) => ({
      ...current,
      candidates: current.candidates.map((row, position) => (position !== index ? row : {
        label: patch.label ?? row.label,
        symbols: patch.symbol ? { ...row.symbols, [patch.symbol.alias]: patch.symbol.value } : row.symbols
      }))
    }));
  }, []);

  const addCandidate = useCallback(() => {
    setUniverseDraft((current) => ({ ...current, candidates: [...current.candidates, createCandidateDraft()] }));
  }, []);

  const removeCandidate = useCallback((index: number) => {
    setUniverseDraft((current) => ({ ...current, candidates: current.candidates.filter((_, position) => position !== index) }));
  }, []);

  const updatePairs = useCallback((patch: Partial<PairsDraft>) => {
    setPairsDraft((current) => ({ ...current, ...patch }));
    if (patch.symbolsText !== undefined) setSymbolsNote((note) => (note?.target === "pairs" ? null : note));
  }, []);

  const updatePairRow = useCallback((index: number, patch: Partial<{ a: string; b: string }>) => {
    setPairsDraft((current) => ({ ...current, pairs: current.pairs.map((row, position) => (position === index ? { ...row, ...patch } : row)) }));
  }, []);

  const addPairRow = useCallback(() => setPairsDraft((current) => ({ ...current, pairs: [...current.pairs, { a: "", b: "" }] })), []);

  const removePairRow = useCallback((index: number) => {
    setPairsDraft((current) => ({ ...current, pairs: current.pairs.filter((_, position) => position !== index) }));
  }, []);

  const updateSignalForm = useCallback((patch: Partial<SignalScanForm>) => setSignalForm((current) => ({ ...current, ...patch })), []);
  const updatePairForm = useCallback((patch: Partial<PairStatisticsForm>) => setPairForm((current) => ({ ...current, ...patch })), []);

  /** Fills a symbol list with every symbol that has stored daily bars in `window`. A read: it does not wait for, or hold up, a scan. */
  const fillStoredSymbols = useCallback((target: "universe" | "pairs", window: { from: string; to: string } | null) => {
    if (!window || loadingSymbols) return;
    const signal = lifetime.current?.signal;
    setLoadingSymbols(target);
    setSymbolsNote(null);
    getStrategyBuilderScanSymbols(window.from, window.to, { signal })
      .then((symbols) => {
        if (signal?.aborted) return;
        if (symbols.length > 0) {
          const symbolsText = symbols.join(", ");
          if (target === "universe") setUniverseDraft((current) => ({ ...current, symbolsText }));
          else setPairsDraft((current) => ({ ...current, symbolsText }));
        }
        setSymbolsNote({
          target,
          tone: "info",
          text: symbols.length > 0
            ? `Filled with the ${pluralizeCount(symbols.length, "symbol")} that ${symbols.length === 1 ? "has" : "have"} stored daily bars between ${window.from} and ${window.to}.`
            : `No symbol has stored daily bars between ${window.from} and ${window.to}; the list was left as it was.`
        });
      })
      .catch((error: unknown) => {
        if (signal?.aborted || isAbortError(error)) return;
        setSymbolsNote({ target, tone: "danger", text: describeBuilderError(error, "read", "The stored symbols could not be loaded.") });
      })
      .finally(() => { if (!signal?.aborted) setLoadingSymbols(null); });
  }, [loadingSymbols]);

  // --- Running ---

  const waiting = busy === "scanning" ? "A scan is running." : busy !== null ? "Wait for the current request to finish." : null;
  /** Why no scan of the definition can start right now; each scan adds what is wrong with its own inputs. */
  const sharedBlocker = waiting
    ?? (summary.checking ? "Wait for the definition to be checked."
      : !summary.runnable ? "The definition is not runnable. Fix its errors first."
      : null);

  const exclusive = useCallback((kind: ScanActivity, task: (signal: AbortSignal | undefined) => Promise<void>) => {
    setActivity(kind);
    void runExclusive(kind === "saving" || kind === "deleting" ? "keeping" : "scanning", task).finally(() => setActivity(null));
  }, [runExclusive]);

  const runUniverseScan = useCallback(() => {
    if (sharedBlocker || !universePlan.universe) return;
    const backtest = checkedBacktestRequest();
    if (!backtest) {
      setUniverse({ ...EMPTY_SLOT, error: SCAN_SETTINGS_INVALID });
      return;
    }
    const request = { backtest, universe: universePlan.universe, objective };
    const submitted = fingerprint;
    exclusive("universe", async (signal) => {
      setUniverse(EMPTY_SLOT);
      try {
        const response = await runStrategyBuilderUniverseScan(request, { signal });
        if (!signal?.aborted) setUniverse({ fingerprint: submitted, response, error: null });
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setUniverse({ ...EMPTY_SLOT, error: describeBuilderError(error, "manage", "The universe scan could not be run.") });
      }
    });
  }, [checkedBacktestRequest, exclusive, fingerprint, objective, sharedBlocker, universePlan.universe]);

  const runSignalScan = useCallback(() => {
    if (sharedBlocker || !universePlan.universe || !signalPlan.settings) return;
    const request = buildSignalScanRequest(definition, universePlan.universe, signalPlan.settings);
    const submitted = fingerprint;
    exclusive("signals", async (signal) => {
      setSignals(EMPTY_SLOT);
      setSignalRequest(null);
      setSaveNotice(null);
      try {
        const response = await runStrategyBuilderSignalScan(request, { signal });
        if (signal?.aborted) return;
        setSignals({ fingerprint: submitted, response, error: null });
        if (Array.isArray(response.rows)) setSignalRequest(request);
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setSignals({ ...EMPTY_SLOT, error: describeBuilderError(error, "manage", "The signal scan could not be run.") });
      }
    });
  }, [definition, exclusive, fingerprint, sharedBlocker, signalPlan.settings, universePlan.universe]);

  const runPairStatistics = useCallback(() => {
    const request = pairPlan.request;
    if (waiting || !request) return;
    exclusive("pairs", async (signal) => {
      setPairs(EMPTY_SLOT);
      try {
        const response = await runStrategyBuilderPairStatistics(request, { signal });
        if (!signal?.aborted) setPairs({ fingerprint: null, response, error: null });
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setPairs({ ...EMPTY_SLOT, error: describeBuilderError(error, "manage", "The pair statistics could not be computed.") });
      }
    });
  }, [exclusive, pairPlan.request, waiting]);

  // --- Saved scans ---

  /** Saves the scan whose result is on screen: its definition, universe and lookback as they were sent. */
  const saveScan = useCallback(() => {
    if (waiting || !signalRequest) return;
    const name = saveName.trim();
    exclusive("saving", async (signal) => {
      setSaveNotice(null);
      try {
        const kept = await saveStrategyBuilderScan({ ...(name ? { name } : {}), scan: signalRequest }, { signal });
        if (signal?.aborted) return;
        setSaveName("");
        setSaveNotice({ tone: "success", text: `Saved as "${kept.name}". Run it from Saved scans below to see what changes.` });
        await refreshSaved();
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setSaveNotice({ tone: "danger", text: describeBuilderError(error, "manage", "The scan could not be saved.") });
      }
    });
  }, [exclusive, refreshSaved, saveName, signalRequest, waiting]);

  const runAsOfError = isRealDate(runAsOf.trim()) ? null : "Choose the day to run saved scans as of.";

  const runSavedScan = useCallback((scan: Pick<StrategyBuilderSavedScan, "scanId" | "name" | "lastRun">) => {
    if (waiting || runAsOfError) return;
    const asOf = runAsOf.trim();
    const previousAsOf = scan.lastRun?.asOf ?? null;
    exclusive("savedRun", async (signal) => {
      setSavedNotice(null);
      try {
        const run = await runStrategyBuilderSavedScan(scan.scanId, asOf, { signal });
        if (signal?.aborted) return;
        setSavedRun({ run, previousAsOf: run.hadPreviousRun ? previousAsOf : null });
        await refreshSaved();
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setSavedNotice({ tone: "danger", text: `"${scan.name}" was not run. ${describeBuilderError(error, "manage", "The saved scan could not be run.")}` });
        if (isApiError(error) && error.status === 404) await refreshSaved();
      }
    });
  }, [exclusive, refreshSaved, runAsOf, runAsOfError, waiting]);

  const removeSavedScan = useCallback(async (scan: Pick<StrategyBuilderSavedScan, "scanId" | "name">) => {
    if (waiting) return;
    if (!await requestConfirmation({
      title: `Delete the saved scan "${scan.name}"?`,
      consequence: "Its record of the last run goes with it. This cannot be undone.",
      confirmLabel: "Delete scan", destructive: true
    })) return;
    exclusive("deleting", async (signal) => {
      setSavedNotice(null);
      try {
        let alreadyGone = false;
        try {
          await deleteStrategyBuilderSavedScan(scan.scanId, { signal });
        } catch (error) {
          // 404: it was deleted elsewhere in the meantime. The refreshed list shows what is left.
          if (!isApiError(error) || error.status !== 404) throw error;
          alreadyGone = true;
        }
        if (signal?.aborted) return;
        setSavedRun((current) => (current?.run.saved.scanId === scan.scanId ? null : current));
        setSavedNotice({ tone: "success", text: alreadyGone ? `"${scan.name}" had already been deleted; the list is up to date.` : `Deleted the saved scan "${scan.name}".` });
        await refreshSaved();
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setSavedNotice({ tone: "danger", text: describeBuilderError(error, "manage", "The saved scan could not be deleted.") });
      }
    });
  }, [exclusive, refreshSaved, waiting]);

  const scanning = busy === "scanning" || busy === "keeping" ? activity : null;

  return {
    aliases,
    seriesNames: definition.series.map((series) => series.name),
    instrumentCount: definition.instruments.length,
    universeDraft, updateUniverse, updateCandidate, addCandidate, removeCandidate, universePlan,
    objective, setObjective,
    signalForm, updateSignalForm, signalPlan,
    pairForm, updatePairForm, pairsDraft, updatePairs, updatePairRow, addPairRow, removePairRow, pairPlan,
    backtestWindow, pairWindow,
    loadingSymbols, symbolsNote, fillStoredSymbols,
    sharedBlocker,
    /** Why nothing in this card can be sent right now, whatever the definition's state. */
    waiting,
    /** What this card has in flight, if anything. */
    activity: scanning,
    /** The scan in flight, if it is one of the three tabs. */
    running: scanning === "universe" || scanning === "signals" || scanning === "pairs" ? scanning : null,
    universe: viewSlot(universe, fingerprint),
    signals: viewSlot(signals, fingerprint),
    pairs: viewSlot(pairs, fingerprint),
    canSaveScan: signalRequest !== null,
    saveName, setSaveName, saveNotice, saveScan,
    saved, savedError, savedNotice, runAsOf, setRunAsOf, runAsOfError, savedRun,
    dismissSavedRun: () => setSavedRun(null),
    runUniverseScan, runSignalScan, runPairStatistics, runSavedScan, removeSavedScan, refreshSaved
  };
}

export type StrategyBuilderScansState = ReturnType<typeof useStrategyBuilderScans>;
