import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import {
  useRequestLifecycle,
  type RequestLifecycleStatus,
  type RequestLifecycleToken
} from "@/hooks/use-request-lifecycle";
import {
  getBrokerageHouseholdPortfolio,
  getDataWorkspace,
  getAccountingWorkspace,
  getAlpacaConnectionStatus,
  getRobinhoodConnectionStatus,
  getLedgerMappingWorkbench,
  getOperationsApprovalPolicyMatrix,
  getOperationsCloseCalendar,
  getProviderConnections,
  getProviderReadiness,
  getProviderRoutingBindings,
  getProviderRoutingConnections,
  getProviderRoutingTrustSnapshots,
  hasDevelopmentFixtureUsage,
  getPortfolioMultiAssetCoverage,
  getPortfolioWorkspace,
  getReportingWorkspace,
  resetDevelopmentFixtureUsage,
  getSession,
  getStrategyWorkspace,
  getSystemStatus,
  getTradingWorkspace,
  getWorkstationWorkflowSummary,
  getWorkflowLibrary,
  getWorkflowPresets,
  getFeatureCapabilities,
  getRolePermissionCatalog,
  getSecurityAssetProfiles,
  setFeatureCapability
} from "@/lib/api";
import { getCrossScreenCounts } from "@/lib/api/operator-workstation.api";
import { describeApiError, isApiError } from "@/lib/api-errors";
import { accountForRead, portfolioAccountKey, FundAccountScopeError } from "@/lib/fund-account-scope";
import { getSignedInOperator } from "@/lib/api/auth.api";
import { confirmSameOperator, OperatorChangedError, ReadRefusedError, recheckSession } from "@/lib/session-recheck";
import { FIGURE_SOURCE_KEYS, type FigureSourceKey } from "@/lib/workspace-figure-context";
import type {
  BrokerageConnectionStatus,
  BrokerageHouseholdPortfolio,
  DataWorkspaceResponse,
  FeatureCapabilitySettingsResponse,
  AccountingWorkspaceResponse,
  ReportingWorkspaceResponse,
  LedgerMappingWorkbench,
  OperationsApprovalPolicyMatrix,
  OperationsCloseCalendar,
  OperatorWorkflowHomeSummary,
  MultiAssetCoverageSummary,
  PortfolioWorkspaceResponse,
  ProviderConnectionRow,
  ProviderReadinessSummary,
  ProviderRoutingBinding,
  ProviderRoutingConnection,
  ProviderRoutingTrustSnapshot,
  StrategyWorkspaceResponse,
  SessionInfo,
  SystemOverviewResponse,
  TradingWorkspaceResponse,
  RolePermissionCatalog,
  SecurityAssetProfileDefinition,
  WorkflowPreset,
  WorkflowLibrary,
  WorkflowPresetLibrary,
  WorkspaceKey
} from "@/types";
import type { WorkstationCrossScreenCounts } from "@/types/cross-screen-counts";

type WorkspaceErrorMap = Partial<Record<WorkspaceKey, string>>;
type FigureSourceLoadedAtMap = Partial<Record<FigureSourceKey, string>>;
type RefreshCategory = "bootstrap" | "workspace" | "workflow";
type RefreshDataKey =
  | "session"
  | "overview"
  | "crossScreenCounts"
  | "strategy"
  | "trading"
  | "portfolio"
  | "portfolioMultiAssetCoverage"
  | "data"
  | "accounting"
  | "reporting"
  | "brokerageConnection"
  | "robinhoodConnection"
  | "providerConnections"
  | "providerReadiness"
  | "providerRoutingConnections"
  | "providerRoutingBindings"
  | "providerRoutingTrustSnapshots"
  | "rolePermissionCatalog"
  | "securityAssetProfiles"
  | "ledgerMappingWorkbench"
  | "operationsApprovalPolicyMatrix"
  | "operationsCloseCalendar"
  | "brokeragePortfolio"
  | "workflowSummary"
  | "workflowLibrary"
  | "workflowPresets"
  | "featureCapabilities";

interface RefreshEntry {
  key: RefreshDataKey;
  category: RefreshCategory;
  workspaceKeys?: WorkspaceKey[];
  /** Other workspaces that need this read immediately but do not own its errors. */
  alsoLoadFor?: WorkspaceKey[];
  /**
   * For an account-scoped figure payload: the fund account the request asks for (null for every
   * account). Recorded with the payload when it loads, so its figures name the account they
   * belong to even after the operator selects another one.
   */
  figureScope?: string | null;
  start: (requestOptions: { signal: AbortSignal }) => Promise<unknown>;
}

interface SettledRefreshEntry {
  entry: RefreshEntry;
  result: PromiseSettledResult<unknown>;
}

export interface UseWorkstationDataOptions {
  /** Opaque authenticated identity supplied by the shell. Never a bearer token. */
  sessionKey?: string | null;
  /** Who the workspace was opened for (null: no one signed in). Omit it only where no one is verified. */
  operatorIdentity?: string | null;
  /** Called after another user's sign-in cleared the workspace, so the shell can open theirs. */
  onOperatorChanged?: () => unknown;
  activeWorkspace?: WorkspaceKey;
  workflowSummaryScope?: {
    hasOperatingContext?: boolean;
    operatingContext?: string | null;
    fundProfileId?: string | null;
    fundAccountId?: string | null;
    fundDisplayName?: string | null;
  };
}

export type WorkspaceReadStatus = "loading" | "available" | "denied" | "failed" | "unavailable";

export interface WorkspaceRefresh {
  phase: "idle" | "refreshing" | "succeeded" | "partial" | "failed";
  /** Completion of an actual workspace read. This never dates the underlying observations. */
  lastSucceededAt: string | null;
}

interface ReadScope {
  authorityRevision: number;
  sessionKey: string | null;
  workflow: NonNullable<UseWorkstationDataOptions["workflowSummaryScope"]>;
}

interface ReadResult {
  pending: "batch" | "poll" | false;
  status?: WorkspaceReadStatus;
  lastSucceededAt?: string;
  message?: string;
}

