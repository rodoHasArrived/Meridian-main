// The count of distinct variants run against a saved strategy definition: loading it, and saying
// what it means beside the sweep's "earlier runs" input.
import { useEffect, useState } from "react";
import { getStrategyBuilderTrials, isSavedDefinitionMissing } from "@/lib/api/strategy-builder.api";
import { isAbortError } from "@/lib/api-errors";
import { formatCount } from "@/lib/format";
import type { StrategyBuilderTrialSummary } from "@/types";

export type TrialCountState =
  /** The definition is not saved, so nothing is counted for it. */
  | { status: "unsaved" }
  | { status: "loading" }
  | { status: "ready"; summary: StrategyBuilderTrialSummary }
  /** The server no longer holds this definition, so its runs are not being counted. */
  | { status: "missing" }
  /** The count could not be fetched; the service may still be counting. */
  | { status: "unavailable" };

/**
 * Reads the count for a saved definition and reads it again whenever `refreshKey` changes, which
 * the caller ties to runs finishing.
 */
export function useStrategyBuilderTrialCount(definitionId: string | null, refreshKey: unknown): TrialCountState {
  const [loaded, setLoaded] = useState<{ definitionId: string; state: TrialCountState } | null>(null);

  useEffect(() => {
    if (!definitionId) return;
    const controller = new AbortController();
    getStrategyBuilderTrials(definitionId, { signal: controller.signal })
      .then((summary) => setLoaded({ definitionId, state: { status: "ready", summary } }))
      .catch((error: unknown) => {
        if (controller.signal.aborted || isAbortError(error)) return;
        setLoaded({ definitionId, state: { status: isSavedDefinitionMissing(error) ? "missing" : "unavailable" } });
      });
    return () => controller.abort();
  }, [definitionId, refreshKey]);

  if (!definitionId) return { status: "unsaved" };
  // A count loaded for another definition is not this one's.
  return loaded?.definitionId === definitionId ? loaded.state : { status: "loading" };
}

export interface TrialCountView {
  /** Label of the input where the researcher declares earlier runs. */
  label: string;
  hint: string;
  /** True when the count exists and could not be read, so the discount will understate the search. */
  warning: boolean;
}

const UNCOUNTED = "work in other tools, walk-forward training runs, and runs made before the definition was saved";

/** What to say beside the sweep's earlier-runs input for the current definition. */
export function describeTrialCount(state: TrialCountState): TrialCountView {
  if (state.status === "unsaved") {
    return {
      label: "Runs already tried on this data (optional)",
      hint: "Earlier sweeps and single backtests over the same window. They are added to this sweep's combinations when judging whether the best run could be luck. This definition is not saved, so nothing counts them for you; save it and each variant you run is counted.",
      warning: false
    };
  }

  const label = "Runs tried that Meridian has not counted (optional)";
  if (state.status === "missing") {
    return {
      label,
      hint: "This definition is no longer saved on the server, so the runs you make now are not being counted. Save it again to resume the count, and declare here what was tried in the meantime.",
      warning: true
    };
  }
  if (state.status === "ready" && !state.summary.readable) {
    return {
      label,
      hint: "The count of variants run against this definition could not be read, so it is unknown, not zero. Until it can be read, declare every earlier run here or the allowance for luck will be too small.",
      warning: true
    };
  }

  if (state.status === "ready" && typeof state.summary.distinctTrials === "number") {
    const counted = state.summary.distinctTrials;
    const lead = counted === 0
      ? "No variant has been run against this saved definition yet. Each backtest and sweep combination run from here is counted, and repeats are counted once."
      : `${formatCount(counted)} distinct ${counted === 1 ? "variant has" : "variants have"} been run against this saved definition. A sweep adds the ones outside its own combinations automatically.`;
    return { label, hint: `${lead} Declare here only what that count cannot know: ${UNCOUNTED}.`, warning: false };
  }

  if (state.status === "unavailable") {
    return {
      label,
      hint: `The count for this saved definition could not be loaded, so how many variants are on record is not shown. Runs are still sent to be counted. Declare here only what that count cannot know: ${UNCOUNTED}.`,
      warning: false
    };
  }

  return {
    label,
    hint: `Variants run against this saved definition are counted and added automatically. Declare here only what that count cannot know: ${UNCOUNTED}.`,
    warning: false
  };
}
