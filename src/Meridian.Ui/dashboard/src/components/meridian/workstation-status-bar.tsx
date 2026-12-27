import { formatTimestamp, isUnavailableLabel } from "@/lib/format";
import type { WorkspaceRefresh } from "@/hooks/use-workstation-data";
import type { PageFreshness, PageRefreshPhase } from "@/lib/page-trust-context";
import { cn } from "@/lib/utils";

export interface WorkstationStatusBarItem {
  key: string;
  label?: string;
  value: string;
  status?: "ok" | "warn" | "err";
  push?: boolean;
}

export interface WorkstationStatusBarProps {
  items: WorkstationStatusBarItem[];
}

/**
 * Concrete workstation status bar: the near-black telemetry footer shared by
 * the web shell and the design-system shell reference.
 */
export function WorkstationStatusBar({ items }: WorkstationStatusBarProps) {
  return (
    <footer className="workstation-statusbar" aria-label="Workstation status" aria-live="polite" aria-atomic="true">
      {items.map((item) => (
        <span
          key={item.key}
          className={cn("workstation-statusbar-item", item.push && "workstation-statusbar-item-push")}
        >
          {item.status ? (
            <span className={`workstation-statusbar-dot workstation-statusbar-dot-${item.status}`} aria-hidden="true" />
          ) : null}
          {item.label ? <span className="workstation-statusbar-label">{item.label}</span> : null}
          <span className="workstation-statusbar-value">{item.value}</span>
        </span>
      ))}
    </footer>
  );
}

const MAX_FRESHNESS_VALUE_LENGTH = 56;

function refreshItem(refresh: WorkspaceRefresh, panel: PageRefreshPhase | null): WorkstationStatusBarItem {
  const item = { key: "sync", label: "Sync" };
  const phases = [refresh.phase, panel];
  if (phases.includes("failed")) return { ...item, status: "err", value: "Refresh failed" };
  if (phases.includes("partial")) return { ...item, status: "warn", value: "Refresh incomplete" };
  if (phases.includes("refreshing")) return { ...item, status: "warn", value: "Refreshing" };
  if (refresh.lastSucceededAt && Number.isFinite(Date.parse(refresh.lastSucceededAt))) {
    return { ...item, status: "ok", value: `Last refresh ${formatTimestamp(refresh.lastSucceededAt)}` };
  }
  return { ...item, status: "warn", value: "Refresh time unknown" };
}

function freshnessItem(page: PageFreshness | null): WorkstationStatusBarItem {
  const item = { key: "freshness", label: "Freshness" };
  if (page?.tone === "blocked" || page?.tone === "review") {
    return {
      ...item, status: page.tone === "blocked" ? "err" : "warn",
      value: truncateStatusValue(page.value?.trim() || (page.tone === "blocked" ? "blocked" : "needs review"))
    };
  }
  // A healthy provider, a connected service and a successful HTTP request do not date a figure.
  if (!page || page.tone === "unknown" || !page.value || isUnavailableLabel(page.value)) {
    return { ...item, status: "warn", value: "unknown" };
  }
  return { ...item, status: "ok", value: truncateStatusValue(page.value) };
}

export function buildWorkstationStatusItems({
  refresh,
  pageRefresh = null,
  pageFreshness = null,
  shellFreshness = null,
  droppedEvents = null
}: {
  refresh: WorkspaceRefresh;
  pageRefresh?: PageRefreshPhase | null;
  pageFreshness?: PageFreshness | null;
  shellFreshness?: PageFreshness | null;
  droppedEvents?: { total: number; symbols: number } | null;
}): WorkstationStatusBarItem[] {
  // Keep both warnings when the page is stale and the masthead reports a different issue.
  const sources: WorkstationStatusBarItem[] = [];
  if (shellFreshness?.tone === "blocked" || shellFreshness?.tone === "review") {
    sources.push({
      key: "sources", label: "Sources", status: shellFreshness.tone === "blocked" ? "err" : "warn",
      value: truncateStatusValue(shellFreshness.value ?? "needs review")
    });
  }

  return [
    refreshItem(refresh, pageRefresh),
    freshnessItem(pageFreshness),
    ...sources,
    // Data the pipeline discarded is a loss no freshness check reports, so it gets its own segment.
    ...(droppedEvents && droppedEvents.total > 0
      ? [{
        key: "dropped",
        status: "warn" as const,
        label: "Dropped",
        value: `${droppedEvents.total.toLocaleString("en-US")} ${droppedEvents.total === 1 ? "event" : "events"}`
          + (droppedEvents.symbols > 0 ? ` · ${droppedEvents.symbols.toLocaleString("en-US")} ${droppedEvents.symbols === 1 ? "symbol" : "symbols"}` : "")
      }]
      : [])
  ];
}

function truncateStatusValue(value: string): string {
  const trimmed = value.trim();
  return trimmed.length > MAX_FRESHNESS_VALUE_LENGTH
    ? `${trimmed.slice(0, MAX_FRESHNESS_VALUE_LENGTH - 1).trimEnd()}…`
    : trimmed;
}
