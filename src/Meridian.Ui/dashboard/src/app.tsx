import { CloseReturnLink } from "@/components/meridian/close-return-link";
import { PersonalContext, usePersonalWorkstation } from "@/components/meridian/personal-workstation";
import { PersonalDrawer } from "@/components/meridian/personal-drawer";
import { Component, lazy, memo, Suspense, useCallback, useEffect, useMemo, useRef, useState, type ErrorInfo, type ReactNode } from "react";
import { ArrowRight } from "lucide-react";
import { Link, Navigate, Route, Routes, useLocation, useNavigate } from "react-router-dom";
import { OrderRecoveryProvider } from "@/hooks/order-recovery";
import { useWorkstationOperator } from "@/hooks/use-workstation-operator";
import "@/styles/app-shell.css";
import { meridianBrandAssets } from "@/design-system/assets";
import {
  buildAppShellViewState,
  isAppShellEditableShortcutTarget,
  resolveAppShellCommandPaletteShortcut
} from "@/app-shell.view-model";
import {
  appendOperatingScopeToRoute,
  buildOperatingScopeFromSearch,
  carryOperatingScopeIntoSearch,
  completeScopeSearch,
  describeOperatingScopeForRoute,
  hasExplicitRecordScope,
  operatingScopeApplicabilityForRoute,
  operatingScopeDimensionsForRoute,
  readOperatingScopeFromSearch,
  removeOperatingScopeFromSearch,
  type AppShellOperatingScopeInput
} from "@/app-shell.operating-scope";
import { StrategyReturn } from "@/features/strategy-workspace/return-link";
import { createResearchEdits } from "@/features/strategy-workspace/edits";
import { CommandPalette } from "@/components/meridian/command-palette";
import { KeyboardShortcutsSheet } from "@/components/meridian/keyboard-shortcuts-sheet";
import { ConfirmationHost } from "@/components/meridian/confirmation-host";
import { InvestigationsDialog } from "@/components/meridian/investigations-dialog";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import { ScopeBarAccountPicker } from "@/components/meridian/scope-bar-account-picker";
import { getGlobalKeyBinding, matchesKeyCombo } from "@/lib/keymap";
import { ScopePicker } from "@/components/meridian/scope-picker";
import { collectScopeFundAccounts, type ScopeFundAccountOption } from "@/lib/operating-scope/fund-accounts";
import { scopeValueLabels } from "@/lib/operating-scope/structure-options";
import { useScopeStructure } from "@/lib/operating-scope/use-scope-structure";
import { FundScopeNarrowingProvider, type FundScopeNarrowingContextValue } from "@/lib/operating-scope/fund-scope-context";
import {
  compactOperatingScope,
  hasExplicitlyClearedOperatingScope,
  hasOperatingScopeValues,
  mergeOperatingScopes,
  operatingScopesEqual,
  readStoredOperatingScope,
  writeStoredOperatingScope
} from "@/lib/operating-scope/persistence";
import { WorkflowContextDisclosure } from "@/components/meridian/workflow-context-disclosure";
import { OperatingScopeBar } from "@/components/meridian/operating-scope-bar";
import { WorkspaceViewsMenu } from "@/components/meridian/workspace-views-menu";
import { WorkspaceStatus } from "@/components/meridian/workspace-status";
import { SectionDescriptionPreferences } from "@/components/ui/section-description";
import { EntityInspectorProvider } from "@/components/meridian/entity-inspector";
import { MetricPassportSessionProvider } from "@/components/meridian/metric-passport";
import { AmountPassportProvider } from "@/components/meridian/amount-passport";
import { WorkspaceReadFailure } from "@/components/meridian/workspace-read-failure";
import { WorkspaceHeader } from "@/components/meridian/workspace-header";
import { RecordWorkspaceHandoff } from "@/components/meridian/record-identity-spine";
import { readRecordWorkspaceContext, withoutRecordWorkspaceContext } from "@/lib/record-workspace-context";
import { CompanionPaneWindow } from "@/components/meridian/companion-pane-window";
import { LayoutSwitcher } from "@/components/meridian/layout-switcher";
import { isCompanionPaneRoute, openCompanionPane } from "@/lib/companion-pane/pane-window";
import { FEATURE_CAPABILITY_KEYS, isFeatureCapabilityEnabled } from "@/lib/feature-capabilities";
import { setOpenCompanionPaneIds } from "@/lib/companion-pane/open-registry";
import { broadcastCompanionState } from "@/lib/companion-pane/opener-broadcast";
import { applySessionDensity } from "@/lib/density";
import {
  FundAccountScopeSelectionProvider,
  ScopePickerOpenerProvider,
  type FundAccountScopeSelection
} from "@/lib/operating-scope/scope-picker-context";
import { OperatingScopeLabelProvider } from "@/lib/operating-scope/scope-label-context";
import { OperatingFundAccountProvider } from "@/lib/operating-scope/operating-fund-account-context";
import { readRecentScopes, rememberRecentScope } from "@/lib/operating-scope/recent-scopes";
import { CrossScreenCountsProvider } from "@/lib/cross-screen-counts-context";
import { PageTrustProvider, usePageTrustRegistry } from "@/lib/page-trust-context";
import { useDroppedEvents } from "@/lib/use-dropped-events";
import { ShellStatusSignalsProvider } from "@/lib/shell-status-signals-context";
import { deriveWorkspaceFigureContext, WorkspaceFigureContextProvider } from "@/lib/workspace-figure-context";
import { buildLayoutRestorePlan, readUserLayouts, type LayoutRestorePlan } from "@/lib/saved-layouts";
import { WorkspaceNav } from "@/components/meridian/workspace-nav";
import { Skeleton } from "@/components/data/skeleton";
import type { BreadcrumbItem } from "@/components/ui/breadcrumb";
import { buildWorkstationBreadcrumbs } from "@/lib/workstation-breadcrumbs";
import { Button } from "@/components/ui/button";
import { PanelSurface } from "@/components/ui/panel-surface";
import {
  Sheet,
  SheetBody,
  SheetCloseButton,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle
} from "@/components/ui/sheet";
import { StatusBanner } from "@/components/ui/status-banner";
import { ToastProvider } from "@/components/ui/toast";
import { KpiProvider } from "@/lib/kpi-context";
import { useWorkstationData } from "@/hooks/use-workstation-data";
import { markWorkflowPresetUsed, pinWorkflowPreset } from "@/lib/api";
import { getOperatorScopePreference, saveOperatorScopePreference } from "@/lib/api/operator-workstation.api";
import { showPreferencesNeedSignIn } from "@/lib/operator-preference-events";
import { startOperatorPreferenceSync } from "@/lib/operator-preferences-sync";
import {
  useCommandPaletteActions,
  type CommandPaletteActionItem
} from "@/components/meridian/command-palette.actions";
import { CopyLinkButton } from "@/components/meridian/copy-link-button";
import { SaveViewButton } from "@/components/meridian/save-view-dialog";
import { NotificationCenter } from "@/components/meridian/notification-center";
import { ActivityCenter } from "@/components/meridian/activity-center";
import { DegradedModeBanner } from "@/components/meridian/degraded-mode-banner";
import { resolveWorkstationDataProvenance } from "@/app-shell.data-provenance-badge";
import { resolveShellFreshness } from "@/app-shell.trust-strip";
import { WorkspaceSectionNav } from "@/components/meridian/workspace-section-nav";
import { PageReadinessNotice } from "@/features/setup-assistant/page-readiness-notice";
import { recordRecentPage, togglePinnedPage, useSavedPages } from "@/lib/recent-pages";
import { useInvestigationFigurePin, useInvestigationsSource } from "@/lib/investigations-source";
import { DesignSystemMasthead } from "@/design-system/masthead";
import {
  WorkstationStatusBar,
  buildWorkstationStatusItems
} from "@/components/meridian/workstation-status-bar";
import { ActivityLogProvider } from "@/lib/activity-log/store";
import {
  OnboardingCoachMark,
  useOnboardingTour
} from "@/components/meridian/onboarding-tour";
import { ActivationHeaderProgress } from "@/features/first-run/activation-progress";
import { WorkstationUtilities } from "@/components/meridian/workstation-utilities";
import { countAttention } from "@/lib/attention-items";
import { useOperatorTriageInbox } from "@/components/meridian/use-operator-triage-inbox";
import { PriceAlertsProvider } from "@/lib/price-alerts/service";
import {
  reportWorkstationRouteError,
  type WorkstationRouteErrorContext
} from "@/lib/route-error-telemetry";
import {
  DATA_WORKSTATION_SCREEN_ROUTES,
  PORTFOLIO_WORKSTATION_SCREEN_ROUTES,
  SETTINGS_PROVIDER_SCREEN_ROUTE_PATTERNS,
  SETTINGS_WORKSTATION_SCREEN_ROUTES,
  STRATEGY_WORKSTATION_SCREEN_ROUTES,
  TRADING_WORKSTATION_SCREEN_ROUTES,
  legacyWorkspaceRedirect
} from "@/lib/workspace";
import {
  DAILY_CONTROL_TOWER_DESCRIPTION,
  DAILY_CONTROL_TOWER_LABEL,
  resolveWorkstationRoutePresentation,
  type WorkstationRoutePresentation
} from "@/lib/workstation-route-presentation";
import type { WorkspaceSummary } from "@/types";
import { ActivationStatusGate } from "@/features/first-run/activation-status-gate";
import { FirstRunScreen } from "@/features/first-run/first-run-screen";
import type { FirstRunStatus } from "@/features/first-run/types";
import { apiGetJson } from "@/lib/api";
import { closeWorkspaceRedirect } from "@/lib/workstation-close-routing";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { WORKSTATION_API_ENDPOINTS } from "@/lib/workstation-endpoints";
import { HostUnreachableGate, importStrategyBuilder } from "@/components/meridian/host-unreachable-gate";
import { hasStoredStrategyDrafts, strategyDraftOwner, StrategyDraftOwnerContext } from "@/lib/strategy-draft-storage";
import { getLocalStorage } from "@/lib/theme";

// Lazy route modules and data-backed panels often mount hash targets after the
// shell route change. Wait briefly before falling back to the workbench landmark,
// then always disconnect the MutationObserver on a longer watchdog.
const ROUTE_FOCUS_FALLBACK_DELAY_MS = 4_000;
const ROUTE_FOCUS_WATCHDOG_DELAY_MS = 15_000;

type FirstRunLoadState =
  | { phase: "loading"; status: null }
  | { phase: "loaded"; status: FirstRunStatus }
  | { phase: "failed"; status: null; error: unknown };

