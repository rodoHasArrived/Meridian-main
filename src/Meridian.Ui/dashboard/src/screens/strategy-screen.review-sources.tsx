import { useEffect, useRef } from "react";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import {
  routeWithParam,
  workstationRunAttributionEndpoint,
  workstationRunContinuityEndpoint,
  workstationRunFillsEndpoint,
  workstationRunReviewPacketEndpoint
} from "@/lib/workstation-endpoints";
import type { StrategyRunRecord, StrategyRunReviewPacket } from "@/types";

export function useRunReviewNavigation(
  search: string,
  showRuns: boolean,
  runs: readonly StrategyRunRecord[],
  openRunDetailById: (runId: string, evidenceAccountId?: string) => void
) {
  const reviewQuery = new URLSearchParams(search);
  const requestedRunId = reviewQuery.get("runId")?.trim() ?? "";
  const recoveryAccount = normalizeFundAccountGuid(reviewQuery.get("brokerageEvidenceAccountId"));
  const requestedEvidenceAccount = reviewQuery.get("recordScope") === "1" && reviewQuery.get("fundAccountId") === recoveryAccount
    ? recoveryAccount : undefined;
  const openedDeepLink = useRef<{ runId: string; accountId?: string } | null>(null);

  useEffect(() => {
    if (!showRuns || !requestedRunId) {
      openedDeepLink.current = null;
      return;
    }

    if ((openedDeepLink.current?.runId === requestedRunId && openedDeepLink.current.accountId === requestedEvidenceAccount) ||
        !runs.some((run) => run.id === requestedRunId)) {
      return;
    }

    openedDeepLink.current = { runId: requestedRunId, accountId: requestedEvidenceAccount };
    openRunDetailById(requestedRunId, requestedEvidenceAccount);
  }, [requestedRunId, requestedEvidenceAccount, showRuns, openRunDetailById, runs]);
}

export function RunReviewSourceList({ packet }: { packet: StrategyRunReviewPacket }) {
  const accountId = packet.run.summary.fundAccountId;
  const sameAccount = !packet.brokerageSync || packet.brokerageSync.fundAccountId === accountId;
  const sources: Record<string, { label: string; route: string | null }> = {
    run: { label: "Run detail", route: workstationRunReviewPacketEndpoint(packet.runId) },
    continuity: { label: "Run continuity", route: workstationRunContinuityEndpoint(packet.runId) },
    fills: { label: "Fills", route: workstationRunFillsEndpoint(packet.runId) },
    attribution: { label: "Attribution", route: workstationRunAttributionEndpoint(packet.runId) },
    brokerageSync: {
      label: "Account brokerage sync",
      route: accountId && sameAccount ? routeWithParam(UI_API_ROUTES.FundAccountBrokerageSyncStatus, "accountId", accountId) : null
    }
  };
  const states: Record<string, string> = {
    observed: "Observed",
    "observed-empty": "Observed, no records",
    unavailable: VALUE_STATE_LABELS.unavailable
  };

  return (
    <section aria-label="Review packet sources" className="mt-4 rounded-md border border-border/70 px-4 py-3">
      <h3 className="text-sm font-semibold">Review packet sources</h3>
      {packet.evidenceSources?.length ? (
        <dl className="mt-2 space-y-1 text-sm">
          {packet.evidenceSources.map(({ source, state, targetRoute }) => {
            const known = Object.hasOwn(sources, source) ? sources[source] : undefined;
            const label = known?.label ?? source;
            const stateLabel = source === "brokerageSync" && !sameAccount
              ? VALUE_STATE_LABELS.unavailable
              : Object.hasOwn(states, state) ? states[state] : "Unknown source state";
            return (
              <div key={source} className="flex items-baseline justify-between gap-3">
                <dt>{targetRoute && known?.route === targetRoute
                  ? <a href={targetRoute} target="_blank" rel="noopener noreferrer" className="underline" aria-label={`Inspect ${label} source`}>{label}</a>
                  : label}</dt>
                <dd>{stateLabel}</dd>
              </div>
            );
          })}
        </dl>
      ) : <p className="mt-2 text-sm text-muted-foreground">This packet has no recorded source states.</p>}
    </section>
  );
}
