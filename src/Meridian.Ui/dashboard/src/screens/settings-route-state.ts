import {
  WORKSTATION_ROUTE_CATALOG,
  settingsProviderAdvancedRoute,
  settingsProviderSetupRoute
} from "@/lib/workspace";

export type SettingsRouteViewId =
  | "chooser"
  | "preferences"
  | "access"
  | "operations"
  | "backtest-costs"
  | "providers"
  | "provider-setup"
  | "provider-advanced"
  | "diagnostics"
  | "diagnostics-advanced";

export interface SettingsRouteState {
  view: SettingsRouteViewId;
  providerId: string | null;
  connectionId?: string;
  legacyAlias: boolean;
}

export interface SettingsRouteTab {
  id: "chooser" | "preferences" | "access" | "operations" | "backtest-costs" | "providers" | "diagnostics";
  label: string;
  route: string;
  views: readonly SettingsRouteViewId[];
}

export const SETTINGS_ROUTE_TABS: readonly SettingsRouteTab[] = [
  { id: "chooser", label: "Overview", route: WORKSTATION_ROUTE_CATALOG.settings, views: ["chooser"] },
  { id: "preferences", label: "Preferences", route: WORKSTATION_ROUTE_CATALOG.settingsPreferences, views: ["preferences"] },
  { id: "access", label: "Access", route: WORKSTATION_ROUTE_CATALOG.settingsAccess, views: ["access"] },
  { id: "operations", label: "Accounting Systems", route: WORKSTATION_ROUTE_CATALOG.settingsAccountingSystems, views: ["operations"] },
  { id: "backtest-costs", label: "Backtest Costs", route: WORKSTATION_ROUTE_CATALOG.settingsBacktestCosts, views: ["backtest-costs"] },
  {
    id: "providers",
    label: "Provider Connections",
    route: WORKSTATION_ROUTE_CATALOG.settingsProviders,
    views: ["providers", "provider-setup", "provider-advanced"]
  },
  {
    id: "diagnostics",
    label: "Diagnostics",
    route: WORKSTATION_ROUTE_CATALOG.settingsDiagnostics,
    views: ["diagnostics", "diagnostics-advanced"]
  }
];

export const SETTINGS_ROUTE_VIEW_COPY: Readonly<Record<SettingsRouteViewId, { title: string; description: string }>> = {
  chooser: {
    title: "Settings overview",
    description: "Pick the setup task you need."
  },
  preferences: {
    title: "Workstation preferences",
    description: "Set how the workstation looks. Your choices follow you to other browsers and the desktop app."
  },
  access: {
    title: "Access and authority",
    description: "Review who is signed in and what they are allowed to do."
  },
  operations: {
    title: "External ledger connections",
    description: "Connect external general ledgers, manage asset profiles and set statement reconciliation tolerances."
  },
  "backtest-costs": {
    title: "Backtest costs",
    description: "Set the commission, slippage, and fill presets simulated runs use on this host."
  },
  providers: {
    title: "Provider connections",
    description: "Check provider health and set up or adjust a connection."
  },
  "provider-setup": {
    title: "Guided provider setup",
    description: "Set up one provider connection and verify that it works."
  },
  "provider-advanced": {
    title: "Advanced provider controls",
    description: "Inspect a provider's sync history and turn its connection on or off."
  },
  diagnostics: {
    title: "Current failures and events",
    description: "Start with current failures and recent events that need operator attention."
  },
  "diagnostics-advanced": {
    title: "Advanced diagnostics",
    description: "Inspect effective host configuration, the complete endpoint inventory, runtime capabilities, and backend coverage."
  }
};

export function resolveSettingsRouteState(pathname: string, hash = "", search = pathname.split("?")[1] ?? ""): SettingsRouteState | null {
  const normalizedPath = normalizeSettingsPath(pathname);
  const providerRoute = matchProviderRoute(normalizedPath);
  if (providerRoute) {
    const ids = new URLSearchParams(search).getAll("connectionId");
    // Preserve malformed or duplicate targets as invalid. Never fall back to an unscoped editor.
    if (providerRoute.view === "provider-setup" && ids.length) {
      return { ...providerRoute, connectionId: ids.length === 1 ? ids[0] : "" };
    }
    return providerRoute;
  }

  if (normalizedPath.endsWith("/settings/preferences")) {
    return routeState("preferences");
  }
  if (normalizedPath.endsWith("/settings/access")) {
    return routeState("access");
  }
  if (normalizedPath.endsWith("/settings/accounting-systems")) {
    return routeState("operations");
  }
  if (normalizedPath.endsWith("/settings/backtest-costs")) {
    return routeState("backtest-costs");
  }
  if (normalizedPath.endsWith("/settings/integrations")) {
    return routeState("operations", null, true);
  }
  if (normalizedPath.endsWith("/settings/providers")) {
    return routeState("providers");
  }
  if (normalizedPath.endsWith("/settings/diagnostics/advanced")) {
    return routeState("diagnostics-advanced");
  }
  if (normalizedPath.endsWith("/settings/feature-coverage")) {
    return routeState("diagnostics-advanced", null, true);
  }
  if (normalizedPath.endsWith("/settings/diagnostics")) {
    return routeState("diagnostics");
  }
  if (normalizedPath.endsWith("/settings")) {
    return resolveLegacySettingsHash(hash) ?? routeState("chooser");
  }

  return null;
}

