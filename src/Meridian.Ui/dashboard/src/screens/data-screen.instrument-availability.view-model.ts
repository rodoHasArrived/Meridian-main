import { useCallback, useEffect, useRef, useState } from "react";
import { getInstrumentCapabilityAvailability } from "@/lib/api";
import { describeApiError } from "@/lib/api-errors";
import type {
  BacktestSupportState,
  InstrumentCapabilityAvailabilityReport,
  InstrumentWorkflowAvailability,
  InstrumentWorkflowAvailabilityState
} from "@/types";

export type InstrumentAvailabilityFetcher = typeof getInstrumentCapabilityAvailability;

export const WORKFLOW_LABELS: Record<string, string> = {
  Streaming: "Streaming",
  Backfill: "Backfill",
  SymbolSearch: "Symbol search",
  CorporateActions: "Corporate actions",
  OptionsChain: "Options chain"
};

const STATE_LABELS: Record<InstrumentWorkflowAvailabilityState, string> = {
  Available: "Available",
  Impaired: "Impaired",
  NotConfigured: "Not configured",
  Unsupported: "Unsupported"
};

/** Design-system severity per state: an unsupported workflow is information, not a fault to fix. */
const STATE_SEVERITY: Record<InstrumentWorkflowAvailabilityState, string> = {
  Available: "ready",
  Impaired: "action",
  NotConfigured: "review",
  Unsupported: "info"
};

const BACKTEST_LABELS: Record<string, string> = {
  NativeReplay: "Coded strategy",
  StrategyDefinition: "Strategy Builder",
  CanonicalCorporateActions: "Recorded corporate actions"
};

const BACKTEST_STATES: Record<BacktestSupportState, { label: string; severity: string }> = {
  Supported: { label: "Supported", severity: "ready" },
  SupportedWithLimits: { label: "Supported with limits", severity: "review" },
  DependsOnTerms: { label: "Depends on the security", severity: "review" },
  Unsupported: { label: "Unsupported", severity: "info" },
  Unknown: { label: "Not checked", severity: "review" }
};

export interface BacktestSupportRowModel {
  path: string;
  label: string;
  state: BacktestSupportState;
  stateLabel: string;
  severity: string;
  reason: string;
}

export interface InstrumentWorkflowRowModel {
  workflow: string;
  label: string;
  state: InstrumentWorkflowAvailabilityState;
  stateLabel: string;
  severity: string;
  detail: string;
  /** Who implements it, with each provider's state, e.g. "Polygon (NotConnected), Alpaca (CredentialsMissing)". */
  providersText: string;
  action: { label: string; href: string | null } | null;
}

export interface InstrumentAvailabilityModel {
  instrumentType: string;
  summary: string;
  rows: InstrumentWorkflowRowModel[];
  /** Empty when the host does not report it, which is not a claim either way. */
  backtesting: BacktestSupportRowModel[];
  limitations: string[];
  knownInstrumentTypes: string[];
}

function stateLabel(workflow: InstrumentWorkflowAvailability) {
  const label = STATE_LABELS[workflow.state] ?? workflow.state;
  return workflow.state === "Available" && workflow.syntheticOnly ? `${label} (synthetic only)` : label;
}

/**
 * Pure projection of the availability report for one instrument type. A synthetic-only workflow
 * reads "Available (synthetic only)" at review severity, because generated data is not market data.
 */
export function buildInstrumentAvailabilityModel(report: InstrumentCapabilityAvailabilityReport): InstrumentAvailabilityModel | null {
  const instrument = report.instrumentTypes[0];
  if (!instrument) return null;
  return {
    instrumentType: instrument.instrumentType,
    summary: instrument.summary,
    limitations: report.limitations,
    knownInstrumentTypes: report.knownInstrumentTypes,
    backtesting: (instrument.backtesting ?? []).map((support) => ({
      path: support.path,
      label: BACKTEST_LABELS[support.path] ?? support.path,
      state: support.state,
      stateLabel: BACKTEST_STATES[support.state]?.label ?? support.state,
      severity: BACKTEST_STATES[support.state]?.severity ?? "info",
      reason: support.reason
    })),
    rows: instrument.workflows.map((workflow) => ({
      workflow: workflow.workflow,
      label: WORKFLOW_LABELS[workflow.workflow] ?? workflow.workflow,
      state: workflow.state,
      stateLabel: stateLabel(workflow),
      severity: workflow.state === "Available" && workflow.syntheticOnly ? "review" : STATE_SEVERITY[workflow.state] ?? "info",
      detail: workflow.detail,
      providersText: workflow.providers.length === 0
        ? "No provider implements it in this build."
        : workflow.providers.map((provider) => `${provider.displayName} (${provider.state})`).join(", "),
      action: workflow.recommendedAction
        ? { label: workflow.recommendedAction, href: workflow.actionHref }
        : null
    }))
  };
}

export interface InstrumentAvailabilityViewModel {
  instrumentType: string;
  setInstrumentType: (value: string) => void;
  loading: boolean;
  error: string | null;
  model: InstrumentAvailabilityModel | null;
  refresh: () => Promise<void>;
}

/** View-model for the Data workspace "What works here now" panel. */
export function useInstrumentAvailabilityPanel(
  enabled = true,
  initialInstrumentType = "Equity",
  fetchAvailability: InstrumentAvailabilityFetcher = getInstrumentCapabilityAvailability
): InstrumentAvailabilityViewModel {
  const [instrumentType, setSelectedType] = useState(initialInstrumentType);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [model, setModel] = useState<InstrumentAvailabilityModel | null>(null);
  const activeRequest = useRef<AbortController | null>(null);

  function setInstrumentType(value: string) {
    if (value === instrumentType) return;
    activeRequest.current?.abort();
    setModel(null);
    setError(null);
    setSelectedType(value);
  }

  const refresh = useCallback(async () => {
    if (!enabled) return;
    activeRequest.current?.abort();
    const request = new AbortController();
    const { signal } = request;
    activeRequest.current = request;
    setLoading(true);
    setError(null);
    try {
      const report = await fetchAvailability(instrumentType, { signal });
      if (!signal.aborted) setModel(buildInstrumentAvailabilityModel(report));
    } catch (fetchError) {
      if (!signal.aborted) {
        setError(describeApiError(fetchError, "Instrument availability is unavailable.").summary);
        setModel(null);
      }
    } finally {
      if (!signal.aborted) {
        activeRequest.current = null;
        setLoading(false);
      }
    }
  }, [enabled, instrumentType, fetchAvailability]);

  useEffect(() => {
    if (!enabled) {
      setLoading(false);
      return;
    }
    void refresh();
    return () => activeRequest.current?.abort();
  }, [enabled, refresh]);

  return { instrumentType, setInstrumentType, loading, error, model, refresh };
}