interface WorkstationDataState {
  scope: ReadScope;
  reads: Partial<Record<RefreshDataKey, ReadResult>>;
  session: SessionInfo | null;
  overview: SystemOverviewResponse | null;
  /** Open orders, provider health and open breaks, counted once for every screen (A3). */
  crossScreenCounts: WorkstationCrossScreenCounts | null;
  strategy: StrategyWorkspaceResponse | null;
  trading: TradingWorkspaceResponse | null;
  portfolio: PortfolioWorkspaceResponse | null;
  portfolioMultiAssetCoverage: MultiAssetCoverageSummary | null;
  data: DataWorkspaceResponse | null;
  accounting: AccountingWorkspaceResponse | null;
  reporting: ReportingWorkspaceResponse | null;
  brokerageConnection: BrokerageConnectionStatus | null;
  robinhoodConnection: BrokerageConnectionStatus | null;
  providerConnections: ProviderConnectionRow[] | null;
  providerReadiness: ProviderReadinessSummary | null;
  providerRoutingConnections: ProviderRoutingConnection[] | null;
  providerRoutingBindings: ProviderRoutingBinding[] | null;
  providerRoutingTrustSnapshots: ProviderRoutingTrustSnapshot[] | null;
  providerRoutingRefreshing: boolean;
  rolePermissionCatalog: RolePermissionCatalog | null;
  securityAssetProfiles: SecurityAssetProfileDefinition[] | null;
  ledgerMappingWorkbench: LedgerMappingWorkbench | null;
  operationsApprovalPolicyMatrix: OperationsApprovalPolicyMatrix | null;
  operationsCloseCalendar: OperationsCloseCalendar | null;
  brokeragePortfolio: BrokerageHouseholdPortfolio | null;
  workflowLibrary: WorkflowLibrary | null;
  workflowPresets: WorkflowPresetLibrary | null;
  workflowSummary: OperatorWorkflowHomeSummary | null;
  featureCapabilities: FeatureCapabilitySettingsResponse | null;
  workflowError: string | null;
  usingDevelopmentFixtures: boolean;
  loading: boolean;
  error: string | null;
  workspaceErrors: WorkspaceErrorMap;
  /**
   * When each payload that supplies headline figures last loaded (ISO). A refresh lifecycle
   * cannot say this: it also settles for another workspace or for no request at all.
   */
  figureSourceLoadedAt: FigureSourceLoadedAtMap;
  /**
   * Figure payloads that failed their latest reload, so the figures they supply are retained
   * ones. A payload leaves this list only when it reloads successfully: unlike
   * `workspaceErrors`, it is not cleared when another refresh starts.
   */
  figureSourcesStale: readonly FigureSourceKey[];
  /**
   * The fund account each account-scoped figure payload on screen was loaded for (null for every
   * account). The selected account can change before, or without, that payload reloading.
   */
  figureSourceScope: Partial<Record<FigureSourceKey, string | null>>;
  refreshStatus: RequestLifecycleStatus;
  tradingRefreshStatus: RequestLifecycleStatus;
  providerRoutingRefreshStatus: RequestLifecycleStatus;
  portfolioRefreshStatus: RequestLifecycleStatus;
}

const initialState: WorkstationDataState = {
  scope: { sessionKey: null, authorityRevision: 0, workflow: {} },
  reads: {},
  session: null,
  overview: null,
  crossScreenCounts: null,
  strategy: null,
  trading: null,
  portfolio: null,
  portfolioMultiAssetCoverage: null,
  data: null,
  accounting: null,
  reporting: null,
  brokerageConnection: null,
  robinhoodConnection: null,
  providerConnections: null,
  providerReadiness: null,
  providerRoutingConnections: null,
  providerRoutingBindings: null,
  providerRoutingTrustSnapshots: null,
  providerRoutingRefreshing: false,
  rolePermissionCatalog: null,
  securityAssetProfiles: null,
  ledgerMappingWorkbench: null,
  operationsApprovalPolicyMatrix: null,
  operationsCloseCalendar: null,
  brokeragePortfolio: null,
  workflowLibrary: null,
  workflowPresets: null,
  workflowSummary: null,
  featureCapabilities: null,
  workflowError: null,
  usingDevelopmentFixtures: false,
  loading: true,
  error: null,
  workspaceErrors: {},
  figureSourceLoadedAt: {},
  figureSourcesStale: [],
  figureSourceScope: {},
  refreshStatus: null as unknown as RequestLifecycleStatus,
  tradingRefreshStatus: null as unknown as RequestLifecycleStatus,
  providerRoutingRefreshStatus: null as unknown as RequestLifecycleStatus,
  portfolioRefreshStatus: null as unknown as RequestLifecycleStatus
};

const WORKSPACE_REFRESH_STALE_MS = 30_000;

