import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { pluralizeCount } from "@/lib/format";
import type { AppShellWorkspaceErrorMap } from "@/app-shell.status-panel";
import {
  buildDataProvenanceBadgeViewModel,
  type DataProvenanceKind
} from "@/app-shell.data-provenance-badge";
import { buildShellSystemStatus, type ShellSystemStatus } from "@/app-shell.system-status";
import type { DataWorkspaceResponse, SessionInfo } from "@/types";
import { countProviderHealth, isProviderSetUp } from "@/lib/cross-screen-counts";
import type { WorkstationCrossScreenCounts, WorkstationProviderHealthCount } from "@/types/cross-screen-counts";

export type AppShellTrustStripTone = "ready" | "review" | "blocked" | "pending";

export interface AppShellTrustStripItem {
  id: string;
  label: string;
  value: string;
  detail: string;
  tone: AppShellTrustStripTone;
  ariaLabel: string;
  href: string | null;
  actionLabel: string | null;
}

/**
 * The session environment as the masthead pill's leading segment. PAPER vs LIVE is the one
 * fact an operator cannot afford to lose, so it carries its own variant (LIVE uses the
 * alarm-red `--live-env` token) and never shrinks, whatever else the pill truncates.
 */
export interface AppShellTrustStripEnvironment {
  label: string;
  variant: "live" | "paper" | "research" | "default";
  /**
   * The data qualifier that rides beside the environment: SEEDED, SIMULATED, SAMPLE or UNKNOWN
   * whenever the loaded data is not confirmed real, and null for real data. It replaces the
   * separate sample-data chip, so the badge is the one place that says what the operator is
   * looking at.
   */
  dataLabel: string | null;
}

export interface AppShellTrustStripState {
  ariaLabel: string;
  environment: AppShellTrustStripEnvironment;
  items: AppShellTrustStripItem[];
}

function buildTrustStripEnvironment(
  systemStatus: ShellSystemStatus
): AppShellTrustStripEnvironment {
  const { badgeLabel, variant } = systemStatus.environment;
  return { label: badgeLabel, variant, dataLabel: systemStatus.provenance.qualifier };
}

/**
 * The one rule for the data-source tone, read by the masthead, every page status row and Today.
 *
 * Declared demo data on a PAPER or RESEARCH session is the expected state: the environment badge
 * names it permanently, so it is not also raised as a warning. It becomes an issue only when the
 * operator could be misled: provenance that was never confirmed, or non-real data inside a LIVE
 * session.
 */
export function resolveDataSourceTone(
  provenance: DataProvenanceKind,
  environment: SessionInfo["environment"] | null | undefined
): AppShellTrustStripTone {
  if (provenance === "real") {
    return "ready";
  }
  if (provenance === "unknown") {
    return "review";
  }
  return environment === "live" ? "blocked" : "ready";
}

/**
 * Who the environment line is about: the signed-in operator on their desk, or the desk session while
 * the username is unknown. The session displayName is a desk label, never presented as the person.
 */
function describeSessionSubject(session: SessionInfo, signedInUsername: string | null): string {
  const operator = signedInUsername?.trim();
  return operator
    ? `${operator} on the ${session.displayName} session`
    : `The ${session.displayName} session`;
}