export function resolveLegacySettingsHash(hash: string): SettingsRouteState | null {
  const normalizedHash = hash.trim().replace(/^#/, "").toLowerCase();
  if (!normalizedHash) {
    return null;
  }

  if (normalizedHash === "alpaca-provider-setup") {
    return routeState("provider-setup", "alpaca", true);
  }
  if (normalizedHash === "robinhood-provider-setup") {
    return routeState("provider-setup", "robinhood", true);
  }
  if (normalizedHash === "data-provider-modules") {
    return routeState("provider-setup", "data", true);
  }

  if (normalizedHash === "provider-connection-center") {
    return routeState("providers", null, true);
  }
  const providerConnectionMatch = normalizedHash.match(/^provider-([a-z0-9._%-]+?)(?:-connection)?$/);
  if (providerConnectionMatch?.[1]) {
    return routeState("provider-setup", safeDecodeProviderId(providerConnectionMatch[1]), true);
  }

  if (normalizedHash === "diagnostic-endpoints") {
    return routeState("diagnostics-advanced", null, true);
  }
  if (normalizedHash === "effective-configuration") {
    return routeState("diagnostics-advanced", null, true);
  }
  if (normalizedHash === "runtime-feature-capabilities" || normalizedHash === "backend-capability-coverage") {
    return routeState("diagnostics-advanced", null, true);
  }
  if (normalizedHash === "settings-appearance" || normalizedHash === "settings-notifications") {
    return routeState("preferences", null, true);
  }
  if (normalizedHash === "settings-overview" || normalizedHash === "profile-authentication" || normalizedHash === "scoped-access-control") {
    return routeState("access", null, true);
  }
  if (normalizedHash === "fund-operations-control-center" || normalizedHash === "asset-profile-accounting") {
    return routeState("operations", null, true);
  }
  return null;
}

export function canonicalSettingsRouteForState(state: Pick<SettingsRouteState, "view" | "providerId" | "connectionId">): string {
  switch (state.view) {
    case "chooser":
      return WORKSTATION_ROUTE_CATALOG.settings;
    case "preferences":
      return WORKSTATION_ROUTE_CATALOG.settingsPreferences;
    case "access":
      return WORKSTATION_ROUTE_CATALOG.settingsAccess;
    case "operations":
      return WORKSTATION_ROUTE_CATALOG.settingsAccountingSystems;
    case "backtest-costs":
      return WORKSTATION_ROUTE_CATALOG.settingsBacktestCosts;
    case "providers":
      return WORKSTATION_ROUTE_CATALOG.settingsProviders;
    case "provider-setup":
      return settingsProviderSetupRoute(state.providerId ?? "provider") +
        (state.connectionId === undefined ? "" : `?connectionId=${encodeURIComponent(state.connectionId)}`);
    case "provider-advanced":
      return settingsProviderAdvancedRoute(state.providerId ?? "provider");
    case "diagnostics":
      return WORKSTATION_ROUTE_CATALOG.settingsDiagnostics;
    case "diagnostics-advanced":
      return WORKSTATION_ROUTE_CATALOG.settingsDiagnosticsAdvanced;
  }
}

function matchProviderRoute(pathname: string): SettingsRouteState | null {
  const match = pathname.match(/\/settings\/providers\/([^/]+)\/(setup|advanced)$/);
  if (!match?.[1] || !match[2]) {
    return null;
  }

  return routeState(
    match[2] === "advanced" ? "provider-advanced" : "provider-setup",
    safeDecodeProviderId(match[1])
  );
}

function normalizeSettingsPath(pathname: string): string {
  const normalized = pathname.split(/[?#]/)[0]?.replace(/\/+$/, "").toLowerCase() ?? "";
  return normalized || "/";
}

function safeDecodeProviderId(value: string): string {
  try {
    return decodeURIComponent(value);
  } catch {
    return value;
  }
}

function routeState(
  view: SettingsRouteViewId,
  providerId: string | null = null,
  legacyAlias = false
): SettingsRouteState {
  return { view, providerId, legacyAlias };
}
