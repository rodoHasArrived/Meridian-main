import { useCallback, useEffect, useRef, useState } from "react";
import { getStrategyRuns } from "@/lib/api";
import { isApiError } from "@/lib/api-errors";
import { formatCount, formatMoney, formatRatioAsPercent, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import { evidenceWorkbenchPath, strategyRunComparisonPath } from "@/lib/workspace";
import { RUN_COMPARE_MAX } from "@/screens/strategy-screen.comparison.view-model";
import { STRATEGY_SIGNED_RETURN } from "@/screens/strategy-screen.formatters";
import type { StrategyRunSummaryApiRecord } from "@/types";

/** Rows shown until the operator asks to see every retained run. */
export const DESIGNER_RETAINED_RUN_LIMIT = 10;

export type DesignerRetainedRunsState =
  | { kind: "unsaved" }
  | { kind: "loading" }
  | { kind: "ready"; runs: StrategyRunSummaryApiRecord[] }
  | { kind: "denied" }
  | { kind: "unavailable"; detail: string }
  | { kind: "error"; detail: string };

export interface DesignerRetainedRunRow {
  runId: string;
  startedText: string;
  statusText: string;
  statusTone: "success" | "warning" | "danger" | "default";
  totalReturnText: string;
  netPnlText: string;
  fillCountText: string;
  versionText: string;
  versionTitle: string | null;
  simulated: boolean;
  /** The run was retained for a different execution account than the one now in scope. */
  otherAccount: boolean;
  isLatest: boolean;
  evidenceHref: string;
  selectedForComparison: boolean;
  /** The comparison already holds the maximum number of runs and this one is not among them. */
  selectDisabled: boolean;
  selectAriaLabel: string;
}

export interface DesignerRunComparisonViewModel {
  selectedCount: number;
  /** Opens the Strategy comparison view for the selected runs; null until two are selected. */
  href: string | null;
  summary: string;
}

export interface DesignerRetainedRunsViewModel {
  heading: string;
  description: string;
  rows: DesignerRetainedRunRow[];
  overflowText: string | null;
  /** "Show all 13 runs" / "Show the 10 newest"; null when every run already fits. */
  showAllLabel: string | null;
  comparison: DesignerRunComparisonViewModel | null;
  emptyText: string | null;
  alertText: string | null;
  canRefresh: boolean;
  loading: boolean;
}

function statusTone(status: string): DesignerRetainedRunRow["statusTone"] {
  switch (status) {
    case "Completed": return "success";
    case "Failed":
    case "Cancelled": return "danger";
    case "Running":
    case "Pending":
    case "Paused": return "warning";
    default: return "default";
  }
}

/** Query the server-issued strategy id. The saved document id alone is not a run identity. */
export function useDesignerRetainedRuns(strategyId: string | null, refreshKey: string | null, draftId: string | null) {
  const [result, setResult] = useState<{ strategyId: string; state: DesignerRetainedRunsState } | null>(null);
  const [reloadCount, setReloadCount] = useState(0);
  const current = useRef(strategyId);
  current.current = strategyId;

  useEffect(() => {
    if (!strategyId) {
      setResult(null);
      return;
    }

    const setState = (state: DesignerRetainedRunsState) => setResult({ strategyId, state });
    const controller = new AbortController();
    setState({ kind: "loading" });
    getStrategyRuns(strategyId, "backtest", { signal: controller.signal })
      .then((runs) => {
        if (controller.signal.aborted || current.current !== strategyId) return;
        // The route already filters by strategy id; drop any row that claims another design.
        if (!Array.isArray(runs) || runs.some((run) => !run || run.mode !== "Backtest" ||
          typeof run.runId !== "string" || !run.runId.trim() || typeof run.strategyId !== "string" || !run.strategyId.trim())) {
          throw new Error("The host did not return a valid list of retained backtests.");
        }
        const owned = runs.filter((run) => run.strategyId === strategyId);
        if (owned.some((run) => !draftId || run.parameters?.designerDocumentId !== draftId ||
          !run.parameters.workstationTenantId || !run.parameters.workstationCompanyId)) {
          throw new Error("The retained runs could not be verified for this design.");
        }
        owned.sort((left, right) => Date.parse(right.startedAt) - Date.parse(left.startedAt));
        setState({ kind: "ready", runs: owned });
      })
      .catch((cause: unknown) => {
        if (controller.signal.aborted || current.current !== strategyId) return;
        if (isApiError(cause) && (cause.status === 401 || cause.status === 403)) {
          setState({ kind: "denied" });
        } else if (isApiError(cause) && (cause.status === 501 || cause.status === 503)) {
          setState({ kind: "unavailable", detail: cause.message });
        } else {
          setState({ kind: "error", detail: cause instanceof Error ? cause.message : "The retained run read failed." });
        }
      });
    return () => controller.abort();
  }, [strategyId, refreshKey, reloadCount, draftId]);

  const refresh = useCallback(() => setReloadCount((count) => count + 1), []);
  // Effects run after render. Never paint the previous design's results under a new draft.
  const state: DesignerRetainedRunsState = !draftId ? { kind: "unsaved" }
    : !strategyId ? { kind: "unavailable", detail: "Reopen the design after refreshing the saved draft list to verify its run history." }
    : result?.strategyId === strategyId ? result.state : { kind: "loading" };
  return { state, refresh };
}

export function buildDesignerRetainedRunsViewModel(
  state: DesignerRetainedRunsState,
  options: {
    latestRunId?: string | null;
    fundAccountId?: string | null;
    selectedRunIds?: readonly string[];
    showAll?: boolean;
  } = {}
): DesignerRetainedRunsViewModel {
  const base = {
    heading: "Retained runs for this design",
    rows: [] as DesignerRetainedRunRow[],
    overflowText: null as string | null,
    showAllLabel: null as string | null,
    comparison: null as DesignerRunComparisonViewModel | null,
    emptyText: null as string | null,
    alertText: null as string | null,
    canRefresh: true,
    loading: false
  };

  switch (state.kind) {
    case "unsaved":
      return {
        ...base,
        canRefresh: false,
        description: "Save or open a draft to list the backtests retained for it.",
        emptyText: "This design has no saved revision, so no run can be retained for it yet."
      };
    case "loading":
      return { ...base, loading: true, canRefresh: false, description: "Reading retained backtests." };
    case "denied":
      return {
        ...base,
        description: "Strategy run history needs the View strategies permission.",
        alertText: "You do not have permission to read retained strategy runs."
      };
    case "unavailable":
      return {
        ...base,
        description: "Strategy run history is not available on this host.",
        alertText: state.detail
      };
    case "error":
      return {
        ...base,
        description: "The retained run list could not be read. The design and any new run are unaffected.",
        alertText: state.detail
      };
    case "ready":
      break;
  }

  const account = normalizeFundAccountGuid(options.fundAccountId)?.toLowerCase() ?? null;
  const shown = options.showAll ? state.runs : state.runs.slice(0, DESIGNER_RETAINED_RUN_LIMIT);
  // Only runs still in this design's history count; a refresh can drop one.
  const selected = (options.selectedRunIds ?? []).filter((id) => state.runs.some((run) => run.runId === id));
  const selectionFull = selected.length >= RUN_COMPARE_MAX;
  const rows = shown.map((run): DesignerRetainedRunRow => {
    const runAccount = normalizeFundAccountGuid(run.fundAccountId)?.toLowerCase() ?? null;
    const version = run.strategyVersionSha256?.trim() || null;
    const startedText = Number.isNaN(Date.parse(run.startedAt)) ? VALUE_STATE_LABELS.unavailable : formatTimestamp(run.startedAt);
    const selectedForComparison = selected.includes(run.runId);
    return {
      runId: run.runId,
      startedText,
      statusText: run.status || VALUE_STATE_LABELS.unavailable,
      statusTone: statusTone(run.status),
      totalReturnText: formatRatioAsPercent(run.totalReturn, STRATEGY_SIGNED_RETURN),
      // The summary carries no currency; show the exact amount without assuming one.
      netPnlText: formatMoney(run.netPnl, { signed: true, currency: null, fallback: VALUE_STATE_LABELS.unavailable }),
      fillCountText: formatCount(run.fillCount, { fallback: VALUE_STATE_LABELS.unavailable }),
      versionText: version ? version.slice(0, 12) : "Version unrecorded",
      versionTitle: version,
      simulated: run.dataProvenanceToken === "simulated",
      otherAccount: account !== null && runAccount !== null && runAccount !== account,
      isLatest: Boolean(options.latestRunId) && run.runId === options.latestRunId,
      evidenceHref: evidenceWorkbenchPath("strategy-run", run.runId),
      selectedForComparison,
      selectDisabled: selectionFull && !selectedForComparison,
      selectAriaLabel: `Select the run started ${startedText} for comparison`
    };
  });

  const total = state.runs.length;
  return {
    ...base,
    description: total === 0
      ? "No backtest has been retained for this design yet."
      : `${total} retained backtest${total === 1 ? "" : "s"}, newest first.`,
    rows,
    emptyText: total === 0 ? "Run a backtest proof to retain the first run for this design." : null,
    overflowText: total > shown.length ? `Showing the ${shown.length} newest of ${total}.` : null,
    showAllLabel: total > DESIGNER_RETAINED_RUN_LIMIT
      ? options.showAll ? `Show the ${DESIGNER_RETAINED_RUN_LIMIT} newest` : `Show all ${total} runs`
      : null,
    comparison: total >= 2 ? buildComparison(selected, state.runs) : null
  };
}

function buildComparison(selected: string[], runs: StrategyRunSummaryApiRecord[]): DesignerRunComparisonViewModel {
  if (selected.length < 2) {
    return {
      selectedCount: selected.length,
      href: null,
      summary: selected.length === 0
        ? `Select two to ${RUN_COMPARE_MAX} runs to compare them side by side.`
        : "Select at least one more run to compare."
    };
  }
  const versions = new Set(selected.map((id) => runs.find((run) => run.runId === id)?.strategyVersionSha256?.trim() || "unrecorded"));
  const versionNote = versions.size > 1
    ? ` They ran ${versions.size} different strategy versions.`
    : versions.has("unrecorded") ? "" : " They ran the same strategy version.";
  return {
    selectedCount: selected.length,
    href: strategyRunComparisonPath(selected),
    summary: `${selected.length} runs selected.${versionNote}`
  };
}