export function useWorkstationData(options: UseWorkstationDataOptions = {}) {
  const activeWorkspace = options.activeWorkspace ?? "trading";
  const workflowSummaryHasOperatingContext = options.workflowSummaryScope?.hasOperatingContext ?? false;
  const workflowSummaryOperatingContext = options.workflowSummaryScope?.operatingContext ?? null;
  const workflowSummaryFundProfileId = options.workflowSummaryScope?.fundProfileId ?? null;
  const workflowSummaryFundAccountId = options.workflowSummaryScope?.fundAccountId ?? null;
  const workflowSummaryFundDisplayName = options.workflowSummaryScope?.fundDisplayName ?? null;
  const sessionKey = options.sessionKey ?? null;
  const { operatorIdentity, onOperatorChanged } = options;
  const [authorityRevision, setAuthorityRevision] = useState(0);
  const scope: ReadScope = useMemo(() => ({
    sessionKey, authorityRevision,
    workflow: {
      hasOperatingContext: workflowSummaryHasOperatingContext,
      operatingContext: workflowSummaryOperatingContext,
      fundProfileId: workflowSummaryFundProfileId,
      fundAccountId: portfolioAccountKey(workflowSummaryFundAccountId),
      fundDisplayName: workflowSummaryFundDisplayName
    }
  }), [
    sessionKey, authorityRevision, workflowSummaryHasOperatingContext, workflowSummaryOperatingContext,
    workflowSummaryFundProfileId, workflowSummaryFundAccountId, workflowSummaryFundDisplayName
  ]);
  const entries = useMemo(() => createRefreshEntries(scope.workflow), [scope]);
  const currentScope = useRef(scope);
  const activeWorkspaceRef = useRef<WorkspaceKey>(activeWorkspace);
  // The same dataset can be requested by a poll and a workspace refresh. Lifecycle
  // versions order requests within a lane; this table orders them across lanes.
  const owners = useRef(new Map<RefreshDataKey, AbortSignal>());
  const expired = useRef(false);
  const hasPublishedBootstrapRef = useRef(false);
  const documentVisible = useDocumentVisible();
  const fullRefreshLifecycle = useRequestLifecycle({
    operation: "workstation overview refresh",
    runningMessage: "Refreshing workstation overview, workspaces, and shared evidence.",
    successMessage: "Workstation data refreshed.",
    failureMessage: "Workstation refresh failed.",
    staleMessage: "Older workstation refresh response discarded.",
    maxRetries: 2
  });
  const {
    start: startFullRefresh, invalidate: invalidateFullRefresh, fail: failFullRefresh,
    partial: partialFullRefresh, succeed: succeedFullRefresh
  } = fullRefreshLifecycle;
  const refreshTradingRef = useRef<(options?: { attempt?: number }) => Promise<void>>(async () => {});
  const tradingRefreshLifecycle = useRequestLifecycle({
    operation: "trading workspace refresh",
    runningMessage: "Refreshing trading workspace evidence.",
    successMessage: "Trading workspace refreshed.",
    failureMessage: "Trading workspace refresh failed.",
    staleMessage: "Older trading refresh response discarded.",
    maxRetries: 2,
    onRetry: ({ attempt }) => {
      void refreshTradingRef.current({ attempt });
    }
  });
  const providerRoutingRefreshLifecycle = useRequestLifecycle({
    operation: "provider routing refresh",
    runningMessage: "Refreshing provider-routing evidence.",
    successMessage: "Provider-routing evidence refreshed.",
    failureMessage: "Provider-routing refresh failed.",
    staleMessage: "Older provider-routing response discarded.",
    maxRetries: 2
  });
  const portfolioRefreshLifecycle = useRequestLifecycle({
    operation: "portfolio refresh",
    runningMessage: "Refreshing portfolio positions, brokerage household, and reporting live views.",
    successMessage: "Portfolio and reporting evidence refreshed.",
    failureMessage: "Portfolio refresh failed.",
    staleMessage: "Older portfolio response discarded.",
    maxRetries: 2
  });
  const { start: startTrading, succeed: succeedTrading, fail: failTrading, invalidate: invalidateTrading } = tradingRefreshLifecycle;
  const { start: startPortfolio, succeed: succeedPortfolio, partial: partialPortfolio, invalidate: invalidatePortfolio } = portfolioRefreshLifecycle;
  const { start: startRouting, succeed: succeedRouting, partial: partialRouting, fail: failRouting, invalidate: invalidateRouting } = providerRoutingRefreshLifecycle;
  const [state, setState] = useState<WorkstationDataState>(() => ({
    ...initialState,
    scope,
    refreshStatus: fullRefreshLifecycle.status,
    tradingRefreshStatus: tradingRefreshLifecycle.status,
    providerRoutingRefreshStatus: providerRoutingRefreshLifecycle.status,
    portfolioRefreshStatus: portfolioRefreshLifecycle.status
  }));
  const stateRef = useRef<WorkstationDataState>(state);

  useLayoutEffect(() => {
    stateRef.current = state;
    activeWorkspaceRef.current = activeWorkspace;
  }, [state, activeWorkspace]);

  const invalidatePolls = useCallback((resetStatus = false) => {
    invalidateTrading({ resetStatus });
    invalidatePortfolio({ resetStatus });
    invalidateRouting({ resetStatus });
  }, [invalidateTrading, invalidatePortfolio, invalidateRouting]);

  useLayoutEffect(() => {
    if (scope === currentScope.current) return;
    const sessionChanged = !sameSession(currentScope.current, scope);
    currentScope.current = scope;
    owners.current.clear();
    invalidateFullRefresh({ resetStatus: true });
    invalidatePolls(true);
    if (sessionChanged) {
      expired.current = false;
      hasPublishedBootstrapRef.current = false;
    }
    setState((current) => forScope(current, scope));
  }, [scope, invalidateFullRefresh, invalidatePolls]);

  useEffect(() => {
    setState((current) => ({
      ...current,
      refreshStatus: fullRefreshLifecycle.status,
      tradingRefreshStatus: tradingRefreshLifecycle.status,
      providerRoutingRefreshStatus: providerRoutingRefreshLifecycle.status,
      portfolioRefreshStatus: portfolioRefreshLifecycle.status
    }));
  }, [
    fullRefreshLifecycle.status,
    portfolioRefreshLifecycle.status,
    providerRoutingRefreshLifecycle.status,
    tradingRefreshLifecycle.status
  ]);

  const settleFullRefresh = useCallback((
    token: RequestLifecycleToken,
    settlements: SettledRefreshEntry[]
  ) => {
    if (!settlements.length) {
      invalidateFullRefresh();
      return;
    }
    const outcome = summarizeRefreshSettlements(settlements);
    if (outcome.kind === "success") {
      succeedFullRefresh(token);
      return;
    }

    const error = new Error(outcome.failureMessages.join("; "));
    if (outcome.kind === "partial") {
      partialFullRefresh(token, error, {
        message: `Workstation data partially refreshed (${outcome.fulfilledCount} of ${outcome.totalCount} requests succeeded).`,
        fallback: "Workstation refresh completed with missing evidence."
      });
      return;
    }

    failFullRefresh(token, error, {
      message: "Workstation refresh failed.",
      fallback: "Workstation refresh failed."
    });
  }, [
    failFullRefresh,
    invalidateFullRefresh,
    partialFullRefresh,
    succeedFullRefresh
  ]);

  /** Withdraws every figure: the session is gone, or the host could not confirm it still exists. */
  const quarantineSession = useCallback((reason: unknown) => {
    expired.current = true;
    owners.current.clear();
    hasPublishedBootstrapRef.current = false;
    const message = formatRequestError(reason, "Session unavailable.");
    setState(current => ({
      ...resetSession(current, scope), error: message, loading: false,
      reads: { session: { status: "denied", message, pending: false } }
    }));
    invalidatePolls(true);
    invalidateFullRefresh({ resetStatus: true });
  }, [scope, invalidatePolls, invalidateFullRefresh]);

  /** Siblings may have left before a change of permissions: discard them and restart under the new authority. */
  const restartIfAuthorityChanged = useCallback((next: SessionInfo) => {
    const previous = stateRef.current.session;
    if (!previous || (next.role === previous.role && next.environment === previous.environment)) return;
    owners.current.clear();
    invalidatePolls(true);
    invalidateFullRefresh({ resetStatus: true });
    setAuthorityRevision(revision => revision + 1);
  }, [invalidatePolls, invalidateFullRefresh]);

  // The recheck outlives the read that started it, so it needs the current page's quarantine.
  const mounted = useRef(true);
  const quarantineLatest = useRef(quarantineSession);
  const operatorChanged = useRef(onOperatorChanged);
  useLayoutEffect(() => {
    quarantineLatest.current = quarantineSession;
    operatorChanged.current = onOperatorChanged;
    mounted.current = true;
    return () => { mounted.current = false; };
  }, [quarantineSession, onOperatorChanged]);

  // One data route can answer 401 to a caller whose session is fine. Ask the session itself before
  // clearing the workspace. Reads refused together share one question.
  const sessionRecheck = useRef<{ scope: ReadScope; standing: Promise<boolean> } | null>(null);
  const isSessionStanding = useCallback((refusal: unknown): Promise<boolean> => {
    const running = sessionRecheck.current;
    if (running && sameSession(running.scope, scope)) return running.standing;
    const standing = recheckSession(getSession, undefined, operatorIdentity === undefined
      ? undefined
      : signal => confirmSameOperator(operatorIdentity, getSignedInOperator, signal)).then(
      next => {
        if (mounted.current && sameSession(currentScope.current, scope)) restartIfAuthorityChanged(next);
        return true;
      },
      (reason: unknown) => {
        // This holds even when the operator has moved to another page or account meanwhile.
        if (mounted.current && sameSession(currentScope.current, scope)) {
          const changed = reason instanceof OperatorChangedError;
          quarantineLatest.current(changed || (isApiError(reason) && isAccessLost(reason)) ? reason : refusal);
          // The shell then verifies the caller and opens a fresh workspace for them.
          if (changed) operatorChanged.current?.();
        }
        return false;
      }
    ).finally(() => {
      if (sessionRecheck.current?.standing === standing) sessionRecheck.current = null;
    });
    sessionRecheck.current = { scope, standing };
    return standing;
  }, [scope, operatorIdentity, restartIfAuthorityChanged]);
  // A denied Trading poll also revokes the order figure in older, still-pending batches.
  const orderAccessRevision = useRef(0);
  const readBatch = useCallback(async (
    batch: RefreshEntry[],
    token: RequestLifecycleToken,
    pending: "batch" | "poll" = "batch"
  ): Promise<SettledRefreshEntry[]> => {
    if (!token.isCurrent() || scope !== currentScope.current) return [];
    const orderRevision = orderAccessRevision.current;
    const owns = (entry: RefreshEntry) => token.isCurrent() && scope === currentScope.current
      && owners.current.get(entry.key) === token.signal;
    for (const entry of batch) owners.current.set(entry.key, token.signal);
    token.safeSetState(setState, current => {
      const reads = { ...current.reads };
      for (const entry of batch) reads[entry.key] = { ...reads[entry.key], pending };
      return { ...current, reads };
    });

    const results = await Promise.allSettled(batch.map(async entry => {
      try {
        const value = await entry.start({ signal: token.signal });
        if (entry.key === "session" && owns(entry)) {
          const next = value as SessionInfo | null;
          if (!next) throw new FundAccountScopeError("Session unavailable.");
          restartIfAuthorityChanged(next);
        }
        if (value == null) throw new Error(getRefreshEntryLabel(entry) + " data unavailable.");
        return value;
      } catch (reason) {
        if (owns(entry) && isAccessLost(reason)) {
          // Never wait for slow siblings to settle before quarantining a denied read.
          if (entry.key === "session") {
            quarantineSession(reason);
          } else {
            if (entry.key === "trading") orderAccessRevision.current++;
            const signedOut = isApiError(reason) && reason.status === 401;
            const refusal = signedOut ? new ReadRefusedError({ cause: reason }) : reason;
            // Withdraw the refused read at once; the others wait only for the session's answer.
            token.safeSetState(setState, current => discardRead(current, entry.key, refusal));
            if (signedOut && await isSessionStanding(reason)) throw refusal;
          }
        }
        throw reason;
      }
    }));
    const settlements = batch.flatMap((entry, index) => owns(entry) ? [{ entry, result: results[index] }] : []);
    if (settlements.length === 0) return [];
    const session = settlements.find(({ entry }) => entry.key === "session")?.result;
    if (session?.status === "fulfilled") expired.current = false;
    if (session?.status === "rejected" && (expired.current || !stateRef.current.session)) {
      // A failed sign-in recovery is not an empty successful refresh. None of its
      // sibling requests can establish an authenticated identity.
      const status = expired.current ? "denied" : "failed";
      const message = formatRequestError(session.reason, "Session unavailable.");
      expired.current = true;
      owners.current.clear();
      invalidatePolls(true);
      setState(current => ({
        ...resetSession(current, scope), error: message, loading: false,
        reads: { session: { status, message, pending: false } }
      }));
      return settlements.filter(({ entry }) => entry.key === "session");
    }
    if (expired.current) return [];
    const loadedAt = new Date(Date.now()).toISOString();
    const ordersRevoked = orderRevision !== orderAccessRevision.current;
    token.safeSetState(setState, current => current.scope !== scope
      ? current
      : mergeRefreshSettlements(current, entries, settlements, loadedAt, ordersRevoked));
    return settlements;
  }, [entries, scope, invalidatePolls, quarantineSession, restartIfAuthorityChanged, isSessionStanding]);

  const refresh = useCallback(async (
    options: { includeDeferred?: boolean } = {}
  ) => {
    if (scope !== currentScope.current) return;
    const workspace = activeWorkspaceRef.current;
    const shouldFetchDeferred = options.includeDeferred === true || !hasPublishedBootstrapRef.current;
    invalidatePolls();
    const token = startFullRefresh();
    if (!token) return;
    resetDevelopmentFixtureUsage();
    const loading = !hasPublishedBootstrapRef.current;
    setState(current => {
      const compatible = forScope(current, scope);
      return { ...compatible, loading, providerRoutingRefreshing: false, reads: clearPending(compatible.reads) };
    });

    const primaryEntries = selectPrimaryRefreshEntries(entries, workspace);
    const deferredEntries = entries.filter(entry => !primaryEntries.includes(entry));
    const primaryResults = await readBatch(primaryEntries, token);
    if (!token.isCurrent()) return;

    // The session read is what establishes this load. A status or count read that failed is asked
    // for again on the next visit by itself; treating it as "never loaded" made every workspace
    // change reload all seven workspaces.
    if (primaryResults.some(({ entry, result }) => entry.key === "session" && result.status === "fulfilled")) {
      hasPublishedBootstrapRef.current = true;
    }
    const deferred = !expired.current && shouldFetchDeferred && deferredEntries.length > 0
      ? await readBatch(deferredEntries, token) : [];
    if (token.isCurrent()) settleFullRefresh(token, [...primaryResults, ...deferred]);
  }, [
    entries, scope, startFullRefresh, invalidatePolls, readBatch, settleFullRefresh
  ]);

  const refreshWorkspace = useCallback(async (
    workspace: WorkspaceKey = activeWorkspaceRef.current,
    options: { staleOnly?: boolean } = {}
  ) => {
    if (scope !== currentScope.current) return;
    const selected = selectPrimaryRefreshEntries(entries, workspace);
    const scopedEntries = options.staleOnly
      ? selected.filter(entry => shouldRefreshEntry(entry, stateRef.current))
      : selected;
    if (scopedEntries.length === 0) return;
    const token = startFullRefresh({ runningMessage: "Refreshing active workspace evidence." });
    if (!token) return;
    resetDevelopmentFixtureUsage();
    // A route change can supersede a batch while deferred requests are still pending.
    setState(current => ({ ...current, reads: clearPending(current.reads, true) }));
    const settlements = await readBatch(scopedEntries, token);
    if (token.isCurrent()) settleFullRefresh(token, settlements);
  }, [
    entries, scope, startFullRefresh, readBatch, settleFullRefresh
  ]);

  const previousScope = useRef<ReadScope | null>(null);
  useEffect(() => {
    if (previousScope.current !== scope || !hasPublishedBootstrapRef.current) {
      previousScope.current = scope;
      void refresh();
    } else {
      void refreshWorkspace(activeWorkspace, { staleOnly: true });
    }
  }, [activeWorkspace, scope, refresh, refreshWorkspace]);

  const refreshTrading = useCallback(async (options: { attempt?: number } = {}) => {
    if (scope !== currentScope.current || expired.current) return;
    const token = startTrading({ busyMode: "drop", attempt: options.attempt });
    if (!token) return;
    const [settlement] = await readBatch(entries.filter(entry => entry.key === "trading"), token, "poll");
    if (!token.isCurrent()) return;
    if (settlement?.result.status === "rejected") {
      failTrading(token, settlement.result.reason, {
        fallback: "Trading workspace refresh failed.",
        retry: !isAccessLost(settlement.result.reason)
      });
    } else if (settlement) {
      succeedTrading(token);
    } else {
      invalidateTrading();
    }
  }, [entries, scope, readBatch, startTrading, failTrading,
    succeedTrading, invalidateTrading]);

  useEffect(() => {
    refreshTradingRef.current = refreshTrading;
  }, [refreshTrading]);

  const updateFeatureCapability = useCallback(async (capabilityKey: string, isEnabled: boolean) => {
    if (scope !== currentScope.current || expired.current) return;
    const result = await setFeatureCapability(capabilityKey, isEnabled);
    if (scope !== currentScope.current || expired.current) return;
    setState((current) => ({
      ...current,
      featureCapabilities: result,
      workspaceErrors: withoutWorkspaceError(current.workspaceErrors, "settings"),
      error: current.workspaceErrors.settings === current.error
        ? firstWorkspaceError(withoutWorkspaceError(current.workspaceErrors, "settings")) ?? null
        : current.error
    }));
  }, [scope]);

  const refreshProviderRouting = useCallback(async () => {
    if (scope !== currentScope.current || expired.current) return;
    const token = startRouting({ busyMode: "drop" });
    if (!token) return;
    token.safeSetState(setState, current => ({ ...current, providerRoutingRefreshing: true }));
    const results = await readBatch(entries.filter(entry => ROUTING_KEYS.includes(entry.key)), token, "poll");
    if (!token.isCurrent()) return;
    token.safeSetState(setState, current => ({ ...current, providerRoutingRefreshing: false }));
    const outcome = summarizeRefreshSettlements(results);
    if (!results.length) invalidateRouting();
    else if (outcome.kind === "success") succeedRouting(token);
    else if (outcome.kind === "failure") failRouting(token, new Error(outcome.failureMessages.join("; ")));
    else partialRouting(token, new Error(outcome.failureMessages.join("; ")));
  }, [entries, scope, readBatch, startRouting, invalidateRouting,
    failRouting, partialRouting, succeedRouting]);

  const refreshPortfolio = useCallback(async () => {
    if (scope !== currentScope.current || expired.current) return;
    const token = startPortfolio({ busyMode: "drop" });
    if (!token) return;
    const results = await readBatch(entries.filter(entry => PORTFOLIO_KEYS.includes(entry.key)), token, "poll");
    if (!token.isCurrent()) return;
    const portfolio = results.find(({ entry }) => entry.key === "portfolio")?.result;
    // Only the holdings read advances its timestamp. Other failed reads are
    // reflected independently in workspaceRefresh and workspaceErrors.
    if (!portfolio) invalidatePortfolio();
    else if (portfolio.status === "rejected") {
      partialPortfolio(token, portfolio.reason, { fallback: "Portfolio workspace refresh failed." });
    } else {
      succeedPortfolio(token);
    }
  }, [entries, scope, readBatch, startPortfolio, invalidatePortfolio,
    partialPortfolio, succeedPortfolio]);

  const upsertWorkflowPreset = useCallback((preset: WorkflowPreset) => {
    if (scope !== currentScope.current || expired.current) return;
    setState((current) => {
      const existingLibrary = current.workflowPresets ?? {
        generatedAt: preset.updatedAt,
        presets: []
      };
      const presets = [
        preset,
        ...existingLibrary.presets.filter(
          (item) => item.presetId.toLowerCase() !== preset.presetId.toLowerCase()
        )
      ].sort(compareWorkflowPresets);

      return {
        ...current,
        workflowPresets: {
          ...existingLibrary,
          generatedAt: preset.updatedAt,
          presets
        }
      };
    });
  }, [scope]);

  usePollingInterval(refreshTrading, resolveTradingPollingInterval(activeWorkspace, documentVisible));
  usePollingInterval(refreshProviderRouting, resolveProviderRoutingPollingInterval(activeWorkspace, documentVisible));
  usePollingInterval(refreshPortfolio, resolvePortfolioPollingInterval(activeWorkspace, documentVisible));

  // Render only compatible evidence, even before layout effects invalidate old requests.
  const visible = forScope(state, scope);
  const workspaceRefresh = summarizeWorkspaceReads(visible, entries, activeWorkspace);
  const read = visible.reads.trading;
  const tradingReadStatus: WorkspaceReadStatus = visible.reads.session?.message && !visible.session
    ? visible.reads.session.status ?? "unavailable"
    : read?.status ?? (read?.pending || visible.loading || activeWorkspace === "trading" ? "loading" : "unavailable");
  const accountingReadStatus: WorkspaceReadStatus = visible.reads.accounting?.status
    ?? (visible.reads.accounting?.pending ? "loading" : "unavailable");
  const reportingReadStatus: WorkspaceReadStatus = visible.reads.reporting?.status
    ?? (visible.reads.reporting?.pending || visible.loading ? "loading" : "unavailable");
  const providerAuthorityCurrent = visible.reads.providerConnections?.status === "available"
    && visible.reads.providerRoutingConnections?.status === "available";
  const { reads: _reads, scope: _scope, ...published } = visible;
  return { ...published, workspaceRefresh, providerAuthorityCurrent, tradingReadStatus, accountingReadStatus, reportingReadStatus, refresh, refreshWorkspace, refreshTrading, refreshPortfolio, refreshProviderRouting, updateFeatureCapability, upsertWorkflowPreset };
}