const DataScreen = lazy(() => import("@/screens/data-screen").then((module) => ({ default: memo(module.DataScreen) })));
const TodayScreen = lazy(() => import("@/screens/today-screen").then((module) => ({ default: memo(module.TodayScreen) })));
const ImportStartScreen = lazy(() => import("@/screens/import-start-screen").then((module) => ({ default: module.ImportStartScreen })));
const InstrumentDossierScreen = lazy(() => import("@/screens/instrument-dossier-screen").then((module) => ({ default: module.InstrumentDossierScreen })));
const EvidenceWorkbenchScreen = lazy(() => import("@/screens/evidence-workbench-screen").then((module) => ({ default: module.EvidenceWorkbenchScreen })));
const AccountingScreen = lazy(() => import("@/screens/accounting-screen").then((module) => ({ default: memo(module.AccountingScreen) })));
const AccountingTrialBalanceFileScreen = lazy(() => import("@/screens/accounting-trial-balance-file-screen").then((module) => ({ default: module.AccountingTrialBalanceFileScreen })));
const FundFeesScreen = lazy(() => import("@/screens/fund-fees-screen").then((module) => ({ default: module.FundFeesScreen })));
const PostedPriceChangesScreen = lazy(() => import("@/screens/posted-price-changes-screen").then((module) => ({ default: module.PostedPriceChangesScreen })));
const FixedAssetsScreen = lazy(() => import("@/screens/fixed-assets-screen").then((module) => ({ default: module.FixedAssetsScreen })));
const FamilyOfficeScreen = lazy(() => import("@/screens/family-office-screen").then((module) => ({ default: module.FamilyOfficeScreen })));
const PortfolioHoldingsMigrationScreen = lazy(() => import("@/screens/portfolio-holdings-migration-screen").then((module) => ({ default: module.PortfolioHoldingsMigrationScreen })));
const PortfolioAccountActivityScreen = lazy(() => import("@/screens/portfolio-account-activity-screen").then((module) => ({ default: module.PortfolioAccountActivityScreen })));
const PortfolioTaxLotsScreen = lazy(() => import("@/screens/portfolio-tax-lots-screen").then((module) => ({ default: module.PortfolioTaxLotsScreen })));
const LoanBookScreen = lazy(() => import("@/screens/loan-book-screen").then((module) => ({ default: module.LoanBookScreen })));
const NavComparisonScreen = lazy(() => import("@/screens/nav-comparison-screen").then((module) => ({ default: module.NavComparisonScreen })));
const ObligationAgendaScreen = lazy(() => import("@/screens/obligation-agenda-screen").then((module) => ({ default: module.ObligationAgendaScreen })));
const CashLadderScreen = lazy(() => import("@/screens/cash-ladder-screen").then((module) => ({ default: module.CashLadderScreen })));
const MarketDataScreen = lazy(() => import("@/screens/market-data-screen").then((module) => ({ default: module.MarketDataScreen })));
const OperatorReadinessConsole = lazy(() => import("@/screens/operator-readiness-console").then((module) => ({ default: memo(module.OperatorReadinessConsole) })));
const OperationsContinuityScreen = lazy(() => import("@/screens/operations-continuity-screen").then((module) => ({ default: module.OperationsContinuityScreen })));
const JournalEntryDetailScreen = lazy(() => import("@/screens/journal-entry-detail-screen").then((module) => ({ default: module.JournalEntryDetailScreen })));
const AssetDetailScreen = lazy(() => import("@/screens/asset-detail-screen").then((module) => ({ default: module.AssetDetailScreen })));
const AccountDetailScreen = lazy(() => import("@/screens/finance-standard-pages-screen").then((module) => ({ default: module.AccountDetailScreen })));
const ApprovalInboxScreen = lazy(() => import("@/screens/finance-standard-pages-screen").then((module) => ({ default: module.ApprovalInboxScreen })));
const CloseCalendarScreen = lazy(() => import("@/screens/finance-standard-pages-screen").then((module) => ({ default: module.CloseCalendarScreen })));
const LedgerExplorerScreen = lazy(() => import("@/screens/finance-standard-pages-screen").then((module) => ({ default: module.LedgerExplorerScreen })));
const FactorPaydownScreen = lazy(() => import("@/screens/finance-standard-pages-screen").then((module) => ({ default: module.FactorPaydownScreen })));
const ConsolidationWorkflowScreen = lazy(() => import("@/screens/finance-standard-pages-screen").then((module) => ({ default: module.ConsolidationWorkflowScreen })));
const ReconciliationMatchWorkbenchScreen = lazy(() => import("@/screens/finance-standard-pages-screen").then((module) => ({ default: module.ReconciliationMatchWorkbenchScreen })));
const StatementImportScreen = lazy(() => import("@/screens/statement-import-screen").then((module) => ({ default: module.StatementImportScreen })));
const CapitalCallIssuanceScreen = lazy(() => import("@/screens/capital-call-issuance-screen").then((module) => ({ default: module.CapitalCallIssuanceScreen })));
const MarginControlCenterScreen = lazy(() => import("@/screens/margin-control-center-screen").then((module) => ({ default: module.MarginControlCenterScreen })));
const ReportPreviewValidationScreen = lazy(() => import("@/screens/finance-standard-pages-screen").then((module) => ({ default: module.ReportPreviewValidationScreen })));
const ReportRunDetailScreen = lazy(() => import("@/screens/finance-standard-pages-screen").then((module) => ({ default: module.ReportRunDetailScreen })));
const ReportLibraryScreen = lazy(() => import("@/screens/report-library-screen").then((module) => ({ default: module.ReportLibraryScreen })));
const ReportRunParametersScreen = lazy(() => import("@/screens/report-run-parameters-screen").then((module) => ({ default: module.ReportRunParametersScreen })));
const OperationsRecordReleaseScreen = lazy(() => import("@/screens/operations-record-release-screen").then((module) => ({ default: module.OperationsRecordReleaseScreen })));
const EntitySetupWizard = lazy(() => import("@/features/fund-structure/entity-setup-wizard").then((module) => ({ default: module.EntitySetupWizard })));
const PortfolioScreen = lazy(() => import("@/screens/portfolio-screen").then((module) => ({ default: memo(module.PortfolioScreen) })));
const CoveredCallScreen = lazy(() => import("@/screens/covered-call-screen").then((module) => ({ default: module.CoveredCallScreen })));
const QuantLabScreen = lazy(() => import("@/screens/quant-lab-screen").then((module) => ({ default: module.QuantLabScreen })));
const PanelWorkspaceScreen = lazy(() => import("@/screens/panel-workspace-screen").then((module) => ({ default: module.PanelWorkspaceScreen })));
const StrategyRunLedgerScreen = lazy(() => import("@/screens/strategy-run-ledger-screen").then((module) => ({ default: module.StrategyRunLedgerScreen })));
const ReportingScreen = lazy(() => import("@/screens/reporting-screen").then((module) => ({ default: memo(module.ReportingScreen) })));
const DeploymentDrafts = lazy(() => import("@/screens/strategy-screen.deployment-draft").then(module => ({ default: module.StrategyRunDeploymentDraftPanel })));
const RunMonitoring = lazy(() => import("@/screens/strategy-screen.run-monitoring").then(module => ({ default: module.StrategyRunMonitoringPanel })));
const StrategyWorkspace = lazy(() => import("@/features/strategy-workspace/workspace"));
const StrategyScreen = lazy(() => import("@/screens/strategy-screen").then((module) => ({ default: memo(module.StrategyScreen) })));
const StrategyBuilderScreen = lazy(() => importStrategyBuilder().then((module) => ({ default: module.StrategyBuilderScreen })));
const StrategyDesignerScreen = lazy(() => import("@/screens/strategy-designer-screen").then((module) => ({ default: module.StrategyDesignerScreen })));
const SettingsScreen = lazy(() => import("@/screens/settings-screen").then((module) => ({ default: memo(module.SettingsScreen) })));
const TradingScreen = lazy(() => import("@/screens/trading-screen").then((module) => ({ default: memo(module.TradingScreen) })));

/**
 * The demo-mode probe resolves the shell's provenance badge. Transient failures retry
 * automatically with linear backoff; once the attempts are spent the shell settles on the
 * `unknown` badge, whose manual retry control re-arms the probe.
 */
const DEMO_MODE_PROBE_MAX_AUTO_RETRIES = 2;
const DEMO_MODE_PROBE_RETRY_DELAY_MS = 2000;

export function App() {
  return (
    <PriceAlertsProvider>
      <ToastProvider>
        <AppRoot />
      </ToastProvider>
    </PriceAlertsProvider>
  );
}

/**
 * Chrome-less companion panes (`/panes/*`) render before — and instead of — the
 * full workstation shell, so a pop-out window carries no masthead, navigation, or
 * workstation data loading. Everything else renders the shell.
 */
function AppRoot() {
  const { pathname } = useLocation();
  const [firstRunState, setFirstRunState] = useState<FirstRunLoadState>({
    phase: "loading",
    status: null
  });
  const [firstRunAttempt, setFirstRunAttempt] = useState(0);
  const [demoMode, setDemoMode] = useState<{
    enabled?: boolean;
    provenance?: unknown;
  } | null>(null);
  const [demoModeAttempt, setDemoModeAttempt] = useState(0);
  const [demoModeProbing, setDemoModeProbing] = useState(true);
  useEffect(() => {
    let active = true;
    setFirstRunState({ phase: "loading", status: null });
    apiGetJson<FirstRunStatus>(WORKSTATION_API_ENDPOINTS.firstRunStatus)
      .then((value) => {
        if (active) {
          setFirstRunState({ phase: "loaded", status: value });
        }
      })
      .catch((error: unknown) => {
        if (active) {
          setFirstRunState({ phase: "failed", status: null, error });
        }
      });
    return () => { active = false; };
  }, [firstRunAttempt]);
  useEffect(() => {
    const controller = new AbortController();
    let active = true;
    let retryTimer: number | undefined;
    setDemoModeProbing(true);
    apiGetJson<{ enabled?: boolean; provenance?: unknown }>(
      WORKSTATION_API_ENDPOINTS.demoMode,
      { signal: controller.signal, allowDevelopmentFallback: false }
    )
      .then((value) => {
        if (active) {
          setDemoMode(value);
          setDemoModeProbing(false);
        }
      })
      .catch(() => {
        // Unresolved provenance stays null and surfaces as the `unknown` badge with a
        // retry control — never as a confirmed SIMULATED claim. Transient failures
        // retry with backoff before the shell settles on unknown.
        if (!active || controller.signal.aborted) {
          return;
        }
        setDemoModeProbing(false);
        if (demoModeAttempt < DEMO_MODE_PROBE_MAX_AUTO_RETRIES) {
          retryTimer = window.setTimeout(
            () => setDemoModeAttempt((attempt) => attempt + 1),
            DEMO_MODE_PROBE_RETRY_DELAY_MS * (demoModeAttempt + 1)
          );
        }
      });
    return () => {
      active = false;
      controller.abort();
      if (retryTimer !== undefined) {
        window.clearTimeout(retryTimer);
      }
    };
  }, [demoModeAttempt]);

  if (isCompanionPaneRoute(pathname)) {
    return <CompanionPaneWindow />;
  }
  if (firstRunState.phase === "loading") {
    return <ActivationStatusGate phase="loading" />;
  }
  if (firstRunState.phase === "failed") {
    return (
      <ActivationStatusGate
        phase="failed"
        error={firstRunState.error}
        onRetry={() => setFirstRunAttempt((attempt) => attempt + 1)}
      />
    );
  }

  const firstRun = firstRunState.status;
  if (!firstRun.isComplete && pathname !== "/setup") {
    return <Navigate to="/setup" replace />;
  }
  if (pathname === "/setup") {
    // onStatusChange lifts completion back into this component's state so the
    // redirect guard above releases the user instead of bouncing them to /setup.
    return (
      <FirstRunScreen
        initialStatus={firstRun}
        onStatusChange={(status) => setFirstRunState({ phase: "loaded", status })}
      />
    );
  }
  return (
    <OperatorWorkspace
      firstRunStatus={firstRun}
      demoMode={demoMode}
      demoModeProbeBusy={demoModeProbing}
      onRetryDemoModeProbe={() => setDemoModeAttempt((attempt) => attempt + 1)}
    />
  );
}

