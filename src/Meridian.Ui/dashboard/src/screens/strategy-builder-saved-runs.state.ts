// State and commands for the Strategy Builder's saved runs: the list kept on the server, saving
// the backtest the settings describe, choosing two to compare, loading one back into the editor
// and deleting. Reading needs strategy view or manage permission; saving and deleting need
// manage, and the service answers 403 otherwise. Each command runs as the builder's one request
// in flight.
import { useCallback, useEffect, useRef, useState } from "react";
import { deleteStrategyBuilderRun, getStrategyBuilderRun, getStrategyBuilderRuns, saveStrategyBuilderRun } from "@/lib/api";
import { isAbortError, isApiError } from "@/lib/api-errors";
import type { StrategyBuilderSavedRun, StrategyBuilderSavedRunSummary } from "@/types";
import { MAX_COMPARED_RUNS, toggleRunSelection } from "@/screens/strategy-builder-saved-runs.view-model";
import type { StrategyBuilderState } from "@/screens/strategy-builder-screen.state";
import { describeBuilderError } from "@/screens/strategy-builder-screen.view-model";

export type SavedRunActivity = "saving" | "comparing" | "loading" | "deleting";

export interface SavedRunNotice {
  tone: "success" | "danger";
  text: string;
}

export interface RunComparison {
  a: StrategyBuilderSavedRun;
  b: StrategyBuilderSavedRun;
}

type BuilderSeam = Pick<StrategyBuilderState, "busy" | "summary" | "checkedBacktestRequest" | "runExclusive" | "confirmDiscard" | "loadSavedRun">;