const ROUTING_KEYS: RefreshDataKey[] = ["providerConnections", "providerReadiness", "providerRoutingConnections", "providerRoutingBindings", "providerRoutingTrustSnapshots"];
const PORTFOLIO_KEYS: RefreshDataKey[] = ["portfolio", "portfolioMultiAssetCoverage", "brokeragePortfolio", "reporting"];

function isAccessLost(reason: unknown) {
  return reason instanceof FundAccountScopeError || reason instanceof ReadRefusedError || (isApiError(reason) && (reason.status === 401 || reason.status === 403));
}

function clearPending(reads: WorkstationDataState["reads"], keepPolls = false) {
  const next = { ...reads };
  for (const key of Object.keys(next) as RefreshDataKey[]) {
    const read = next[key];
    if (read?.pending && !(keepPolls && read.pending === "poll")) next[key] = { ...read, pending: false };
  }
  return next;
}

function resetSession(state: WorkstationDataState, scope: ReadScope): WorkstationDataState {
  return {
    ...initialState,
    scope,
    refreshStatus: state.refreshStatus,
    tradingRefreshStatus: state.tradingRefreshStatus,
    providerRoutingRefreshStatus: state.providerRoutingRefreshStatus,
    portfolioRefreshStatus: state.portfolioRefreshStatus
  };
}

