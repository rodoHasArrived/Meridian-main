import { useEffect, useMemo, useRef, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { SlidersHorizontal } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { apiGetJson } from "@/lib/api/http-client";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import {
  loadConfigurationChanges,
  type ConfigurationChangeImpact,
  type ConfigurationChangeStatus
} from "@/screens/settings-change-impact";

/** One resolved setting from <c>/api/config/effective</c>. Secrets arrive as [set] or [empty]. */
export interface EffectiveConfigurationEntry {
  key: string;
  value: string;
  source: string;
  impact: ConfigurationChangeImpact;
  overriddenValue?: string | null;
}

/** A recognized environment variable that is set; its value is never returned. */
export interface EffectiveConfigurationEnvironmentOverride {
  envVar: string;
  configPath: string;
  isSensitive: boolean;
}

export interface EffectiveConfigurationResponse {
  timestamp: string;
  overlayFile?: string | null;
  entries: EffectiveConfigurationEntry[];
  environmentOverrides: EffectiveConfigurationEnvironmentOverride[];
}

/** Must match the anchor and query that effectiveConfigurationHref builds. */
export const EFFECTIVE_CONFIGURATION_SECTION_ID = "effective-configuration";
export const EFFECTIVE_CONFIGURATION_SETTING_PARAM = "setting";

const loadEffectiveConfiguration = (signal: AbortSignal) =>
  apiGetJson<EffectiveConfigurationResponse>("/api/config/effective", { signal, allowDevelopmentFallback: false });

export type EffectiveSourceKind = "default" | "config" | "overlay" | "environment" | "unknown";

export interface EffectiveSourceDescription {
  kind: EffectiveSourceKind;
  label: string;
  /** Environment variable or overlay file name, when the source names one. */
  origin: string | null;
}

export function describeEffectiveSource(source: string): EffectiveSourceDescription {
  if (source === "default") return { kind: "default", label: "Default", origin: null };
  if (source === "config") return { kind: "config", label: "Config file", origin: null };
  if (source.startsWith("env:")) {
    const variable = source.slice("env:".length);
    return { kind: "environment", label: "Environment variable", origin: variable };
  }
  if (source.startsWith("overlay:")) {
    const file = source.slice("overlay:".length);
    return { kind: "overlay", label: "Overlay file", origin: file };
  }
  return { kind: "unknown", label: source, origin: null };
}

const impactLabels: Record<ConfigurationChangeImpact, string> = {
  Live: "Live",
  ReconnectProvider: "Provider reconnect",
  RestartHost: "Host restart"
};

const sourceBadgeVariant: Record<EffectiveSourceKind, "outline" | "warning" | "default"> = {
  default: "outline",
  config: "default",
  overlay: "warning",
  environment: "warning",
  unknown: "outline"
};

/** True when a saved-but-not-applied change covers this setting path. */
export function isPendingPath(path: string, pending: readonly { path: string }[]): boolean {
  const normalized = path.toLowerCase();
  return pending.some(change => {
    const candidate = change.path.toLowerCase();
    return normalized === candidate || normalized.startsWith(`${candidate}.`) || candidate.startsWith(`${normalized}.`);
  });
}

/** The top-level configuration section a setting belongs to. */
export function settingSection(key: string): string {
  return key.split(".")[0] || key;
}

/** Filters by key, value, or source and orders by key. */
export function filterEffectiveEntries(entries: readonly EffectiveConfigurationEntry[], search: string): EffectiveConfigurationEntry[] {
  const needle = search.trim().toLowerCase();
  const visible = needle.length === 0
    ? entries
    : entries.filter(entry =>
        entry.key.toLowerCase().includes(needle)
        || entry.value.toLowerCase().includes(needle)
        || entry.source.toLowerCase().includes(needle));
  return [...visible].sort((left, right) => left.key.localeCompare(right.key));
}

type LoadState =
  | { kind: "loading" }
  | { kind: "ready"; data: EffectiveConfigurationResponse }
  | { kind: "denied" }
  | { kind: "error" };

function isDenied(failure: unknown): boolean {
  return typeof failure === "object" && failure !== null && "status" in failure
    && (failure.status === 401 || failure.status === 403);
}

/**
 * Read-only table of the values the host resolves (saved file, overlay file, environment
 * overrides), with each value's source, the value an override replaced, and when a change applies.
 */
export function SettingsEffectiveConfigurationSection({
  loadConfiguration = loadEffectiveConfiguration,
  loadChanges = loadConfigurationChanges
}: {
  loadConfiguration?: (signal: AbortSignal) => Promise<EffectiveConfigurationResponse>;
  loadChanges?: (signal: AbortSignal) => Promise<ConfigurationChangeStatus>;
}) {
  const [searchParams] = useSearchParams();
  const requestedSetting = searchParams.get(EFFECTIVE_CONFIGURATION_SETTING_PARAM) ?? "";
  const [search, setSearch] = useState(requestedSetting);
  const [state, setState] = useState<LoadState>({ kind: "loading" });
  const [pending, setPending] = useState<ConfigurationChangeStatus["pendingChanges"]>([]);
  const [refresh, setRefresh] = useState(0);
  const sectionRef = useRef<HTMLDivElement>(null);

  useEffect(() => { setSearch(requestedSetting); }, [requestedSetting]);

  useEffect(() => {
    const controller = new AbortController();
    setState(current => current.kind === "ready" ? current : { kind: "loading" });
    void loadConfiguration(controller.signal)
      .then(data => { if (!controller.signal.aborted) setState({ kind: "ready", data }); })
      .catch(failure => {
        if (controller.signal.aborted) return;
        setState(isDenied(failure) ? { kind: "denied" } : { kind: "error" });
      });
    // Pending status is supplementary: if it cannot be read, the table still shows resolved values.
    void loadChanges(controller.signal)
      .then(status => { if (!controller.signal.aborted) setPending(status.pendingChanges ?? []); })
      .catch(() => { if (!controller.signal.aborted) setPending([]); });
    return () => controller.abort();
  }, [loadConfiguration, loadChanges, refresh]);

  useOnGlobalRefresh(() => setRefresh(value => value + 1));

  useEffect(() => {
    const reload = () => setRefresh(value => value + 1);
    window.addEventListener("meridian:configuration-saved", reload);
    return () => window.removeEventListener("meridian:configuration-saved", reload);
  }, []);

  useEffect(() => {
    if (requestedSetting && state.kind === "ready") {
      sectionRef.current?.scrollIntoView?.({ block: "start" });
    }
  }, [requestedSetting, state.kind]);

  const rows = useMemo(
    () => state.kind === "ready" ? filterEffectiveEntries(state.data.entries, search) : [],
    [state, search]);
  const columns = useMemo(() => effectiveConfigurationColumns(pending), [pending]);
  const overriddenCount = state.kind === "ready"
    ? state.data.entries.filter(entry => entry.source.startsWith("env:") || entry.source.startsWith("overlay:")).length
    : 0;
  const visibleCount = rows.length;

  return (
    <Card id={EFFECTIVE_CONFIGURATION_SECTION_ID} ref={sectionRef} className="panel-surface scroll-mt-6">
      <CardHeader>
        <div className="eyebrow-label">Host configuration</div>
        <CardTitle className="flex items-center gap-2 text-base">
          <SlidersHorizontal className="h-4 w-4 text-primary" aria-hidden="true" />
          Effective configuration
        </CardTitle>
        <CardDescription className="mt-2">
          The values the host resolves from the saved file, its environment overlay file, and environment
          variables. Credentials and free-form text show only whether they are set.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        {state.kind === "loading" ? (
          <p role="status" className="text-sm text-muted-foreground">Loading effective configuration…</p>
        ) : null}
        {state.kind === "denied" ? (
          <p role="status" className="text-sm text-muted-foreground">
            Viewing effective configuration requires the ViewConfig permission.
          </p>
        ) : null}
        {state.kind === "error" ? (
          <div role="status" className="flex flex-wrap items-center gap-2 text-sm text-muted-foreground">
            <span>Effective configuration is unavailable. The saved file or an environment override may be invalid.</span>
            <Button size="sm" variant="outline" onClick={() => setRefresh(value => value + 1)}>Retry</Button>
          </div>
        ) : null}
        {state.kind === "ready" ? (
          <>
            <div className="flex flex-col gap-2 sm:flex-row sm:items-center sm:justify-between">
              <label className="flex w-full max-w-sm flex-col gap-1 text-xs font-medium text-muted-foreground">
                Search settings
                <Input
                  type="search"
                  value={search}
                  onChange={event => setSearch(event.target.value)}
                  placeholder="Setting, value, or source"
                  aria-describedby="effective-configuration-summary"
                />
              </label>
              <p id="effective-configuration-summary" className="text-xs text-muted-foreground" aria-live="polite">
                {visibleCount} of {state.data.entries.length} settings
                {overriddenCount > 0 ? ` · ${overriddenCount} overridden outside the saved file` : ""}
                {state.data.overlayFile ? ` · overlay ${state.data.overlayFile}` : ""}
              </p>
            </div>
            <DenseDataTable
              ariaLabel="Effective host configuration"
              caption={null}
              columns={columns}
              rows={rows}
              getRowId={entry => entry.key}
              getRowAriaLabel={entry => entry.key}
              getRowClassName={entry =>
                requestedSetting.length > 0 && entry.key.toLowerCase() === requestedSetting.toLowerCase()
                  ? "bg-primary/10"
                  : undefined}
              emptyText={`No settings match “${search}”.`}
              defaultSort={{ columnId: "section", direction: "asc" }}
              maxVisibleRows={null}
              tableClassName="min-w-[44rem]"
            />
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}

function effectiveConfigurationColumns(
  pending: readonly { path: string }[]
): DenseDataTableColumn<EffectiveConfigurationEntry>[] {
  return [
    {
      id: "section",
      label: "Section",
      sortValue: entry => `${settingSection(entry.key)}\u0000${entry.key}`,
      render: entry => <span className="text-xs text-muted-foreground">{settingSection(entry.key)}</span>
    },
    {
      id: "setting",
      label: "Setting",
      rowHeader: true,
      sortValue: entry => entry.key,
      render: entry => <span className="font-mono text-xs text-foreground">{entry.key}</span>
    },
    {
      id: "value",
      label: "Running value",
      render: entry => (
        <>
          <span className="break-all font-mono text-xs text-foreground">{entry.value}</span>
          {entry.overriddenValue != null ? (
            <div className="mt-1 text-xs text-muted-foreground">
              Replaces <span className="font-mono">{entry.overriddenValue}</span>
            </div>
          ) : null}
        </>
      )
    },
    {
      id: "source",
      label: "Source",
      sortValue: entry => entry.source,
      render: entry => {
        const source = describeEffectiveSource(entry.source);
        return (
          <>
            <Badge variant={sourceBadgeVariant[source.kind]}>{source.label}</Badge>
            {source.origin ? <div className="mt-1 break-all font-mono text-xs text-muted-foreground">{source.origin}</div> : null}
            {source.kind === "environment" ? (
              <p className="mt-1 text-xs text-muted-foreground">
                Edits to this field save to the file but don’t take effect while this variable is set.
              </p>
            ) : null}
          </>
        );
      }
    },
    {
      id: "impact",
      label: "Takes effect",
      sortValue: entry => entry.impact,
      render: entry => (
        <span className="text-xs">
          <span className="text-foreground">{impactLabels[entry.impact] ?? entry.impact}</span>
          {isPendingPath(entry.key, pending) ? <span className="mt-1 block"><Badge variant="warning">Saved change pending</Badge></span> : null}
        </span>
      )
    }
  ];
}