export function useStrategyBuilderSavedRuns(builder: BuilderSeam) {
  const { busy, summary, checkedBacktestRequest, runExclusive, confirmDiscard, loadSavedRun } = builder;

  const [runs, setRuns] = useState<StrategyBuilderSavedRunSummary[] | null>(null);
  const [listError, setListError] = useState<string | null>(null);
  const [name, setName] = useState("");
  /** What saving did or why it failed, shown beside the Save button in the backtest area. */
  const [saveNotice, setSaveNotice] = useState<SavedRunNotice | null>(null);
  /** What the last compare, load or delete did or why it failed, shown in the Saved runs card. */
  const [notice, setNotice] = useState<SavedRunNotice | null>(null);
  const [selected, setSelected] = useState<string[]>([]);
  const [comparison, setComparison] = useState<RunComparison | null>(null);
  const [activity, setActivity] = useState<SavedRunActivity | null>(null);

  const lifetime = useRef<AbortController | null>(null);

  const refresh = useCallback(async () => {
    const signal = lifetime.current?.signal;
    try {
      const items = await getStrategyBuilderRuns({ signal });
      if (signal?.aborted) return;
      setRuns(items);
      setListError(null);
      // A run deleted elsewhere cannot stay chosen.
      setSelected((current) => current.filter((id) => items.some((run) => run.runId === id)));
    } catch (error) {
      if (signal?.aborted || isAbortError(error)) return;
      setListError(describeBuilderError(error, "read", "The saved runs could not be loaded."));
    }
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    lifetime.current = controller;
    void refresh();
    return () => controller.abort();
  }, [refresh]);

  const waiting = busy !== null ? "Wait for the current request to finish." : null;
  /** Why the run cannot be saved right now: saving reruns the backtest, so it needs what a run needs. */
  const saveBlocker = waiting
    ?? (summary.checking ? "Wait for the definition to be checked."
      : !summary.runnable ? "The definition is not runnable. Fix its errors first."
      : null);

  const exclusive = useCallback((kind: SavedRunActivity, task: (signal: AbortSignal | undefined) => Promise<void>) => {
    setActivity(kind);
    void runExclusive("keeping", task).finally(() => setActivity(null));
  }, [runExclusive]);

  /** Posts the backtest the settings describe; the server reruns it and keeps what it produced. */
  const save = useCallback(() => {
    if (saveBlocker) return;
    const backtest = checkedBacktestRequest();
    if (!backtest) {
      setSaveNotice({ tone: "danger", text: "Fix the backtest settings marked above first: saving reruns the backtest with them." });
      return;
    }
    const label = name.trim();
    exclusive("saving", async (signal) => {
      setSaveNotice(null);
      try {
        const kept = await saveStrategyBuilderRun({ ...(label ? { name: label } : {}), backtest }, { signal });
        if (signal?.aborted) return;
        setName("");
        setSaveNotice({ tone: "success", text: `Saved as "${kept.name}". It is listed under Saved runs below.` });
        await refresh();
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setSaveNotice({ tone: "danger", text: describeBuilderError(error, "manage", "The run could not be saved.") });
      }
    });
  }, [checkedBacktestRequest, exclusive, name, refresh, saveBlocker]);

  const toggle = useCallback((runId: string) => setSelected((current) => toggleRunSelection(current, runId)), []);

  /** Reads the two chosen runs in full, in the order they were chosen: A, then B. */
  const compare = useCallback(() => {
    if (waiting || selected.length !== MAX_COMPARED_RUNS) return;
    const [first, second] = selected as [string, string];
    exclusive("comparing", async (signal) => {
      setNotice(null);
      try {
        const [a, b] = await Promise.all([getStrategyBuilderRun(first, { signal }), getStrategyBuilderRun(second, { signal })]);
        if (!signal?.aborted) setComparison({ a, b });
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setComparison(null);
        setNotice({ tone: "danger", text: describeBuilderError(error, "read", "The saved runs could not be loaded for comparison.") });
        if (isApiError(error) && error.status === 404) await refresh();
      }
    });
  }, [exclusive, refresh, selected, waiting]);

  /** Puts a saved run's definition and settings back into the editor, after asking about unsaved edits. */
  const load = useCallback((run: Pick<StrategyBuilderSavedRunSummary, "runId" | "name">) => {
    if (waiting || !confirmDiscard()) return;
    exclusive("loading", async (signal) => {
      setNotice(null);
      try {
        const full = await getStrategyBuilderRun(run.runId, { signal });
        if (signal?.aborted) return;
        loadSavedRun(full);
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setNotice({ tone: "danger", text: `"${run.name}" was not loaded. ${describeBuilderError(error, "read", "The saved run could not be loaded.")}` });
        if (isApiError(error) && error.status === 404) await refresh();
      }
    });
  }, [confirmDiscard, exclusive, loadSavedRun, refresh, waiting]);

  const remove = useCallback((run: Pick<StrategyBuilderSavedRunSummary, "runId" | "name">) => {
    if (waiting) return;
    if (!window.confirm(`Delete the saved run "${run.name}"? This cannot be undone.`)) return;
    exclusive("deleting", async (signal) => {
      setNotice(null);
      try {
        let alreadyGone = false;
        try {
          await deleteStrategyBuilderRun(run.runId, { signal });
        } catch (error) {
          // 404: it was deleted elsewhere in the meantime. The refreshed list shows what is left.
          if (!isApiError(error) || error.status !== 404) throw error;
          alreadyGone = true;
        }
        if (signal?.aborted) return;
        setComparison((current) => (current && (current.a.runId === run.runId || current.b.runId === run.runId) ? null : current));
        setNotice({ tone: "success", text: alreadyGone ? `"${run.name}" had already been deleted; the list is up to date.` : `Deleted the saved run "${run.name}".` });
        await refresh();
      } catch (error) {
        if (signal?.aborted || isAbortError(error)) return;
        setNotice({ tone: "danger", text: describeBuilderError(error, "manage", "The saved run could not be deleted.") });
      }
    });
  }, [exclusive, refresh, waiting]);

  return {
    runs, listError, name, setName, saveNotice, notice, selected, comparison,
    /** What this card has in flight, if anything. */
    activity: busy === "keeping" ? activity : null,
    waiting, saveBlocker,
    save, toggle, compare, load, remove, refresh,
    closeComparison: () => setComparison(null)
  };
}

export type StrategyBuilderSavedRunsState = ReturnType<typeof useStrategyBuilderSavedRuns>;