function discardRead(state: WorkstationDataState, key: RefreshDataKey, reason?: unknown): WorkstationDataState {
  const reads = { ...state.reads };
  delete reads[key];
  if (reason) reads[key] = {
    status: reason instanceof FundAccountScopeError ? "unavailable" : "denied",
    pending: false, message: formatRequestError(reason, "Access unavailable.")
  };
  const next = { ...state, reads };
  assignRefreshValue(next, key, null);
  if (key === "trading" && reason && next.crossScreenCounts) {
    next.crossScreenCounts = { ...next.crossScreenCounts, openOrders: null };
  }
  const figure = asFigureSource(key);
  if (figure) {
    next.figureSourceScope = { ...state.figureSourceScope };
    next.figureSourceLoadedAt = { ...state.figureSourceLoadedAt };
    delete next.figureSourceScope[figure];
    delete next.figureSourceLoadedAt[figure];
    next.figureSourcesStale = withoutStaleFigures(state.figureSourcesStale, figure);
  }
  return next;
}

function sameSession(previous: ReadScope, next: ReadScope) {
  return previous.sessionKey === next.sessionKey && previous.authorityRevision === next.authorityRevision;
}

function forScope(state: WorkstationDataState, scope: ReadScope): WorkstationDataState {
  if (state.scope === scope) return state;
  if (!sameSession(state.scope, scope)) return resetSession(state, scope);
  let next = discardRead(state, "workflowSummary");
  if (state.scope.workflow.fundAccountId !== scope.workflow.fundAccountId) {
    for (const key of ["trading", "portfolio", "crossScreenCounts"] as const) {
      next = discardRead(next, key);
    }
  }
  return { ...next, scope, workflowError: null, error: null, workspaceErrors: {}, reads: clearPending(next.reads) };
}