export function buildTrustStripState({
  loading,
  bootstrapFailed,
  usingDevelopmentFixtures,
  dataProvenance,
  workspaceErrors,
  session,
  signedInUsername = null,
  data,
  crossScreenCounts = null
}: {
  loading: boolean;
  bootstrapFailed: boolean;
  usingDevelopmentFixtures: boolean;
  dataProvenance?: DataProvenanceKind;
  workspaceErrors: AppShellWorkspaceErrorMap;
  session: SessionInfo | null;
  /** The signed-in operator. The session's `displayName` is a desk label, not the person. */
  signedInUsername?: string | null;
  data: DataWorkspaceResponse | null;
  /** The shell's cross-screen counts; used for provider health on routes without the Data workspace. */
  crossScreenCounts?: WorkstationCrossScreenCounts | null;
}): AppShellTrustStripState {
  const providerPosture = buildProviderTrustStripItem({
    data,
    sharedProviders: crossScreenCounts?.providers ?? null,
    loading,
    bootstrapFailed,
    dataWorkspaceError: workspaceErrors.data
  });
  // Environment and provenance come from the shared system-status model: the environment row
  // names the session's execution environment only, and the provenance row qualifies the data.
  const systemStatus = buildShellSystemStatus({
    session,
    sessionLoading: loading,
    dataProvenance,
    usingDevelopmentFixtures
  });
  const resolvedProvenance = systemStatus.provenance.kind;
  const provenanceBadge = buildDataProvenanceBadgeViewModel({
    provenance: resolvedProvenance
  });

  const environmentValue = loading ? "Loading" : systemStatus.environment.label;
  // The environment is identity, not a warning: LIVE is announced by the alarm-red badge and
  // never counted as an issue on its own. It is reviewed when the data beside it is not verified real.
  const environmentTone: AppShellTrustStripTone = loading
    ? "pending"
    : !systemStatus.provenance.verifiedReal || systemStatus.environment.kind === "unknown" ? "review" : "ready";
  const provenanceQualifier = systemStatus.provenance.verifiedReal
    ? ""
    : resolvedProvenance === "unknown"
      ? " Data provenance is unverified; the environment does not establish real data."
      : " Non-real data is loaded; the environment does not change its provenance.";
  const environmentDetail = loading
    ? "Session environment is loading."
    : session
      ? `${describeSessionSubject(session, signedInUsername)} is operating in ${environmentValue.toLowerCase()} mode.${provenanceQualifier}`
      : `Session environment is not loaded.${provenanceQualifier}`;
  // Readiness navigation only when a LIVE session agrees with verified real data.
  const liveReady = !loading && systemStatus.environment.kind === "live" && systemStatus.provenance.verifiedReal;

  const dataSourceValue = resolvedProvenance.toUpperCase();
  const dataSourceTone = resolveDataSourceTone(resolvedProvenance, session?.environment);
  const dataSourceDetail = provenanceBadge.visible
    ? dataSourceTone === "blocked"
      ? `${provenanceBadge.headline} in a LIVE session. ${provenanceBadge.detail}`
      : `${provenanceBadge.headline}. ${provenanceBadge.detail}`
    : "Server mode evidence identifies the loaded workstation data as real.";
  const dataSourceHref = provenanceBadge.visible
    ? WORKSTATION_ROUTE_CATALOG.dataProviders
    : null;
  const dataSourceActionLabel = provenanceBadge.visible
    ? "Connect live source"
    : null;

  return {
    ariaLabel: "Workstation build, environment, provenance, and provider health",
    // Follows the session itself, not the workspace bootstrap: the session card this badge
    // replaced showed PAPER/LIVE as soon as the session resolved, so a known environment is
    // never hidden behind LOADING while workspace data is still arriving.
    environment: buildTrustStripEnvironment(systemStatus),
    items: [
      {
        id: "build",
        label: "Build",
        value: `v${__APP_VERSION__}`,
        detail: "Current Meridian web release.",
        tone: "ready",
        ariaLabel: `Build ${__APP_VERSION__}. Current Meridian web release.`,
        href: null,
        actionLabel: null
      },
      {
        id: "mode",
        label: "Environment",
        value: environmentValue,
        detail: environmentDetail,
        tone: environmentTone,
        ariaLabel: `Environment ${environmentValue}. ${environmentDetail}`,
        href: liveReady ? WORKSTATION_ROUTE_CATALOG.tradingReadiness : null,
        actionLabel: liveReady ? "Review readiness" : null
      },
      {
        id: "source",
        label: "Provenance",
        value: dataSourceValue,
        detail: dataSourceDetail,
        tone: dataSourceTone,
        ariaLabel: `Data provenance ${dataSourceValue}. ${dataSourceDetail}`,
        href: dataSourceHref,
        actionLabel: dataSourceActionLabel
      },
      providerPosture
    ]
  };
}