interface WorkspaceProps {
  firstRunStatus?: FirstRunStatus | null;
  demoMode: { enabled?: boolean; provenance?: unknown } | null;
  demoModeProbeBusy?: boolean;
  onRetryDemoModeProbe?: () => void;
}

function OperatorWorkspace(props: WorkspaceProps) {
  const operator = useWorkstationOperator();
  const draftOwner = strategyDraftOwner(operator.username, operator.companyId);
  useEffect(() => {
    // Offline drafting needs the builder's code, which cannot be fetched once the host is gone.
    // Only operators who have drafts pay for loading it early.
    if (hasStoredStrategyDrafts(draftOwner, getLocalStorage())) void importStrategyBuilder().catch(() => undefined);
  }, [draftOwner]);
  if (!operator.ready && !operator.verificationFailed) return <WorkspaceRouteFallback title="Checking operator session" />;
  return (
    <OrderRecoveryProvider key={operator.generation}>
      {operator.hostUnreachable ? (
        <HostUnreachableGate operator={operator} />
      ) : operator.verificationFailed ? (
        <main className="grid gap-3 p-4">
          <p role="alert">Operator verification failed. Trading and workspace actions are unavailable.</p>
          <Button type="button" className="justify-self-start" onClick={() => { void operator.verify(); }}>Retry operator verification</Button>
        </main>
      ) : (
        <ActivityLogProvider storage={operator.storage}>
          <StrategyDraftOwnerContext.Provider value={draftOwner}>
            <AppShell {...props} operator={operator} />
          </StrategyDraftOwnerContext.Provider>
        </ActivityLogProvider>
      )}
    </OrderRecoveryProvider>
  );
}