function summarizeWorkspaceReads(state: WorkstationDataState, entries: RefreshEntry[], workspace: WorkspaceKey): WorkspaceRefresh {
  const relevant = selectPrimaryRefreshEntries(entries, workspace);
  const reads = relevant.map(({ key }) => state.reads[key]);
  const failures = reads.filter(read => read?.message);
  const primary = workspace === "settings" ? undefined : state.reads[workspace];
  const lastSucceededAt = workspace === "settings"
    ? relevant.filter(entry => entry.category === "workspace").map(entry => state.reads[entry.key]?.lastSucceededAt ?? "").sort().at(-1) || null
    : primary?.lastSucceededAt ?? null;
  const core = relevant.filter(entry => entry.workspaceKeys?.includes(workspace));
  const failed = primary?.message || (core.length > 0 && core.every(entry => state.reads[entry.key]?.message));
  const phase = state.reads.session?.message && !state.session ? "failed"
    : reads.some(read => read?.pending) ? "refreshing"
      : failed ? "failed"
        : failures.length ? "partial" : lastSucceededAt ? "succeeded" : "idle";
  return { phase, lastSucceededAt };
}

function createRefreshEntries(workflowSummaryScope: ReadScope["workflow"]): RefreshEntry[] {
  const portfolioAccountId = portfolioAccountKey(workflowSummaryScope.fundAccountId);
  return [
    { key: "session", category: "bootstrap", start: (requestOptions) => getSession(requestOptions) },
    { key: "overview", category: "bootstrap", start: (requestOptions) => getSystemStatus(requestOptions) },
    // Loaded on every route, like the overview, so Settings and the shell show the same counts as
    // the workspaces that hold the source lists.
    {
      key: "crossScreenCounts",
      category: "bootstrap",
      figureScope: portfolioAccountId,
      start: (requestOptions) => getCrossScreenCounts(accountForRead(portfolioAccountId), requestOptions)
    },
    { key: "strategy", category: "workspace", workspaceKeys: ["strategy"], start: (requestOptions) => getStrategyWorkspace(requestOptions) },
    {
      key: "trading",
      category: "workspace",
      workspaceKeys: ["trading"],
      figureScope: portfolioAccountId,
      start: (requestOptions) => getTradingWorkspace({ ...requestOptions, fundAccountId: accountForRead(portfolioAccountId) })
    },
    {
      key: "portfolio",
      category: "workspace",
      workspaceKeys: ["portfolio"],
      alsoLoadFor: ["trading", "settings"],
      figureScope: portfolioAccountId,
      start: (requestOptions) => getPortfolioWorkspace({ ...requestOptions, fundAccountId: portfolioAccountId })
    },
    {
      key: "portfolioMultiAssetCoverage",
      category: "workspace",
      workspaceKeys: ["portfolio", "accounting"],
      start: (requestOptions) => getPortfolioMultiAssetCoverage(requestOptions)
    },
    { key: "data", category: "workspace", workspaceKeys: ["data"], start: (requestOptions) => getDataWorkspace(requestOptions) },
    {
      key: "accounting",
      category: "workspace",
      workspaceKeys: ["accounting"],
      alsoLoadFor: ["reporting"],
      start: (options) => getAccountingWorkspace({ ...options, allowDevelopmentFallback: false })
    },
    {
      key: "reporting",
      category: "workspace",
      workspaceKeys: ["reporting"],
      start: (options) => getReportingWorkspace({ ...options, allowDevelopmentFallback: false })
    },
    { key: "brokerageConnection", category: "workspace", workspaceKeys: ["settings", "portfolio"], start: (requestOptions) => getAlpacaConnectionStatus(requestOptions) },
    {
      key: "robinhoodConnection",
      category: "workspace",
      workspaceKeys: ["settings", "portfolio"],
      start: (requestOptions) => getRobinhoodConnectionStatus(requestOptions)
    },
    {
      key: "providerConnections",
      category: "workspace",
      workspaceKeys: ["settings", "data"],
      start: (options) => getProviderConnections({ ...options, allowDevelopmentFallback: false })
    },
    { key: "providerReadiness", category: "workspace", workspaceKeys: ["settings", "data"], start: (requestOptions) => getProviderReadiness(requestOptions) },
    {
      key: "providerRoutingConnections",
      category: "workspace",
      workspaceKeys: ["settings"],
      alsoLoadFor: ["data"],
      start: (options) => getProviderRoutingConnections({ ...options, allowDevelopmentFallback: false })
    },
    { key: "providerRoutingBindings", category: "workspace", workspaceKeys: ["settings"], start: (requestOptions) => getProviderRoutingBindings(requestOptions) },
    {
      key: "providerRoutingTrustSnapshots",
      category: "workspace",
      workspaceKeys: ["settings"],
      start: (requestOptions) => getProviderRoutingTrustSnapshots(requestOptions)
    },
    { key: "rolePermissionCatalog", category: "workspace", workspaceKeys: ["settings"], start: (requestOptions) => getRolePermissionCatalog(requestOptions) },
    { key: "securityAssetProfiles", category: "workspace", workspaceKeys: ["settings", "data"], start: (requestOptions) => getSecurityAssetProfiles(requestOptions) },
    { key: "ledgerMappingWorkbench", category: "workspace", workspaceKeys: ["settings"], start: (requestOptions) => getLedgerMappingWorkbench(requestOptions) },
    { key: "operationsApprovalPolicyMatrix", category: "workspace", workspaceKeys: ["settings"], start: (requestOptions) => getOperationsApprovalPolicyMatrix(requestOptions) },
    { key: "operationsCloseCalendar", category: "workspace", workspaceKeys: ["settings"], start: (requestOptions) => getOperationsCloseCalendar({}, requestOptions) },
    { key: "brokeragePortfolio", category: "workspace", workspaceKeys: ["portfolio"], start: (requestOptions) => getBrokerageHouseholdPortfolio("alpaca", requestOptions) },
    {
      key: "workflowSummary",
      category: "workflow",
      start: (requestOptions) => getWorkstationWorkflowSummary({
        hasOperatingContext: workflowSummaryScope.hasOperatingContext,
        operatingContext: workflowSummaryScope.operatingContext ?? undefined,
        fundProfileId: workflowSummaryScope.fundProfileId ?? undefined,
        fundAccountId: accountForRead(portfolioAccountId),
        fundDisplayName: workflowSummaryScope.fundDisplayName ?? undefined,
        signal: requestOptions.signal
      })
    },
    { key: "workflowLibrary", category: "workflow", start: (requestOptions) => getWorkflowLibrary(requestOptions) },
    { key: "workflowPresets", category: "workflow", start: (requestOptions) => getWorkflowPresets(requestOptions) },
    // Loaded on every workspace: feature switches gate surfaces outside Settings (the command
    // palette's workflows, Security Master review queues on Accounting).
    { key: "featureCapabilities", category: "workflow", start: (requestOptions) => getFeatureCapabilities(requestOptions) }
  ];
}

