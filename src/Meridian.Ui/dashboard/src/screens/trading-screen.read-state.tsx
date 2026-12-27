import { RotateCcw } from "lucide-react";
import { Card, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { accountForRead, FundAccountScopeError, matchesReadAccount } from "@/lib/fund-account-scope";
import { isIsoDate } from "@/lib/reporting-periods";
import { buildTradingLoadingState, type TradingLoadingState } from "./trading-screen.view-model";

import type { WorkspaceReadStatus } from "@/hooks/use-workstation-data";

/** Account data and command controls have to agree with both the request and its response. */
export function matchesTradingAccount(
  requested?: string | null,
  loaded?: string | null,
  echoed?: string | null
): boolean {
  try {
    const account = accountForRead(requested);
    return [loaded, echoed].every((id) => id === undefined || matchesReadAccount(id, account));
  } catch (error) {
    if (error instanceof FundAccountScopeError) return false;
    throw error;
  }
}

/** "live", "2s ago" and connection state are not observation times. */
export function tradingObservation(value?: string | null): string | null {
  return value && /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$/.test(value)
    && isIsoDate(value.slice(0, 10)) && Number.isFinite(Date.parse(value)) ? value : null;
}

export function TradingReadPanel({ pathname, status }: { pathname: string; status: WorkspaceReadStatus }) {
  if (status === "loading") return <TradingLoadingPanel state={buildTradingLoadingState(pathname)} />;
  const denied = status === "denied";
  const title = denied ? "Access unavailable" : pathname.includes("/positions") ? "Positions unavailable" : "Trading unavailable";
  return (
    <Card role="status" aria-label={title} className="panel-surface">
      <CardHeader>
        <CardTitle>{title}</CardTitle>
        <CardDescription>
          {denied ? "Select an authorized account to view trading records."
            : "Positions and orders could not be verified. Refresh Trading before taking action."}
        </CardDescription>
      </CardHeader>
    </Card>
  );
}

function TradingLoadingPanel({ state }: { state: TradingLoadingState }) {
  return (
    <Card
      role={state.role}
      aria-busy={state.ariaBusy}
      aria-live={state.ariaLive}
      aria-label={state.regionLabel}
      aria-labelledby={state.titleId}
      aria-describedby={state.detailId}
      className="panel-surface border-[var(--state-pending-bd)] bg-[var(--state-pending-bg)]"
    >
      <CardHeader className="space-y-4">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div className="flex flex-wrap items-center gap-2">
            <span
              className="inline-flex h-2.5 w-2.5 animate-pulse rounded-full bg-[var(--state-pending-fg)]"
              aria-hidden="true"
            />
            <span className="state-matrix-badge state-pending">{state.statusLabel}</span>
            <span className="toolbar-chip" aria-label={`Route ${state.routeLabel}`}>
              <span className="text-muted-foreground">Route</span>
              <b>{state.routeLabel}</b>
            </span>
          </div>
          <RotateCcw className="h-4 w-4 animate-spin text-[var(--state-pending-fg)]" aria-hidden="true" />
        </div>
        <div>
          <CardTitle id={state.titleId}>{state.title}</CardTitle>
          <CardDescription id={state.detailId} className="mt-2 max-w-3xl leading-6">
            {state.detail}
          </CardDescription>
        </div>
        <div className="flex flex-wrap gap-2" aria-label="Trading loading dependencies">
          {state.chips.map((chip) => (
            <span key={chip.label} className="toolbar-chip">
              <span className="text-muted-foreground">{chip.label}</span>
              <span className="font-mono text-[var(--state-pending-fg)]">{chip.value}</span>
            </span>
          ))}
        </div>
      </CardHeader>
    </Card>
  );
}
