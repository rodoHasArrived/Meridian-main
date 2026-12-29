import { buildOperatorFocusCandidate, type OperatorFocusCandidate } from "@/app-shell.operator-focus";
import { providerHistoryHref } from "@/lib/provider-history-link";
import { settingsProviderConnectionRoute, WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import type { DataBackfillRecord, DataProviderRecord, DataWorkspaceResponse } from "@/types";

export function buildDataOperatorFocusItems(data: DataWorkspaceResponse | null): OperatorFocusCandidate[] {
  if (!data) {
    return [];
  }

  return [
    ...(data.providers ?? [])
      .map((provider, index) => buildOperatorFocusCandidateFromProvider(provider, index))
      .filter((item): item is OperatorFocusCandidate => Boolean(item)),
    ...(data.backfills ?? [])
      .map((backfill, index) => buildOperatorFocusCandidateFromBackfill(backfill, index))
      .filter((item): item is OperatorFocusCandidate => Boolean(item)),
    ...(data.exports ?? [])
      .filter((item) => item.status === "Attention")
      .map((item, index) => buildOperatorFocusCandidate({
        id: `data-export:${item.exportId}`,
        label: `${item.profile} export needs attention`,
        detail: `${item.target} export has ${item.rows} rows as of ${item.updatedAt}.`,
        route: WORKSTATION_ROUTE_CATALOG.data,
        workspaceLabel: "Data",
        actionLabel: "Open data exports",
        tone: "review",
        sourcePriority: 20,
        sourceIndex: index
      }))
  ];
}

function buildOperatorFocusCandidateFromProvider(
  provider: DataProviderRecord,
  index: number
): OperatorFocusCandidate | null {
  if (provider.status === "Healthy") {
    return null;
  }
  const name = provider.displayName ?? provider.provider;
  if (provider.setupNotStarted) {
    return buildOperatorFocusCandidate({
      id: `provider:${provider.provider}`,
      setupNotStarted: true,
      label: `${name} not set up`,
      detail: provider.recommendedAction ?? "Set it up only if you want to use it.",
      route: settingsProviderConnectionRoute(provider.providerId ?? provider.provider),
      workspaceLabel: "Settings",
      actionLabel: "Set up",
      tone: "pending",
      sourcePriority: 90,
      sourceIndex: index
    });
  }

  return buildOperatorFocusCandidate({
    id: `provider:${provider.provider}`,
    label: `${name} provider ${provider.status.toLowerCase()}`,
    detail: provider.recommendedAction ?? provider.note,
    // With a provider id the item opens that provider's retained verification history (failed and
    // passed probes over time); without one it falls back to the provider trust list.
    route: provider.providerId ? providerHistoryHref(provider.providerId) : WORKSTATION_ROUTE_CATALOG.dataProviders,
    workspaceLabel: "Data",
    actionLabel: provider.providerId ? "Open provider history" : "Open provider trust",
    tone: provider.status === "Degraded" || provider.status === "Blocked" ? "blocked" : "review",
    sourcePriority: 15,
    sourceIndex: index
  });
}

function buildOperatorFocusCandidateFromBackfill(
  backfill: DataBackfillRecord,
  index: number
): OperatorFocusCandidate | null {
  if (backfill.status !== "Review") {
    return null;
  }

  return buildOperatorFocusCandidate({
    id: `backfill:${backfill.jobId}`,
    label: `${backfill.scope} backfill needs review`,
    detail: `${backfill.provider} backfill is ${backfill.progress}; updated ${backfill.updatedAt}.`,
    route: WORKSTATION_ROUTE_CATALOG.dataOperations,
    workspaceLabel: "Data",
    actionLabel: "Open backfills",
    tone: "review",
    sourcePriority: 16,
    sourceIndex: index
  });
}