function selectPrimaryRefreshEntries(entries: RefreshEntry[], activeWorkspace: WorkspaceKey): RefreshEntry[] {
  return entries.filter((entry) => (
    entry.category === "bootstrap"
    || entry.category === "workflow"
    || entry.workspaceKeys?.includes(activeWorkspace) === true
    || entry.alsoLoadFor?.includes(activeWorkspace) === true
  ));
}

function summarizeRefreshSettlements(settlements: SettledRefreshEntry[]) {
  const failures = settlements.filter((
    settlement
  ): settlement is SettledRefreshEntry & { result: PromiseRejectedResult } => (
    settlement.result.status === "rejected"
  ));
  const fulfilledCount = settlements.length - failures.length;
  return {
    kind: failures.length === 0
      ? "success" as const
      : fulfilledCount === 0
        ? "failure" as const
        : "partial" as const,
    fulfilledCount,
    totalCount: settlements.length,
    failureMessages: failures.map(({ entry, result }) => formatRequestError(
      result.reason,
      `${getRefreshEntryLabel(entry)} request failed.`
    ))
  };
}

function asFigureSource(key: RefreshDataKey): FigureSourceKey | null {
  return (FIGURE_SOURCE_KEYS as readonly string[]).includes(key) ? key as FigureSourceKey : null;
}

function withStaleFigures(stale: readonly FigureSourceKey[], source: FigureSourceKey): readonly FigureSourceKey[] {
  return stale.includes(source) ? stale : [...stale, source];
}

function withoutStaleFigures(stale: readonly FigureSourceKey[], source: FigureSourceKey): readonly FigureSourceKey[] {
  return stale.includes(source) ? stale.filter((key) => key !== source) : stale;
}

function mergeRefreshSettlements(
  current: WorkstationDataState,
  entries: RefreshEntry[],
  settlements: SettledRefreshEntry[],
  loadedAt: string,
  ordersRevoked: boolean
): WorkstationDataState {
  let next: WorkstationDataState = {
    ...current,
    loading: current.loading && !settlements.some(({ entry }) => entry.key === "session"),
    reads: { ...current.reads },
    figureSourceLoadedAt: { ...current.figureSourceLoadedAt },
    figureSourceScope: { ...current.figureSourceScope },
    usingDevelopmentFixtures: current.usingDevelopmentFixtures || hasDevelopmentFixtureUsage()
  };

  for (const { entry, result } of settlements) {
    const key = entry.key;
    const figure = asFigureSource(key);
    if (result.status === "fulfilled") {
      assignRefreshValue(next, key, result.value);
      next.reads[key] = { status: "available", pending: false, lastSucceededAt: loadedAt };
      if (figure) {
        next.figureSourceLoadedAt[figure] = loadedAt;
        next.figureSourcesStale = withoutStaleFigures(next.figureSourcesStale, figure);
        if (entry.figureScope !== undefined) next.figureSourceScope[figure] = entry.figureScope;
      }
    } else if (isAccessLost(result.reason)) {
      next = discardRead(next, key, result.reason);
    } else {
      const message = formatRequestError(result.reason, getRefreshEntryLabel(entry) + " request failed.");
      next.reads[key] = { ...next.reads[key], pending: false, status: "failed", message };
      if (figure) next.figureSourcesStale = withStaleFigures(next.figureSourcesStale, figure);
    }
  }

  if (next.crossScreenCounts && (ordersRevoked || next.reads.trading?.status === "denied" || next.reads.trading?.status === "unavailable")) {
    next.crossScreenCounts = { ...next.crossScreenCounts, openOrders: null };
  }

  // A successful sibling read or unrelated workspace refresh cannot clear another
  // dataset's failure, even when both datasets contribute to the same workspace.
  next.workspaceErrors = {};
  next.workflowError = null;
  let bootstrapError: string | null = null;
  for (const entry of entries) {
    const message = next.reads[entry.key]?.message;
    if (!message) continue;
    if (entry.category === "workspace") {
      for (const key of entry.workspaceKeys ?? []) appendWorkspaceError(next.workspaceErrors, key, message);
    } else if (entry.category === "workflow") {
      next.workflowError ??= message;
    } else {
      bootstrapError ??= message;
    }
  }
  next.error = firstWorkspaceError(next.workspaceErrors) ?? bootstrapError;
  return next;
}

function shouldRefreshEntry(entry: RefreshEntry, current: WorkstationDataState) {
  const source = asFigureSource(entry.key);
  if (source && entry.figureScope !== undefined && entry.figureScope !== current.figureSourceScope[source]) return true;
  const read = current.reads[entry.key];
  return read?.status !== "available" || !read.lastSucceededAt || Date.now() - Date.parse(read.lastSucceededAt) > WORKSPACE_REFRESH_STALE_MS;
}