function buildProviderTrustStripItem({
  data,
  sharedProviders,
  loading,
  bootstrapFailed,
  dataWorkspaceError
}: {
  data: DataWorkspaceResponse | null;
  sharedProviders: WorkstationProviderHealthCount | null;
  loading: boolean;
  bootstrapFailed: boolean;
  dataWorkspaceError?: string;
}): AppShellTrustStripItem {
  // Last-loaded provider rows and the shared count may predate the failed read.
  if (dataWorkspaceError) {
    const detail = `Data workspace failed: ${dataWorkspaceError}`;
    return {
      id: "providers", label: "Providers", value: "Unavailable", tone: "blocked",
      detail, ariaLabel: `Providers Unavailable. ${detail}`,
      href: WORKSTATION_ROUTE_CATALOG.settingsBackendCapabilityCoverage, actionLabel: "Open diagnostics"
    };
  }
  if (!data && sharedProviders?.total === 0) return noProviderSetUpItem();
  if (!data && sharedProviders) {
    // Routes that do not load the Data workspace show the same count the Data screen shows.
    const value = `${sharedProviders.healthy} of ${sharedProviders.total} healthy`;
    const detail = `${formatCount(sharedProviders.healthy, "provider")} healthy of ${sharedProviders.total} listed in Data providers.`;
    return {
      id: "providers",
      label: "Providers",
      value,
      detail,
      tone: sharedProviders.total > 0 && sharedProviders.healthy === sharedProviders.total ? "ready" : "review",
      ariaLabel: `Providers ${value}. ${detail}`,
      href: WORKSTATION_ROUTE_CATALOG.dataProviders,
      actionLabel: "Open provider health"
    };
  }

  if (!data) {
    if (loading) {
      return {
        id: "providers",
        label: "Providers",
        value: "Pending",
        detail: "Provider health has not loaded yet.",
        tone: "pending",
        ariaLabel: "Providers Pending. Provider health has not loaded yet.",
        href: null,
        actionLabel: null
      };
    }

    const failed = bootstrapFailed;
    const detail = failed
        ? "Workspace bootstrap failed before provider health loaded."
        : "Provider health is unavailable in the loaded workspace data.";
    return {
      id: "providers",
      label: "Providers",
      value: "Unavailable",
      detail,
      tone: failed ? "blocked" : "review",
      ariaLabel: `Providers Unavailable. ${detail}`,
      href: failed
        ? WORKSTATION_ROUTE_CATALOG.settingsBackendCapabilityCoverage
        : WORKSTATION_ROUTE_CATALOG.dataProviders,
      actionLabel: failed ? "Open diagnostics" : "Open provider health"
    };
  }

  const listed = data.providers ?? [];
  const providers = listed.filter(isProviderSetUp);
  if (providers.length === 0 && listed.length > 0) {
    return noProviderSetUpItem();
  }
  if (providers.length === 0) {
    return {
      id: "providers",
      label: "Providers",
      value: "No providers",
      detail: "No provider status rows are available in the current workspace data.",
      tone: "review",
      ariaLabel: "Providers No providers. No provider status rows are available in the current workspace data.",
      href: WORKSTATION_ROUTE_CATALOG.settingsAlpacaProviderSetup,
      actionLabel: "Configure provider"
    };
  }

  const blocked = providers.filter((provider) => provider.status === "Blocked").length;
  const degraded = providers.filter((provider) => provider.status === "Degraded").length;
  const warning = providers.filter((provider) => provider.status === "Warning").length;
  const healthy = countProviderHealth(providers)?.healthy ?? 0;
  const unverified = providers.length - blocked - degraded - warning - healthy;
  const value = blocked > 0
    ? `${blocked} blocked`
    : degraded > 0
      ? `${degraded} degraded`
      : warning > 0
        ? `${warning} warning`
        : unverified > 0
          ? `${unverified} unverified`
        : `${healthy} of ${providers.length} healthy`;
  const detail = blocked > 0
    ? `${formatCount(blocked, "provider")} blocked; restore provider connectivity before relying on workstation data.`
    : degraded > 0
      ? `${formatCount(degraded, "provider")} degraded; open Data providers before trading decisions.`
      : warning > 0
        ? `${formatCount(warning, "provider")} warning; review provider trust before relying on fresh data.`
        : unverified > 0
          ? `${formatCount(unverified, "provider")} has unverified health; inspect provider evidence before relying on fresh data.`
        : `${formatCount(healthy, "provider")} healthy in the loaded provider data.`;
  const needsAction = blocked > 0 || degraded > 0 || warning > 0 || unverified > 0;
  const tone: AppShellTrustStripTone = blocked > 0 || degraded > 0
    ? "blocked"
    : warning > 0 || unverified > 0
      ? "review"
      : "ready";

  return {
    id: "providers",
    label: "Providers",
    value,
    detail,
    tone,
    ariaLabel: `Providers ${value}. ${detail}`,
    href: needsAction
      ? WORKSTATION_ROUTE_CATALOG.dataProviders
      : null,
    actionLabel: needsAction ? "Open provider health" : null
  };
}

/** With no provider at all there is no live data source, which is worth saying once. */
function noProviderSetUpItem(): AppShellTrustStripItem {
  const detail = "No provider is set up yet. Set one up in Settings to load live data.";
  return {
    id: "providers", label: "Providers", value: "None set up", tone: "review", detail,
    ariaLabel: `Providers None set up. ${detail}`,
    href: WORKSTATION_ROUTE_CATALOG.settingsProviders, actionLabel: "Set up a provider"
  };
}

function formatCount(count: number, singular: string, plural = `${singular}s`): string {
  return pluralizeCount(count, singular, { plural });
}

/** The workstation-wide freshness fact the status bar starts from; see `resolveShellFreshness`. */
export interface AppShellFreshness {
  tone: "ready" | "review" | "blocked" | "unknown";
  value: string | null;
}

const SHELL_FRESHNESS_ITEMS = ["source", "providers"] as const;
const SHELL_TONE_RANK: Record<AppShellTrustStripTone, number> = { pending: 0, ready: 1, review: 2, blocked: 3 };

/** Source health may warn about freshness but never proves an observation is current. */
export function resolveShellFreshness(state: Pick<AppShellTrustStripState, "items">): AppShellFreshness {
  const items = state.items.filter((item) => (SHELL_FRESHNESS_ITEMS as readonly string[]).includes(item.id));
  if (items.length === 0) return { tone: "unknown", value: null };
  const worst = items.reduce((current, item) => SHELL_TONE_RANK[item.tone] > SHELL_TONE_RANK[current.tone] ? item : current);
  if (worst.tone === "pending" || worst.tone === "ready") return { tone: "unknown", value: null };
  return { tone: worst.tone, value: `${worst.label} ${worst.value}` };
}