function AppShell({
  firstRunStatus, demoMode, demoModeProbeBusy, onRetryDemoModeProbe, operator
}: WorkspaceProps & { operator: ReturnType<typeof useWorkstationOperator> }) {
  const signedInUsername = operator.username;
  const [commandOpen, setCommandOpen] = useState(false);
  const [keyboardHelpOpen, setKeyboardHelpOpen] = useState(false);
  const [investigationsOpen, setInvestigationsOpen] = useState(false);
  const [navOpen, setNavOpen] = useState(false);
  const [activityOpen, setActivityOpen] = useState(false);
  const [scopePickerOpen, setScopePickerOpen] = useState(false);
  const [globalRefreshSequence, setGlobalRefreshSequence] = useState(0);
  const openScopePicker = useCallback(() => setScopePickerOpen(true), []);
  const [layoutRestoreSequence, setLayoutRestoreSequence] = useState(0);
  const [routeAnnouncement, setRouteAnnouncement] = useState("");
  const [storedOperatingScope, setStoredOperatingScope] = useState(readStoredOperatingScope);
  // C1: recent scopes per browser; the default scope per operator, from the server.
  const [recentScopes, setRecentScopes] = useState(() => readRecentScopes());
  const [defaultScope, setDefaultScope] = useState<AppShellOperatingScopeInput | null>(null);
  const defaultScopeCheckedRef = useRef(false);
  // Set once the operator applies or restores any scope, including an empty one, so a default that
  // loads late never replaces a choice they made while it was loading.
  const operatorChoseScopeRef = useRef(false);
  const onboardingTour = useOnboardingTour();
  const workbenchRef = useRef<HTMLElement | null>(null);
  const previousRouteKeyRef = useRef<string | null>(null);
  const scopeReplacementLocationRef = useRef<string | null>(null);
  const previousHandoffRouteRef = useRef<string | null>(null);
  const navigate = useNavigate();
  const location = useLocation();
  const { hash, pathname, search: locationSearch, key: locationKey } = location;
  // Keep complete scope in memory for plain screen links that omit the query.
  // An empty selection is meaningful. Record handoffs still own their selectors.
  const [visitScope, setVisitScope] = useState<AppShellOperatingScopeInput | null>(null);
  const completeLink = new URLSearchParams(locationSearch).get("scopeMode") === "complete";
  const recordWorkspaceContext = useMemo(() => readRecordWorkspaceContext(locationSearch), [locationSearch]);
  const recordLink = hasExplicitRecordScope(locationSearch) || recordWorkspaceContext !== null;
  const search = useMemo(() => {
    if (!visitScope || recordLink || completeLink) return locationSearch;
    return completeScopeSearch(pathname, locationSearch, visitScope);
  }, [completeLink, locationSearch, pathname, recordLink, visitScope]);
  // Data loading still needs a workspace lane; the Daily Control Tower (no workspace) keeps the
  // Trading lane it has always loaded. Presentation reads shell.routePresentation instead.
  const activeWorkspace = resolveWorkstationRoutePresentation(pathname).workspaceKey ?? "trading";
  const routeOperatingScope = useMemo(() => readOperatingScopeFromSearch(search, pathname), [search, pathname]);
  useEffect(() => {
    if (completeLink && !recordLink && scopeReplacementLocationRef.current !== locationKey) {
      setVisitScope(compactOperatingScope(routeOperatingScope));
    }
  }, [completeLink, recordLink, locationKey, routeOperatingScope]);
  // A complete view, like a record handoff, owns every dimension for this visit.
  // It must not inherit or overwrite the recipient's browser or host preferences.
  const isolatedScope = recordLink || completeLink || visitScope !== null;
  const isolatedScopeRef = useRef(isolatedScope);
  isolatedScopeRef.current = isolatedScope;
  const operatingScopeInput = useMemo(
    () => isolatedScope ? compactOperatingScope(routeOperatingScope) : mergeOperatingScopes(storedOperatingScope, routeOperatingScope),
    [isolatedScope, storedOperatingScope, routeOperatingScope]
  );
  const operatingContextSymbol = operatingScopeInput.symbol ?? null;
  // C1: load the operator's default scope once. It is applied only when this session opened with
  // no scope at all (none in the link, none remembered in this browser) and the operator has not
  // chosen one since, so it never overrides a shared link or the operator's own choice.
  const openedUnscopedRef = useRef<boolean | null>(null);
  if (openedUnscopedRef.current === null) {
    openedUnscopedRef.current = !isolatedScope && !hasExplicitlyClearedOperatingScope() && !hasOperatingScopeValues(operatingScopeInput);
  }
  const currentOperatingScopeRef = useRef(operatingScopeInput);
  currentOperatingScopeRef.current = operatingScopeInput;
  useEffect(() => {
    if (defaultScopeCheckedRef.current) return;
    const controller = new AbortController();
    void getOperatorScopePreference({ signal: controller.signal }).then((preference) => {
      if (controller.signal.aborted) return;
      defaultScopeCheckedRef.current = true;
      const saved = preference.defaultScope ? compactOperatingScope(preference.defaultScope) : null;
      setDefaultScope(saved && hasOperatingScopeValues(saved) ? saved : null);
      if (
        openedUnscopedRef.current
        && !isolatedScopeRef.current
        && !operatorChoseScopeRef.current
        && !hasOperatingScopeValues(currentOperatingScopeRef.current)
        && saved
        && hasOperatingScopeValues(saved)
      ) {
        applyOperatingScopeRef.current(saved);
      }
    }).catch(() => {
      // No session, an older host, or a failed read: no default, and the session stays as opened.
      // An aborted read (StrictMode's effect replay, or unmount) leaves the check open to run again.
      if (!controller.signal.aborted) defaultScopeCheckedRef.current = true;
    });
    return () => controller.abort();
  }, []);
  const handleSaveDefaultScope = async (next: AppShellOperatingScopeInput | null) => {
    const compacted = next ? compactOperatingScope(next) : null;
    const saved = await saveOperatorScopePreference(compacted && hasOperatingScopeValues(compacted) ? compacted : null);
    setDefaultScope(saved.defaultScope ? compactOperatingScope(saved.defaultScope) : null);
  };
  const {
    session,
    overview,
    crossScreenCounts,
    strategy,
    trading,
    portfolio,
    portfolioMultiAssetCoverage,
    data,
    accounting,
    reporting,
    brokerageConnection,
    robinhoodConnection,
    providerConnections,
    providerReadiness,
    providerRoutingConnections,
    providerRoutingBindings,
    providerRoutingTrustSnapshots,
    providerRoutingRefreshing,
    providerAuthorityCurrent,
    rolePermissionCatalog,
    securityAssetProfiles,
    ledgerMappingWorkbench,
    operationsApprovalPolicyMatrix,
    operationsCloseCalendar,
    brokeragePortfolio,
    workflowLibrary,
    workflowPresets,
    workflowSummary,
    featureCapabilities,
    workflowError,
    usingDevelopmentFixtures,
    loading,
    error,
    workspaceErrors,
    workspaceRefresh,
    tradingReadStatus,
    accountingReadStatus,
    reportingReadStatus,
    figureSourceLoadedAt,
    figureSourcesStale,
    figureSourceScope,
    refreshStatus,
    portfolioRefreshStatus,
    refresh,
    refreshWorkspace,
    refreshPortfolio,
    refreshProviderRouting,
    updateFeatureCapability,
    upsertWorkflowPreset
  } = useWorkstationData({
    activeWorkspace,
    sessionKey: String(operator.generation),
    operatorIdentity: operator.identity,
    onOperatorChanged: operator.verify,
    workflowSummaryScope: {
      hasOperatingContext: hasOperatingScopeValues(operatingScopeInput),
      fundAccountId: operatingScopeInput.fundAccountId
    }
  });
  // Presentation preferences follow the operator: once the session is known, load them from the
  // host (host values win; values it lacks are taken from this browser and saved back), then save
  // each later change. Fixture sessions have no host to read from, so they stay browser-only.
  // Keyed by the signed-in username, not the session's displayName: that is a desk label
  // ("Meridian Operator", "<strategy> Desk") shared by every operator on the desk. With no signed-in
  // operator there is nothing to sync (the host preference routes need a session) and the
  // descriptions choice holds for the visit only.
  const preferenceOperatorKey = session && signedInUsername ? `${session.environment}:${signedInUsername}:${session.role}` : null;
  const personal = usePersonalWorkstation(preferenceOperatorKey
    ? JSON.stringify([signedInUsername, operator.companyId, session?.role, session?.environment, firstRunStatus?.workspace.id]) : null, operator.generation === 0);
  const compactRail = personal.arrangement.compact;
  const preferencesNeedSignIn = operator.isLocalOperator || (session !== null && !signedInUsername);
  useEffect(() => {
    if (usingDevelopmentFixtures) return undefined;
    if (preferencesNeedSignIn) return showPreferencesNeedSignIn();
    return preferenceOperatorKey ? startOperatorPreferenceSync({ operatorKey: preferenceOperatorKey }) : undefined;
  }, [preferenceOperatorKey, preferencesNeedSignIn, usingDevelopmentFixtures]);
  const dataProvenance = resolveWorkstationDataProvenance({
    usingDevelopmentFixtures,
    demoMode,
    sampleWorkspace: firstRunStatus?.workspace.isSample ?? false
  });
  const workspaceFigureContext = useMemo(
    () => deriveWorkspaceFigureContext({
      status: refreshStatus,
      provenance: dataProvenance,
      staleSources: figureSourcesStale,
      sourceLoadedAt: figureSourceLoadedAt,
      sourceScope: figureSourceScope
    }),
    [refreshStatus, dataProvenance, figureSourcesStale, figureSourceLoadedAt, figureSourceScope]
  );
  const handleWorkflowPresetUsed = (presetId: string) =>
    markWorkflowPresetUsed(presetId).then((preset) => {
      upsertWorkflowPreset(preset);
    });

  const screenActionItems = useCommandPaletteActions();
  const presetPinActionItems = useMemo<CommandPaletteActionItem[]>(
    () => (workflowPresets?.presets ?? []).map((preset) => ({
      id: `preset-pin:${preset.presetId}`,
      verbLabel: preset.isPinned ? `Unpin preset ${preset.name}` : `Pin preset ${preset.name}`,
      description: preset.isPinned
        ? `Remove ${preset.name} from the pinned presets shown first in the palette.`
        : `Keep ${preset.name} at the top of the palette preset list.`,
      keywords: ["preset", "pin", preset.workflowTitle],
      run: () => pinWorkflowPreset(preset.presetId, !preset.isPinned).then((updated) => {
        upsertWorkflowPreset(updated);
        return {
          title: updated.isPinned ? `Pinned ${updated.name}.` : `Unpinned ${updated.name}.`,
          tone: "success" as const
        };
      })
    })),
    [upsertWorkflowPreset, workflowPresets]
  );
  const scopeActionItem = useMemo<CommandPaletteActionItem>(
    () => ({
      id: "operating-scope-edit",
      verbLabel: "Set operating scope…",
      description: "Set the subject, fund account, and provider carried across the workstation.",
      keywords: ["scope", "fund account", "subject", "filter"],
      run: async () => {
        setScopePickerOpen(true);
      }
    }),
    []
  );
  // C4: saved views in the palette. A saved layout carries its route with every table's URL state
  // (filters, sort, hidden columns), the operating scope and density, so opening one restores the
  // whole view. Read when the palette opens so a view saved a moment ago is offered.
  const savedViewActionItems = useMemo<CommandPaletteActionItem[]>(
    () => (commandOpen ? readUserLayouts() : []).map((layout) => ({
      id: `saved-view:${layout.id}`,
      verbLabel: `Open saved view ${layout.name}`,
      description: layout.description ?? "Restores its screen with filters, sort, columns, scope and density.",
      keywords: ["saved view", "layout", layout.name],
      run: async () => {
        handleRestoreLayoutRef.current(buildLayoutRestorePlan(layout));
      }
    })),
    [commandOpen]
  );
  const paletteActionItems = useMemo(
    () => [scopeActionItem, ...savedViewActionItems, ...presetPinActionItems, ...screenActionItems],
    [scopeActionItem, savedViewActionItems, presetPinActionItems, screenActionItems]
  );

  useEffect(() => {
    const dismissedHandoff = previousHandoffRouteRef.current === `${pathname}${search}`;
    previousHandoffRouteRef.current = recordWorkspaceContext ? `${pathname}${withoutRecordWorkspaceContext(search)}` : null;
    // An explicit replacement must not re-import the old route's scope while
    // React Router completes navigation (including partial clears and layout restores).
    if (scopeReplacementLocationRef.current !== null) {
      if (locationKey !== scopeReplacementLocationRef.current) {
        scopeReplacementLocationRef.current = null;
      }
      return;
    }

    // Record and complete view links apply their route filters without replacing the operator's saved scope.
    if (isolatedScope || dismissedHandoff || !hasOperatingScopeValues(routeOperatingScope)) {
      return;
    }

    const nextScope = mergeOperatingScopes(storedOperatingScope, routeOperatingScope);
    if (operatingScopesEqual(nextScope, storedOperatingScope)) {
      return;
    }

    writeStoredOperatingScope(nextScope);
    setStoredOperatingScope(nextScope);
  }, [locationKey, pathname, search, isolatedScope, recordWorkspaceContext, routeOperatingScope, storedOperatingScope]);

  // Scope survives every in-app link (Phase 1, P2 step 1). A plain catalog link drops the query
  // string; screens that read the URL then lost their fund filter while the bar still showed it.
  // Routes render against the scoped location on the first render, so no screen fetches unscoped,
  // and the address bar is brought in line so copied links carry the same scope.
  const scopedSearch = useMemo(
    () => isolatedScope ? search : carryOperatingScopeIntoSearch(pathname, search, storedOperatingScope),
    [pathname, isolatedScope, search, storedOperatingScope]
  );
  const scopedLocation = useMemo(
    () => (scopedSearch === locationSearch ? location : { ...location, search: scopedSearch }),
    [location, scopedSearch, locationSearch]
  );
  useEffect(() => {
    if (scopedSearch === locationSearch) return;
    navigate({ pathname, search: scopedSearch, hash }, { replace: true, state: location.state });
  }, [hash, location.state, navigate, pathname, scopedSearch, locationSearch]);

  // Replace the operating scope from the picker: persist it and reflect the
  // applicable dimensions into the current route so URL-reading screens filter,
  // preserving any non-scope query params already on the route.
  const applyOperatingScope = (next: AppShellOperatingScopeInput) => {
    const compacted = compactOperatingScope(next);
    scopeReplacementLocationRef.current = locationKey;
    setVisitScope(null);
    writeStoredOperatingScope(compacted);
    setStoredOperatingScope(compacted);
    setRecentScopes((current) => rememberRecentScope(compacted, current));
    const baseRoute = `${pathname}${removeOperatingScopeFromSearch(search, pathname)}`;
    const scopeState = buildOperatingScopeFromSearch("", compacted);
    navigate(`${appendOperatingScopeToRoute(baseRoute, scopeState)}${hash}`, { replace: true });
  };
  const applyOperatingScopeRef = useRef(applyOperatingScope);
  applyOperatingScopeRef.current = applyOperatingScope;
  const handleSetOperatingScope = (next: AppShellOperatingScopeInput) => {
    operatorChoseScopeRef.current = true;
    applyOperatingScope(next);
  };
  const handleSetOperatingScopeRef = useRef(handleSetOperatingScope);
  handleSetOperatingScopeRef.current = handleSetOperatingScope;

  // Replay a saved layout: apply density and operating scope, re-open the recorded
  // companion panes, then navigate the captured route. Window placement across
  // monitors is browser-permission-limited, so a restored pop-out may open where the
  // browser chooses and be dragged once — the arrangement otherwise restores whole.
  const handleRestoreLayout = (plan: LayoutRestorePlan) => {
    setLayoutRestoreSequence((sequence) => sequence + 1);
    // The layout's density applies to this session only. Writing it to the stored preference
    // would announce it and sync it to the host as the operator's global density.
    applySessionDensity(plan.density);
    if (plan.arrangement) personal.restore(plan.arrangement);

    const compacted = compactOperatingScope(plan.operatingScope);
    operatorChoseScopeRef.current = true;
    scopeReplacementLocationRef.current = locationKey;
    setVisitScope(null);
    writeStoredOperatingScope(compacted);
    setStoredOperatingScope(compacted);

    setOpenCompanionPaneIds(plan.panes);
    plan.panes.forEach((paneId) => openCompanionPane(paneId));

    navigate(plan.route);
  };
  const handleRestoreLayoutRef = useRef(handleRestoreLayout);
  handleRestoreLayoutRef.current = handleRestoreLayout;

  const scopeFundAccountOptions = useMemo(() => collectScopeFundAccounts(brokeragePortfolio), [brokeragePortfolio]);
  // Entities, funds and their accounts for the scope picker, and names for the bar's entity and
  // fund ids. Loaded only once the picker opens or the scope names an entity or fund.
  const scopeStructure = useScopeStructure(
    scopePickerOpen || Boolean(operatingScopeInput.entityId || operatingScopeInput.fundId)
  );
  // The inline account picker on single-account screens offers the loaded accounts plus the ones
  // in this operator's recent and default scopes, narrowed by the chosen entity and fund as the
  // scope picker narrows them, and sets only the fund-account dimension.
  const fundAccountScopeSelection = useMemo<FundAccountScopeSelection>(() => {
    const options = new Map<string, ScopeFundAccountOption>(scopeFundAccountOptions.map((option) => [option.id, option]));
    [...recentScopes, ...(defaultScope ? [defaultScope] : [])].forEach((recent) => {
      const id = recent.fundAccountId?.trim();
      if (id && !options.has(id)) options.set(id, { id, label: id });
    });
    return {
      options: [...options.values()],
      lastUsedAccountId: recentScopes.find((recent) => recent.fundAccountId)?.fundAccountId ?? null,
      select: (fundAccountId: string) => handleSetOperatingScopeRef.current({ ...currentOperatingScopeRef.current, fundAccountId }),
      structure: scopeStructure.structure,
      structureLoading: scopeStructure.loading,
      scope: {
        entityId: operatingScopeInput.entityId ?? null,
        fundId: operatingScopeInput.fundId ?? null,
        fundAccountId: operatingScopeInput.fundAccountId ?? null
      }
    };
  }, [
    scopeFundAccountOptions,
    recentScopes,
    defaultScope,
    scopeStructure.structure,
    scopeStructure.loading,
    operatingScopeInput.entityId,
    operatingScopeInput.fundId,
    operatingScopeInput.fundAccountId
  ]);
  // Entity and Fund are applied on fund-narrowing routes only once the graph that places accounts
  // under them has loaded; otherwise those screens show every row and the bar says "retained".
  const fundStructureReady = scopeStructure.structure.status === "ready";
  const [ledgerRead, setLedgerRead] = useState<{ runId: string; asOf: string } | null>(null);
  const scopeOptions = useMemo(() => ({
    ledgerRead,
    fundStructureReady, scope: operatingScopeInput, search: scopedSearch,
    trading: tradingReadStatus === "available" ? trading : null, portfolio, strategy
  }), [ledgerRead, fundStructureReady, operatingScopeInput, scopedSearch, trading, tradingReadStatus, portfolio, strategy]);
  const scopeApplicability = useMemo(
    () => operatingScopeApplicabilityForRoute(pathname, scopeOptions), [pathname, scopeOptions]
  );
  const scopeDimensionsInEffect = useMemo(
    () => operatingScopeDimensionsForRoute(pathname, scopeOptions), [pathname, scopeOptions]
  );
  const scopeBarValueLabels = useMemo(
    () => scopeValueLabels(operatingScopeInput, scopeStructure.structure, scopeStructure.structure.accounts),
    [operatingScopeInput, scopeStructure.structure]
  );
  const fundScopeNarrowing = useMemo<FundScopeNarrowingContextValue>(() => ({
    structure: scopeStructure.structure,
    loading: scopeStructure.loading,
    entityId: operatingScopeInput.entityId ?? null,
    fundId: operatingScopeInput.fundId ?? null,
    names: {
      entityId: scopeBarValueLabels.entityId ?? operatingScopeInput.entityId ?? null,
      fundId: scopeBarValueLabels.fundId ?? operatingScopeInput.fundId ?? null
    }
  }), [
    scopeStructure.structure,
    scopeStructure.loading,
    operatingScopeInput.entityId,
    operatingScopeInput.fundId,
    scopeBarValueLabels.entityId,
    scopeBarValueLabels.fundId
  ]);

  useEffect(() => {
    const handleGlobalShortcut = (event: KeyboardEvent) => {
      const targetIsEditable = isAppShellEditableShortcutTarget(event.target);
      const command = resolveAppShellCommandPaletteShortcut({
        key: event.key,
        ctrlKey: event.ctrlKey,
        metaKey: event.metaKey,
        altKey: event.altKey,
        shiftKey: event.shiftKey,
        targetIsEditable,
        commandPaletteOpen: commandOpen
      });
      if (command === "toggle-command-palette") {
        event.preventDefault();
        setCommandOpen((current) => !current);
        return;
      }

      // "?" opens the shortcut list; never while typing or while the palette is open.
      if (!targetIsEditable && !commandOpen && matchesKeyCombo(event, getGlobalKeyBinding("keyboard-help").keys)) {
        event.preventDefault();
        setKeyboardHelpOpen(true);
      }
    };

    window.addEventListener("keydown", handleGlobalShortcut);
    return () => window.removeEventListener("keydown", handleGlobalShortcut);
  }, [commandOpen, setCommandOpen]);

  // Tell any open companion panes when the main workstation window goes away, so
  // they can surface that their source is gone rather than silently going stale.
  useEffect(() => {
    const handlePageHide = () => broadcastCompanionState({ type: "session-expired" });
    window.addEventListener("pagehide", handlePageHide);
    return () => window.removeEventListener("pagehide", handlePageHide);
  }, []);

  const { registry: pageTrustRegistry, pageFreshness, pageRefresh } = usePageTrustRegistry();
  const droppedEvents = useDroppedEvents();
  // The shared operator inbox is read once, here, so the sidebar badges, the masthead pill and
  // Today's queue count the same attention list. Today receives this same state for triage.
  const triageInbox = useOperatorTriageInbox({
    fundAccountId: operatingScopeInput.fundAccountId,
    refreshKey: loading || refreshStatus.inFlight
  });
  const inboxItems = triageInbox.inbox?.items ?? null;
  const shell = useMemo(() => buildAppShellViewState({
    pathname,
    search,
    hash,
    operatingContextSymbol,
    commandPaletteOpen: commandOpen,
    loading,
    error,
    workflowError,
    workspaceErrors,
    usingDevelopmentFixtures,
    dataProvenance,
    payload: {
      session,
      overview,
      crossScreenCounts,
      strategy,
      trading,
      portfolio,
      data,
      accounting,
      reporting,
      workflowSummary
    },
    operatingContextScope: operatingScopeInput,
    inboxItems,
    inboxRead: triageInbox.error ? "failed" : triageInbox.loading ? "loading" : "available",
    signedInUsername
  }), [
    pathname,
    search,
    hash,
    operatingContextSymbol,
    commandOpen,
    loading,
    error,
    workflowError,
    workspaceErrors,
    usingDevelopmentFixtures,
    dataProvenance,
    session,
    overview,
    crossScreenCounts,
    strategy,
    trading,
    portfolio,
    data,
    accounting,
    reporting,
    workflowSummary,
    operatingScopeInput,
    inboxItems,
    triageInbox.error,
    triageInbox.loading,
    signedInUsername
  ]);
  // Page status rows fold in the shell's source signals, so a page cannot read "All sources
  // current" while the masthead pill warns about the same sources.
  const shellStatusSignals = useMemo(
    () => ({
      sourceSignals: shell.attention.sourceSignals,
      operatingScope: shell.workflowContinuity.operatingScope
    }),
    [shell.attention.sourceSignals, shell.workflowContinuity.operatingScope]
  );
  // Every figures strip prints the scope it was counted over; this is the one the route applies.
  const figureScopeLabel = useMemo(
    () => describeOperatingScopeForRoute(pathname, shell.workflowContinuity.operatingScope, scopeOptions),
    [pathname, shell.workflowContinuity.operatingScope, scopeOptions]
  );
  // Sidebar badges are per-workspace views of the one attention list Today's queue shows.
  const workspaceAttention = useMemo(() => countAttention(shell.attention.items), [shell.attention.items]);
  const breadcrumbItems = useMemo(
    () => buildWorkstationBreadcrumbs({
      presentation: shell.routePresentation,
      pathname,
      search: scopedSearch,
      operatingScope: shell.workflowContinuity.operatingScope
    }).map((crumb): BreadcrumbItem => ({ label: crumb.label, href: crumb.route ?? undefined, current: crumb.current })),
    [shell.routePresentation, pathname, scopedSearch, shell.workflowContinuity.operatingScope]
  );
  // Recent and pinned pages for the palette (UX Phase D): the page's own name and its query, so
  // reopening one restores its scope and filters.
  const currentPageLabel = breadcrumbItems[breadcrumbItems.length - 1]?.label;
  const currentPageRoute = `${pathname}${search}`;
  useEffect(() => {
    if (typeof currentPageLabel === "string") recordRecentPage({ route: currentPageRoute, label: currentPageLabel });
  }, [currentPageRoute, currentPageLabel]);
  const savedPages = useSavedPages();
  const currentPagePinned = savedPages.pinned.some((page) => page.route === currentPageRoute);
  const pinPageActionItem = useMemo<CommandPaletteActionItem | null>(
    () => typeof currentPageLabel === "string" ? {
      id: "page-pin",
      verbLabel: currentPagePinned ? `Unpin ${currentPageLabel}` : `Pin ${currentPageLabel}`,
      description: currentPagePinned
        ? "Remove this page from the pinned pages shown first in the palette."
        : "Keep this page, with its scope and filters, at the top of the palette.",
      keywords: ["pin", "page", "favourite", "bookmark"],
      run: async () => {
        const pinned = togglePinnedPage({ route: currentPageRoute, label: currentPageLabel });
        return { title: pinned ? `Pinned ${currentPageLabel}.` : `Unpinned ${currentPageLabel}.`, tone: "success" as const };
      }
    } : null,
    [currentPageLabel, currentPagePinned, currentPageRoute]
  );
  // Kept per operator and company, like the strategy drafts.
  const investigationOwner = strategyDraftOwner(operator.username, operator.companyId);
  const researchScope = JSON.stringify([investigationOwner, operatingScopeInput.fundAccountId]);
  const researchEdits = useMemo(() => createResearchEdits(researchScope), [researchScope]);
  const investigations = useInvestigationsSource(investigationOwner, { localOperator: operator.isLocalOperator });
  const activeInvestigation = investigations.active;
  const figurePin = useInvestigationFigurePin(investigations);
  // An investigation page reopens in the scope it was captured with, including none selected, so
  // the scope in use at that later moment cannot fill in what this one left empty.
  const investigationPageRoute = useMemo(
    () => `${pathname}${completeScopeSearch(pathname, search, operatingScopeInput)}`,
    [operatingScopeInput, pathname, search]
  );
  const investigationActionItems = useMemo<CommandPaletteActionItem[]>(() => {
    const items: CommandPaletteActionItem[] = [{
      id: "investigations-open",
      verbLabel: activeInvestigation ? `Open investigation: ${activeInvestigation.question}` : "Open investigations",
      description: "Start or return to a question, with the pages you gathered to answer it.",
      keywords: ["investigation", "question", "case", "notes", "resume"],
      run: async () => {
        setInvestigationsOpen(true);
      }
    }];
    if (activeInvestigation && typeof currentPageLabel === "string") {
      const present = activeInvestigation.pages.some((page) => page.route === investigationPageRoute);
      items.push({
        id: "investigations-add-page",
        verbLabel: `Add ${currentPageLabel} to investigation`,
        description: `Keep this page, with its scope and filters, under "${activeInvestigation.question}".`,
        keywords: ["investigation", "add", "evidence", "collect"],
        disabled: present,
        disabledReason: present ? "This page is already in the investigation." : null,
        run: async () => {
          const outcome = await investigations.addPage({ route: investigationPageRoute, label: currentPageLabel });
          if (outcome.ok && outcome.unsaved) {
            return {
              title: `${currentPageLabel} was added, but it is not saved.`,
              detail: "This browser could not store the change, so it will be lost when this page reloads.",
              tone: "warning" as const
            };
          }
          return outcome.ok
            ? { title: `Added ${currentPageLabel} to the investigation.`, tone: "success" as const }
            : { title: "The page was not added.", detail: outcome.message, tone: "warning" as const };
        }
      });
    }
    return items;
  }, [activeInvestigation, currentPageLabel, investigationPageRoute, investigations]);
  const headerWorkspace = useMemo(
    () => buildHeaderWorkspaceSummary(shell.routePresentation, shell.activeWorkspace),
    [shell.routePresentation, shell.activeWorkspace]
  );
  const routeErrorContext = useMemo<WorkstationRouteErrorContext>(() => {
    const diagnosticSearch = withoutRecordWorkspaceContext(search);
    return {
      routeKey: `${pathname}${diagnosticSearch}${hash}`,
      pathname,
      search: diagnosticSearch,
      hash,
      workspaceLabel: shell.routePresentation.workspaceLabel ?? DAILY_CONTROL_TOWER_LABEL,
      routeLabel: shell.routePresentation.pageTitle
    };
  }, [hash, pathname, search, shell.routePresentation]);
  const dataRouteElement = (
    <DataScreen
      canManageProviders={operator.canManageProviders}
      canManageCredentials={operator.canManageCredentials && providerAuthorityCurrent}
      data={data}
      session={session}
      providerConnections={providerConnections}
      providerReadiness={providerReadiness}
      providerRoutingConnections={providerRoutingConnections}
      providerRoutingBindings={providerRoutingBindings}
      providerRoutingTrustSnapshots={providerRoutingTrustSnapshots}
      providerRoutingRefreshing={providerRoutingRefreshing}
      onProviderSetupConfigured={refreshProviderRouting}
      onProviderRoutingRefresh={refreshProviderRouting}
      onBackfillCompleted={refreshWorkspace}
    />
  );
  const settingsRouteElement = (
    <SettingsScreen
      fundAccountId={operatingScopeInput.fundAccountId}
      session={session}
      overview={overview}
      strategy={strategy}
      trading={trading}
      portfolio={portfolio}
      data={data}
      accounting={accounting}
      reporting={reporting}
      brokerageConnection={brokerageConnection}
      robinhoodConnection={robinhoodConnection}
      providerConnections={providerConnections}
      providerRoutingConnections={providerRoutingConnections}
      providerRoutingBindings={providerRoutingBindings}
      providerRoutingTrustSnapshots={providerRoutingTrustSnapshots}
      providerRoutingRefreshing={providerRoutingRefreshing}
      featureCapabilities={featureCapabilities}
      rolePermissionCatalog={rolePermissionCatalog}
      securityAssetProfiles={securityAssetProfiles}
      ledgerMappingWorkbench={ledgerMappingWorkbench}
      operationsApprovalPolicyMatrix={operationsApprovalPolicyMatrix}
      operationsCloseCalendar={operationsCloseCalendar}
      onFeatureCapabilityToggle={updateFeatureCapability}
      onRefresh={refresh}
      onProviderRoutingRefresh={refreshProviderRouting}
      loading={loading}
      error={error}
      workspaceErrors={workspaceErrors}
    />
  );

  useEffect(() => {
    const previousRouteKey = previousRouteKeyRef.current;
    previousRouteKeyRef.current = shell.routeFocus.routeKey;
    const routeChanged = previousRouteKey !== shell.routeFocus.routeKey;
    const canFocusRequestedTarget = !shell.routeFocus.targetElementId || shell.canRenderRoutes;

    if (previousRouteKey === null && !shell.routeFocus.targetElementId) {
      document.title = shell.routeFocus.documentTitle;
      return;
    }

    if (!routeChanged && !canFocusRequestedTarget) {
      return;
    }

    if (!routeChanged && !shell.routeFocus.targetElementId) {
      return;
    }

    if (!canFocusRequestedTarget) {
      return;
    }

    setRouteAnnouncement(shell.routeFocus.announcement);
    document.title = shell.routeFocus.documentTitle;

    const cleanupFocusWatcher = focusRouteTargetWhenReady(
      workbenchRef.current,
      shell.routeFocus.targetElementId,
      shell.routeFocus.fallbackElementId
    );
    return () => {
      cleanupFocusWatcher();
    };
  }, [
    shell.canRenderRoutes,
    shell.routeFocus.announcement,
    shell.routeFocus.documentTitle,
    shell.routeFocus.fallbackElementId,
    shell.routeFocus.routeKey,
    shell.routeFocus.targetElementId
  ]);

  // The header Refresh is the one refresh control: it reloads the workstation payloads (deferred
  // ones too) and signals panels that load their own data to reload with it.
  const refreshEverything = () => {
    void operator.verify().then((unchanged) => {
      if (!unchanged) return;
      setGlobalRefreshSequence((sequence) => sequence + 1);
      void refresh({ includeDeferred: true });
    });
  };

  return (
    <SectionDescriptionPreferences key={JSON.stringify([session?.environment, session?.role])} operatorKey={preferenceOperatorKey}>
    <GlobalRefreshProvider sequence={globalRefreshSequence}>
    <MetricPassportSessionProvider scopeKey={JSON.stringify([operatingScopeInput, refreshStatus.inFlight])} sessionIdentity={session}>
    <PersonalContext.Provider value={personal}>
    <EntityInspectorProvider scopeKey={JSON.stringify(operatingScopeInput)} sessionIdentity={session} refreshSequence={refreshStatus.inFlight ? 1 : 0}>
    <ScopePickerOpenerProvider open={openScopePicker}>
    <FundAccountScopeSelectionProvider value={fundAccountScopeSelection}>
    <FundScopeNarrowingProvider value={fundScopeNarrowing}>
    <OperatingScopeLabelProvider value={figureScopeLabel}>
    <OperatingFundAccountProvider value={normalizeFundAccountGuid(operatingScopeInput.fundAccountId) ?? null}>
    <CrossScreenCountsProvider counts={crossScreenCounts}>
    <ShellStatusSignalsProvider value={shellStatusSignals}>
    <WorkspaceFigureContextProvider value={workspaceFigureContext}>
    <PageTrustProvider registry={pageTrustRegistry}>
    <AmountPassportProvider enabled={shell.canRenderRoutes} scopeKey={JSON.stringify(operatingScopeInput)} session={session} figurePin={figurePin}>
    <KpiProvider models={{ portfolio, trading, overview, strategy, data, accounting, crossScreenCounts }}>
    <div className="workstation-frame">
      <a className="skip-link" href="#workbench-content">Skip to workbench</a>
      <div className="sr-only" role="status" aria-live="polite" aria-atomic="true">
        {routeAnnouncement}
      </div>
      <DesignSystemMasthead
        brandMarkSrc={meridianBrandAssets.markLight}
        homeRoute={appendOperatingScopeToRoute("/", shell.workflowContinuity.operatingScope)}
        workspaceLabel={headerWorkspace.label}
        navOpen={navOpen}
        compactRail={compactRail}
        onToggleRail={() => personal.arrange({ compact: !compactRail })}
        onOpenNavigation={() => setNavOpen(true)}
        commandTrigger={shell.commandPaletteTrigger}
        onOpenCommandPalette={() => setCommandOpen(true)}
        trustStrip={shell.trustStrip}
        provenance={dataProvenance}
        onRetryLiveData={onRetryDemoModeProbe}
        retryBusy={demoModeProbeBusy}
        decisionBrief={shell.workflowContinuity.decisionBrief}
        attention={shell.attention}
        session={session}
        signedInUsername={signedInUsername}
        actions={(
          <>
            <ActivationHeaderProgress status={firstRunStatus} />
            <ActivityCenter open={activityOpen} onOpenChange={setActivityOpen} />
            <NotificationCenter overview={overview} fundAccountId={operatingScopeInput.fundAccountId} />
            <WorkstationUtilities
              firstRunStatus={firstRunStatus}
              session={session}
              signedInUsername={signedInUsername}
              onOpenActivity={() => setActivityOpen(true)}
            />
          </>
        )}
      />

      <DegradedModeBanner degradedMode={overview?.degradedMode} />

      <div className="workstation-shell" data-compact-rail={compactRail} data-inspector-layout={shell.routePresentation.workspaceKey ? personal.arrangement.inspectors[shell.routePresentation.workspaceKey] : undefined}>
        <WorkspaceNav
          className="workstation-rail-desktop"
          rootsOnly={compactRail}
          density="compact"
          operatingContextScope={operatingScopeInput}
          attention={workspaceAttention}
          attentionItems={shell.workflowContinuity.operatorFocusCommandItems}
        />

        <main
          ref={workbenchRef}
          id="workbench-content"
          className="workbench grid grid-rows-[auto_minmax(0,1fr)]"
          aria-label={`${headerWorkspace.label} workbench`}
          aria-busy={loading || refreshStatus.inFlight}
          tabIndex={-1}
        >
          <WorkspaceHeader
            actions={(
              <WorkspaceViewsMenu routeKey={`${shell.routeFocus.routeKey}:${layoutRestoreSequence}`}>
                <LayoutSwitcher
                  route={`${pathname}${search}`}
                  operatingScope={operatingScopeInput}
                  onRestore={handleRestoreLayout}
                  showLabel
                />
                <SaveViewButton
                  workflowLibrary={workflowLibrary}
                  workflowError={workflowError}
                  onPresetSaved={upsertWorkflowPreset}
                  showLabel
                />
              </WorkspaceViewsMenu>
            )}
            overflowActions={<CopyLinkButton operatingScope={operatingScopeInput} />}
            routeKey={shell.routeFocus.routeKey}
            scope={(
              <>
                <OperatingScopeBar
                  operatingScope={shell.workflowContinuity.operatingScope}
                  onEditOperatingScope={openScopePicker}
                  scopeApplicability={scopeApplicability}
                  scopeDimensionsInEffect={scopeDimensionsInEffect}
                  valueLabels={scopeBarValueLabels}
                  // Trading works one fund account at a time, so its account step is in the bar.
                  accountPicker={pathname.startsWith("/trading") || pathname.startsWith("/data/quotes") ? <ScopeBarAccountPicker normalize={normalizeFundAccountGuid} invalidMessage="Trading needs a fund account with a GUID id." /> : undefined}
                  accountRequiredTo={pathname.startsWith("/trading") ? "trade" : undefined}
                />
                {shell.canRenderRoutes && recordWorkspaceContext ? <RecordWorkspaceHandoff context={recordWorkspaceContext} /> : null}
              </>
            )}
            breadcrumbItems={breadcrumbItems}
            workspace={headerWorkspace}
            session={session}
            dataProvenance={dataProvenance}
            onRefresh={refreshEverything}
            refreshing={loading || refreshStatus.inFlight}
          />

          <div className="workbench-scroll">
            {shell.canRenderRoutes && <CloseReturnLink />}
            {shell.canRenderRoutes && <StrategyReturn />}
            {shell.statusPanel ? <WorkspaceStatus panel={shell.statusPanel} onRetry={refresh} refreshing={refreshStatus.inFlight} /> : null}
            <WorkspaceSectionNav operatingContextScope={operatingScopeInput} />
            <PageReadinessNotice page={pathname} enabled={!usingDevelopmentFixtures} />
            {shell.canRenderRoutes ? (
              <RouteErrorBoundary routeKey={routeErrorContext.routeKey} context={routeErrorContext}>
                <Suspense fallback={<WorkspaceRouteFallback title={`Loading ${shell.routePresentation.workspaceLabel ?? shell.routePresentation.pageTitle}`} />}>
                  <Routes location={scopedLocation}>
                  {["/", "/today"].map((route) => <Route key={route} path={route} element={(
                    <TodayScreen
                      viewModel={shell.workflowContinuity} trustStrip={shell.trustStrip}
                      attention={shell.attention} triage={triageInbox}
                      refreshing={loading || refreshStatus.inFlight}
                      strategy={strategy} trading={trading} data={data} accounting={accounting} reporting={reporting}
                      fundAccountId={operatingScopeInput.fundAccountId}
                    />
                  )} />)}
                  <Route path="/trading/readiness" element={<CloseWorkspaceRedirect />} />
                  <Route path="/records/instrument/:id" element={<InstrumentDossierScreen portfolio={portfolio} trading={trading} accounting={accounting} brokeragePortfolio={brokeragePortfolio} />} />
                  {/* Exact route views only: an unknown child such as /trading/foo reaches NotFoundScreen. */}
                  {TRADING_WORKSTATION_SCREEN_ROUTES.map((route) => (
                    <Route key={route} path={route} element={<TradingScreen
                      key={`${operatingScopeInput.fundAccountId ?? ""}/${trading?.scopedPaperOrderIntentKey ?? ""}`}
                      readStatus={tradingReadStatus} data={trading} fundAccountId={operatingScopeInput.fundAccountId} />} />
                  ))}
                  <Route path="/portfolio/family-office" element={<FamilyOfficeScreen />} />
                  <Route path="/portfolio/holdings-migration" element={<PortfolioHoldingsMigrationScreen />} />
                  <Route path="/portfolio/account-activity" element={<PortfolioAccountActivityScreen />} />
                  <Route path="/portfolio/tax-lots" element={<PortfolioTaxLotsScreen />} />
                  <Route path="/portfolio/loan-book" element={<LoanBookScreen />} />
                  <Route path="/portfolio/obligations" element={<ObligationAgendaScreen />} />
                  <Route path="/portfolio/nav" element={<NavComparisonScreen defaultFundProfileId={reporting?.selectedFundProfileId ?? reporting?.fundProfileId ?? null} />} />
                  <Route path="/portfolio/cash-ladder" element={<CashLadderScreen fundAccountId={operatingScopeInput.fundAccountId ?? undefined} />} />
                  <Route path="/portfolio/asset-detail" element={<AssetDetailScreen />} />
                  {PORTFOLIO_WORKSTATION_SCREEN_ROUTES.map((route) => (
                    <Route key={route} path={route} element={(
                      <PortfolioScreen
                        key={JSON.stringify([operatingScopeInput.fundAccountId, operatingScopeInput.fundId, operatingScopeInput.entityId])}
                        portfolio={portfolio}
                        trading={trading}
                        strategy={strategy}
                        accounting={accounting}
                        brokerageConnection={brokerageConnection}
                        brokeragePortfolio={brokeragePortfolio}
                        multiAssetCoverage={portfolioMultiAssetCoverage}
                        refreshStatus={portfolioRefreshStatus}
                        onBrokerageSynced={refreshPortfolio}
                      />
                    )} />
                  ))}
                  <Route path="/accounting/operations-continuity" element={<CloseWorkspaceRedirect />} />
                  <Route path="/accounting/close" element={<OperationsContinuityScreen closeHub />} />
                  <Route path="/accounting/entity-setup" element={<EntitySetupWizard />} />
                  <Route path="/accounting/ledger" element={<LedgerExplorerScreen data={accounting} />} />
                  <Route path="/accounting/factor-paydown" element={<FactorPaydownScreen />} />
                  <Route path="/accounting/consolidation" element={<ConsolidationWorkflowScreen />} />
                  <Route path="/accounting/fund-fees" element={<FundFeesScreen />} />
                  <Route path="/accounting/price-changes" element={<PostedPriceChangesScreen />} />
                  <Route path="/accounting/fixed-assets" element={<FixedAssetsScreen />} />
                  <Route path="/accounting/trial-balance" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/accounting/accounts/detail" element={<AccountDetailScreen data={accounting} />} />
                  <Route path="/accounting/journal-entries/detail" element={<JournalEntryDetailScreen />} />
                  <Route path="/accounting/reconciliation/match" element={<ReconciliationMatchWorkbenchScreen data={accounting} />} />
                  <Route path="/accounting/reconciliation/trial-balance-file" element={<AccountingTrialBalanceFileScreen />} />
                  <Route path="/accounting/statement-import" element={<StatementImportScreen />} />
                  <Route path="/accounting/capital-calls" element={<CapitalCallIssuanceScreen session={session} />} />
                  <Route path="/accounting/margin-control" element={<MarginControlCenterScreen defaultFundProfileId={reporting?.selectedFundProfileId ?? reporting?.fundProfileId ?? null} />} />
                  <Route path="/accounting/close-calendar" element={<CloseCalendarScreen data={accounting} />} />
                  <Route path="/accounting/approvals/inbox" element={<ApprovalInboxScreen data={accounting} />} />
                  <Route path="/accounting/security-master/detail" element={<AssetDetailScreen />} />
                  <Route path="/accounting/evidence/detail" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/accounting/evidence" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/accounting/*" element={<AccountingScreen data={accounting} multiAssetCoverage={portfolioMultiAssetCoverage} session={session} securityMasterReviewEnabled={isFeatureCapabilityEnabled(featureCapabilities, FEATURE_CAPABILITY_KEYS.securityMaster)} />} />
                  <Route path="/reporting/operations-record" element={<OperationsRecordReleaseScreen data={data} reporting={reporting} />} />
                  <Route path="/reporting/library" element={<ReportLibraryScreen data={reporting} />} />
                  <Route path="/reporting/run" element={<ReportRunParametersScreen
                    data={reporting} accounting={accounting}
                    accountingReadStatus={accountingReadStatus} reportingReadStatus={reportingReadStatus}
                  />} />
                  <Route path="/reporting/preview" element={<ReportPreviewValidationScreen data={reporting} />} />
                  <Route path="/reporting/runs/detail" element={<ReportRunDetailScreen data={reporting} />} />
                  <Route path="/reporting/evidence" element={<EvidenceWorkbenchScreen />} />
                  <Route path="/reporting/*" element={!reporting && (reportingReadStatus === "failed" || reportingReadStatus === "denied")
                    ? <WorkspaceReadFailure workspace="Reporting" reason={workspaceErrors.reporting} onRetry={() => { void refreshWorkspace("reporting"); }} />
                    : <ReportingScreen data={reporting} accounting={accounting} onRefreshLivePortfolioViews={refreshPortfolio} />} />
                  <Route path="/strategy/covered-call" element={<CoveredCallScreen />} />
                  <Route path="/strategy/library" element={<StrategyWorkspace key={researchEdits.scope} edits={researchEdits}
                    account={operatingScopeInput.fundAccountId} readOnly={operator.strategyReadOnly} resume={() => setInvestigationsOpen(true)}
                    tools={(run, section, reports) => section === "monitor" ? <RunMonitoring key={run.runId} runId={run.runId} onRead={reports.monitor} />
                      : <DeploymentDrafts key={run.runId} runId={run.runId} headingLevel={4} readOnly={operator.strategyReadOnly} onReview={reports.deployment} mode={run.mode === "Backtest" ? "research" : run.mode === "Paper" ? "paper" : "live"} />}
                    builder={workspace => <StrategyBuilderScreen onRunAdded={refreshWorkspace} workspace={workspace} />} />} />
                  <Route path="/strategy/builder" element={<StrategyBuilderScreen onRunAdded={refreshWorkspace} />} />
                  <Route path="/strategy/designer" element={<StrategyDesignerScreen fundAccountId={operatingScopeInput.fundAccountId} />} />
                  <Route path="/strategy/formula-workbench" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/strategy/quant-lab" element={<QuantLabScreen />} />
                  <Route path="/strategy/workspaces" element={<PanelWorkspaceScreen />} />
                  <Route path="/strategy/run-ledger" element={<StrategyRunLedgerScreen onLedgerRead={setLedgerRead} />} />
                  {STRATEGY_WORKSTATION_SCREEN_ROUTES.map((route) => (
                    <Route key={route} path={route} element={<StrategyScreen key={operatingScopeInput.fundAccountId ?? ""} data={strategy} fundAccountId={operatingScopeInput.fundAccountId} />} />
                  ))}
                  <Route path="/data/import/start" element={<ImportStartScreen />} />
                  <Route path="/data/quotes" element={<MarketDataScreen />} />
                  <Route path="/data/watchlist" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/data/alerts" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/data/evidence" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/data/security-master" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/data/security-master/*" element={<LegacyWorkspaceRedirect />} />
                  {DATA_WORKSTATION_SCREEN_ROUTES.map((route) => (
                    <Route key={route} path={route} element={dataRouteElement} />
                  ))}
                  {SETTINGS_WORKSTATION_SCREEN_ROUTES.map((route) => (
                    <Route key={route} path={route} element={route === "/settings/diagnostics" ? <>
                      {settingsRouteElement}
                      <TechnicalDetails label="Cross-workspace readiness evidence" className="mt-4">
                        <OperatorReadinessConsole key={operatingScopeInput.fundAccountId ?? ""} strategy={strategy} trading={trading} data={data} accounting={accounting} reporting={reporting} fundAccountId={operatingScopeInput.fundAccountId} />
                      </TechnicalDetails>
                    </> : settingsRouteElement} />
                  ))}
                  {SETTINGS_PROVIDER_SCREEN_ROUTE_PATTERNS.map((route) => (
                    <Route key={route} path={route} element={settingsRouteElement} />
                  ))}
                  <Route path="/overview/*" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/research/*" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/data-operations/*" element={<LegacyWorkspaceRedirect />} />
                  <Route path="/governance/*" element={<LegacyWorkspaceRedirect />} />
                    <Route path="*" element={<NotFoundScreen />} />
                  </Routes>
                </Suspense>
              </RouteErrorBoundary>
            ) : null}
          </div>
        </main>
      </div>

      <WorkstationStatusBar
        items={buildWorkstationStatusItems({
          refresh: workspaceRefresh,
          pageRefresh,
          pageFreshness,
          shellFreshness: resolveShellFreshness(shell.trustStrip),
          droppedEvents
        })}
      />

      <KeyboardShortcutsSheet open={keyboardHelpOpen} onOpenChange={setKeyboardHelpOpen} />
      <InvestigationsDialog
        open={investigationsOpen}
        onOpenChange={setInvestigationsOpen}
        currentPage={typeof currentPageLabel === "string" ? { route: investigationPageRoute, label: currentPageLabel } : null}
        source={investigations}
      />
      <CommandPalette
        open={commandOpen}
        onOpenChange={setCommandOpen}
        workflowLibrary={isFeatureCapabilityEnabled(featureCapabilities, FEATURE_CAPABILITY_KEYS.workflowLibrary) ? workflowLibrary : null}
        workflowPresets={workflowPresets}
        workflowError={workflowError}
        operatorFocusItems={shell.workflowContinuity.operatorFocusCommandItems}
        actionItems={[...(pinPageActionItem ? [pinPageActionItem] : []), ...investigationActionItems, ...paletteActionItems]}
        operatingContextSymbol={operatingContextSymbol}
        operatingScope={operatingScopeInput}
        onPresetUsed={handleWorkflowPresetUsed}
      />
      <ConfirmationHost />
      <OnboardingCoachMark controller={onboardingTour} />
      <ScopePicker
        scopeApplicability={scopeApplicability}
        scopeDimensionsInEffect={scopeDimensionsInEffect}
        open={scopePickerOpen}
        onOpenChange={setScopePickerOpen}
        scope={operatingScopeInput}
        fundAccounts={scopeFundAccountOptions}
        structure={scopeStructure.structure}
        structureLoading={scopeStructure.loading}
        onApply={handleSetOperatingScope}
        recentScopes={recentScopes}
        defaultScope={defaultScope}
        onSaveDefault={handleSaveDefaultScope}
        workflowContext={<WorkflowContextDisclosure viewModel={shell.workflowContinuity} />}
      />
      <Sheet open={navOpen} onOpenChange={setNavOpen} side="left">
        <SheetContent
          side="left"
          aria-labelledby="workspace-navigation-title"
          aria-describedby="workspace-navigation-description"
          className="workstation-nav-sheet-dialog"
        >
          <SheetHeader>
            <SheetTitle id="workspace-navigation-title">Workspace navigation</SheetTitle>
            <SheetDescription id="workspace-navigation-description">
              Move between the seven operator workspaces without losing your current cockpit context.
            </SheetDescription>
            <SheetCloseButton onClick={() => setNavOpen(false)} label="Close workspace navigation" />
          </SheetHeader>
          <SheetBody className="p-0">
            <WorkspaceNav
              className="workstation-nav-sheet"
              operatingContextScope={operatingScopeInput}
              attentionItems={shell.workflowContinuity.operatorFocusCommandItems}
              onNavigate={() => setNavOpen(false)}
              attention={workspaceAttention}
            />
          </SheetBody>
        </SheetContent>
      </Sheet>
    </div>
    </KpiProvider>
    </AmountPassportProvider>
    </PageTrustProvider>
    </WorkspaceFigureContextProvider>
    </ShellStatusSignalsProvider>
    </CrossScreenCountsProvider>
    </OperatingFundAccountProvider>
    </OperatingScopeLabelProvider>
    </FundScopeNarrowingProvider>
    </FundAccountScopeSelectionProvider>
    </ScopePickerOpenerProvider>
    </EntityInspectorProvider>
    <PersonalDrawer scope={operatingScopeInput} />
    </PersonalContext.Provider>
    </MetricPassportSessionProvider>
    </GlobalRefreshProvider>
    </SectionDescriptionPreferences>
  );
}

function buildHeaderWorkspaceSummary(presentation: WorkstationRoutePresentation, workspace: WorkspaceSummary): WorkspaceSummary {
  if (!presentation.isHome) {
    return workspace;
  }

  // The Daily Control Tower is not a workspace: it carries no workspace key, label or maturity.
  return {
    ...workspace,
    label: DAILY_CONTROL_TOWER_LABEL,
    description: DAILY_CONTROL_TOWER_DESCRIPTION
  };
}

function focusRouteTargetWhenReady(
  root: HTMLElement | null,
  targetElementId: string | null,
  fallbackElementId: string
): () => void {
  const requestedTargetId = targetElementId;
  if (!requestedTargetId) {
    focusElementById(fallbackElementId, root);
    return () => undefined;
  }

  if (focusElementById(requestedTargetId, root, false)) {
    return () => undefined;
  }

  let complete = false;
  let fallbackTimeout: number | null = null;
  let targetTimeout: number | null = null;
  let observer: MutationObserver | null = null;

  const cleanup = () => {
    complete = true;
    if (fallbackTimeout !== null) {
      window.clearTimeout(fallbackTimeout);
      fallbackTimeout = null;
    }
    if (targetTimeout !== null) {
      window.clearTimeout(targetTimeout);
      targetTimeout = null;
    }

    observer?.disconnect();
    observer = null;
  };

  const focusRequestedTarget = () => {
    if (complete || !focusElementById(requestedTargetId, root, false)) {
      return;
    }

    cleanup();
  };

  observer = new MutationObserver(focusRequestedTarget);
  observer.observe(root ?? document.body, { childList: true, subtree: true });

  fallbackTimeout = window.setTimeout(() => {
    if (complete) {
      return;
    }

    focusElementById(fallbackElementId, root);
    fallbackTimeout = null;
  }, ROUTE_FOCUS_FALLBACK_DELAY_MS);

  targetTimeout = window.setTimeout(cleanup, ROUTE_FOCUS_WATCHDOG_DELAY_MS);

  return cleanup;
}

class RouteErrorBoundary extends Component<
  { children: ReactNode; routeKey: string; context: WorkstationRouteErrorContext },
  { hasError: boolean; routeKey: string }
> {
  constructor(props: { children: ReactNode; routeKey: string; context: WorkstationRouteErrorContext }) {
    super(props);
    this.state = { hasError: false, routeKey: props.routeKey };
  }

  static getDerivedStateFromError(): { hasError: boolean } {
    return { hasError: true };
  }

  static getDerivedStateFromProps(
    props: { routeKey: string },
    state: { hasError: boolean; routeKey: string }
  ): { hasError: boolean; routeKey: string } | null {
    if (props.routeKey === state.routeKey) {
      return null;
    }

    return { hasError: false, routeKey: props.routeKey };
  }

  componentDidCatch(error: Error, info: ErrorInfo) {
    reportWorkstationRouteError(this.props.context, error, info);
  }

  render() {
    if (this.state.hasError) {
      return (
        <RouteRecoveryPanel
          title="Workbench route failed"
          detail={`Meridian could not render ${this.props.context.routeLabel === this.props.context.workspaceLabel
            ? this.props.context.routeLabel
            : `${this.props.context.routeLabel} in ${this.props.context.workspaceLabel}`}. Return to the Daily Control Tower or retry after refreshing live data.`}
          actionLabel="Open Daily Control Tower"
          actionHref="/"
        />
      );
    }

    return this.props.children;
  }
}

function NotFoundScreen() {
  return (
    <RouteRecoveryPanel
      title="Workbench route not found"
      detail="The requested workstation route is not available in this Meridian build."
      actionLabel="Open Daily Control Tower"
      actionHref="/"
    />
  );
}

function RouteRecoveryPanel({
  title,
  detail,
  actionLabel,
  actionHref
}: {
  title: string;
  detail: string;
  actionLabel: string;
  actionHref: string;
}) {
  return (
    <PanelSurface
      role="alert"
      aria-labelledby="route-recovery-title"
      aria-describedby="route-recovery-detail"
      className="flex flex-col gap-3 p-4 sm:flex-row sm:items-center sm:justify-between"
    >
      <StatusBanner
        tone="danger"
        title={<span id="route-recovery-title">{title}</span>}
        detail={<span id="route-recovery-detail">{detail}</span>}
        className="min-w-0 flex-1 shadow-none"
      />
      <Button asChild variant="default" size="sm" className="shrink-0">
        <Link to={actionHref}>
          <span>{actionLabel}</span>
          <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
        </Link>
      </Button>
    </PanelSurface>
  );
}

function LegacyWorkspaceRedirect() {
  const location = useLocation();
  return <Navigate to={legacyWorkspaceRedirect(location.pathname, location.search, location.hash) ?? "/"} replace />;
}

function WorkspaceRouteFallback({ title }: { title: string }) {
  return (
    <PanelSurface role="status" aria-live="polite" className="flex items-center gap-3 p-4">
      <Skeleton variant="circle" width={16} aria-hidden="true" />
      <div>
        <h2 className="text-sm font-semibold text-foreground">{title}</h2>
        <p className="mt-1 text-xs text-muted-foreground">Preparing the workstation route.</p>
      </div>
    </PanelSurface>
  );
}

function focusElementById(targetElementId: string, fallbackElement: HTMLElement | null, allowFallback = true): boolean {
  const target = document.getElementById(targetElementId) ?? (allowFallback ? fallbackElement : null);
  if (!target) {
    return false;
  }

  const previousTabIndex = target.getAttribute("tabindex");
  if (!target.hasAttribute("tabindex")) {
    target.tabIndex = -1;
  }

  if (typeof target.scrollIntoView === "function") {
    target.scrollIntoView({ block: "start", inline: "nearest" });
  }
  try {
    target.focus({ preventScroll: true });
  } catch {
    target.focus();
  }

  if (previousTabIndex === null) {
    target.addEventListener("blur", () => target.removeAttribute("tabindex"), { once: true });
  }

  return true;
}

function CloseWorkspaceRedirect() {
  const location = useLocation();
  return <Navigate to={closeWorkspaceRedirect(location.pathname, location.search, location.hash) ?? "/today"} replace />;
}