function assignRefreshValue(state: WorkstationDataState, key: RefreshDataKey, value: unknown) {
  switch (key) {
    case "session":
      state.session = value as SessionInfo;
      break;
    case "overview":
      state.overview = value as SystemOverviewResponse;
      break;
    case "crossScreenCounts":
      state.crossScreenCounts = value as WorkstationCrossScreenCounts;
      break;
    case "strategy":
      state.strategy = value as StrategyWorkspaceResponse;
      break;
    case "trading":
      state.trading = value as TradingWorkspaceResponse;
      break;
    case "portfolio":
      state.portfolio = value as PortfolioWorkspaceResponse;
      break;
    case "portfolioMultiAssetCoverage":
      state.portfolioMultiAssetCoverage = value as MultiAssetCoverageSummary;
      break;
    case "data":
      state.data = value as DataWorkspaceResponse;
      break;
    case "accounting":
      state.accounting = value as AccountingWorkspaceResponse;
      break;
    case "reporting":
      state.reporting = value as ReportingWorkspaceResponse;
      break;
    case "brokerageConnection":
      state.brokerageConnection = value as BrokerageConnectionStatus;
      break;
    case "robinhoodConnection":
      state.robinhoodConnection = value as BrokerageConnectionStatus;
      break;
    case "providerConnections":
      state.providerConnections = value as ProviderConnectionRow[];
      break;
    case "providerReadiness":
      state.providerReadiness = value as ProviderReadinessSummary;
      break;
    case "providerRoutingConnections":
      state.providerRoutingConnections = value as ProviderRoutingConnection[];
      break;
    case "providerRoutingBindings":
      state.providerRoutingBindings = value as ProviderRoutingBinding[];
      break;
    case "providerRoutingTrustSnapshots":
      state.providerRoutingTrustSnapshots = value as ProviderRoutingTrustSnapshot[];
      break;
    case "rolePermissionCatalog":
      state.rolePermissionCatalog = value as RolePermissionCatalog;
      break;
    case "securityAssetProfiles":
      state.securityAssetProfiles = value as SecurityAssetProfileDefinition[];
      break;
    case "ledgerMappingWorkbench":
      state.ledgerMappingWorkbench = value as LedgerMappingWorkbench;
      break;
    case "operationsApprovalPolicyMatrix":
      state.operationsApprovalPolicyMatrix = value as OperationsApprovalPolicyMatrix;
      break;
    case "operationsCloseCalendar":
      state.operationsCloseCalendar = value as OperationsCloseCalendar;
      break;
    case "brokeragePortfolio":
      state.brokeragePortfolio = value as BrokerageHouseholdPortfolio;
      break;
    case "workflowLibrary":
      state.workflowLibrary = value as WorkflowLibrary;
      break;
    case "workflowPresets":
      state.workflowPresets = value as WorkflowPresetLibrary;
      break;
    case "workflowSummary":
      state.workflowSummary = value as OperatorWorkflowHomeSummary;
      break;
    case "featureCapabilities":
      state.featureCapabilities = value as FeatureCapabilitySettingsResponse;
      break;
  }
}

function getRefreshEntryLabel(entry: RefreshEntry): string {
  if (entry.category === "bootstrap") {
    return "Workstation bootstrap";
  }

  if (entry.category === "workflow") {
    return "Workflow library";
  }

  return "Workspace";
}

function usePollingInterval(callback: () => void | Promise<void>, intervalMs: number | null) {
  const callbackRef = useRef(callback);

  useEffect(() => {
    callbackRef.current = callback;
  }, [callback]);

  useEffect(() => {
    if (intervalMs === null) {
      return undefined;
    }

    const id = window.setInterval(() => {
      void callbackRef.current();
    }, intervalMs);
    return () => window.clearInterval(id);
  }, [intervalMs]);
}

function useDocumentVisible() {
  const [documentVisible, setDocumentVisible] = useState(readDocumentVisible);

  useEffect(() => {
    const handleVisibilityChange = () => setDocumentVisible(readDocumentVisible());
    document.addEventListener("visibilitychange", handleVisibilityChange);
    return () => document.removeEventListener("visibilitychange", handleVisibilityChange);
  }, []);

  return documentVisible;
}

function readDocumentVisible() {
  return typeof document === "undefined" || document.visibilityState !== "hidden";
}

function resolveTradingPollingInterval(activeWorkspace: WorkspaceKey, documentVisible: boolean) {
  return documentVisible && activeWorkspace === "trading" ? 30_000 : null;
}

function resolveProviderRoutingPollingInterval(activeWorkspace: WorkspaceKey, documentVisible: boolean) {
  return documentVisible && (activeWorkspace === "data" || activeWorkspace === "settings") ? 30_000 : null;
}

function resolvePortfolioPollingInterval(activeWorkspace: WorkspaceKey, documentVisible: boolean) {
  if (!documentVisible) {
    return null;
  }

  if (activeWorkspace === "portfolio") {
    return 5_000;
  }

  return activeWorkspace === "trading" || activeWorkspace === "accounting" || activeWorkspace === "reporting"
    ? 30_000
    : null;
}

function formatRequestError(reason: unknown, fallback: string): string {
  return describeApiError(reason, fallback).summary;
}

function appendWorkspaceError(errors: WorkspaceErrorMap, key: WorkspaceKey, message: string) {
  const current = errors[key];
  if (!current) {
    errors[key] = message;
    return;
  }

  if (current.split("; ").includes(message)) {
    return;
  }

  errors[key] = `${current}; ${message}`;
}

function withoutWorkspaceError(errors: WorkspaceErrorMap, key: WorkspaceKey): WorkspaceErrorMap {
  if (!(key in errors)) {
    return errors;
  }

  const next = { ...errors };
  delete next[key];
  return next;
}

function firstWorkspaceError(errors: WorkspaceErrorMap): string | undefined {
  return Object.values(errors).find((value): value is string => Boolean(value));
}

function compareWorkflowPresets(left: WorkflowPreset, right: WorkflowPreset) {
  if (left.isPinned !== right.isPinned) {
    return left.isPinned ? -1 : 1;
  }

  const leftUsed = Date.parse(left.lastUsedAt ?? "") || 0;
  const rightUsed = Date.parse(right.lastUsedAt ?? "") || 0;
  if (leftUsed !== rightUsed) {
    return rightUsed - leftUsed;
  }

  const leftUpdated = Date.parse(left.updatedAt) || 0;
  const rightUpdated = Date.parse(right.updatedAt) || 0;
  if (leftUpdated !== rightUpdated) {
    return rightUpdated - leftUpdated;
  }

  return left.name.localeCompare(right.name);
}
