import { useState } from "react";
import { Link } from "react-router-dom";
import { workstationRouteWithQuery } from "@/lib/workspace";
import { DetailFields } from "@/components/meridian/detail-pane";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { useRequestLifecycle } from "@/hooks/use-request-lifecycle";
import { isApiError } from "@/lib/api-errors";
import { isDefiniteRefusal, runBrokerageSync } from "@/lib/api/brokerage-link.api";
import { formatCount, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import type { WorkstationBrokerageSyncStatus } from "@/types";

/** Only recognized values are called paper or live. Anything else is shown as the host wrote it. */
export function brokerEnvironment(value: string | null | undefined): { kind: "live" | "paper" | "other" | "unknown"; label: string } {
  const name = value?.trim().toLowerCase();
  if (!name) return { kind: "unknown", label: "Environment unknown" };
  if (name === "live" || name === "production") return { kind: "live", label: "LIVE" };
  return name === "paper" || name === "sandbox" ? { kind: "paper", label: name.toUpperCase() } : { kind: "other", label: value!.trim() };
}

export function BrokerEnvironmentBadge({ environment }: { environment: string | null | undefined }) {
  const { kind, label } = brokerEnvironment(environment);
  return <Badge dot variant={kind === "live" ? "live" : kind === "paper" ? "paper" : "warning"}>{label}</Badge>;
}

function received(value: boolean | null | undefined, complete: boolean | null | undefined) {
  if (value == null) return "Unknown";
  if (!value) return "Not received";
  return complete == null ? "Received, completeness unknown" : complete ? "Received, complete" : "Received, incomplete";
}

/** A count belongs to this attempt only when its read arrived. Otherwise it is unknown or older. */
function receivedCount(count: number, wasReceived: boolean | null | undefined, complete: boolean | null | undefined) {
  if (wasReceived == null) return "Unknown";
  if (!wasReceived) return count > 0 ? `Not received. ${formatCount(count)} kept from an earlier sync` : "Not received";
  return complete === false ? `${formatCount(count)}, list incomplete` : formatCount(count);
}

function cashTransactions(status: WorkstationBrokerageSyncStatus) {
  if (status.cashTransactionsSupported === false) return "Not supplied by this broker's activity feed";
  if (status.activityReceived && status.cashTransactionCount === 0 && status.cashTransactionsSupported == null) {
    return "None received. The host does not say whether this feed supplies them";
  }
  return receivedCount(status.cashTransactionCount, status.activityReceived, status.activityComplete);
}

function verdict(status: WorkstationBrokerageSyncStatus) {
  if (status.comparisonAsOf && status.portfolioReceived && status.health !== "Failed") {
    return { tone: "warning" as const, title: status.isStale ? "Stale portfolio comparison" : "Read-only portfolio comparison" };
  }
  const complete = status.portfolioReceived === true && status.portfolioComplete === true
    && status.activityReceived === true && status.activityComplete === true;
  switch (status.health) {
    case "Healthy":
      return complete && status.warnings.length === 0 && !status.isStale
        ? { tone: "success" as const, title: "Sync healthy" }
        : { tone: "warning" as const, title: "Sync finished with items to review" };
    case "Stale":
      return { tone: "warning" as const, title: "Sync result is stale" };
    case "Degraded":
      return { tone: "warning" as const, title: "Sync degraded: part of the data is missing" };
    case "Unlinked":
      return { tone: "danger" as const, title: "Not synced: no broker account is linked" };
    default:
      return { tone: "danger" as const, title: "Sync failed" };
  }
}

/** Each fact on its own line: a sign-in, an account and its data can succeed or fail separately. */
export function BrokerageSyncOutcome({ status, listedAt }: {
  status: WorkstationBrokerageSyncStatus;
  /** When the broker listed this account in the current session, if it did. */
  listedAt?: string;
}) {
  const { tone, title } = verdict(status);
  const answered = status.portfolioReceived === true || status.activityReceived === true;
  const listed = listedAt ? `when accounts were listed, ${formatTimestamp(listedAt)}` : null;
  return (
    <div className="space-y-3" role="group" aria-label="Sync result">
      <StatusBanner tone={tone} role={tone === "danger" ? "alert" : "status"} title={title}
        detail={status.lastError ?? (tone === "success" ? "The broker returned the portfolio and activity." : "Read each line below before using the data.")} />
      <DetailFields columns="auto" label="What this sync established" fields={[
        { label: "Environment", value: brokerEnvironment(status.environment).label },
        { label: "Broker sign-in", value: answered ? "Accepted for this sync" : listed ? `Accepted ${listed}. Not confirmed by this sync` : "Not confirmed by this sync" },
        { label: "Account access", value: status.portfolioReceived ? "Broker returned this account's portfolio"
          : status.activityReceived ? "Broker returned this account's activity only"
            : listed ? `Listed ${listed}. Not confirmed by this sync` : "Not confirmed by this sync" },
        { label: "Portfolio", value: received(status.portfolioReceived, status.portfolioComplete) },
        { label: "Activity", value: status.comparisonAsOf ? "Unavailable for comparison accounts" : received(status.activityReceived, status.activityComplete) },
        { label: "Positions", value: receivedCount(status.positionCount, status.portfolioReceived, status.portfolioComplete) },
        { label: "Cash transactions", value: cashTransactions(status) },
        { label: "Sync attempted", value: status.lastAttemptedSyncAt ? formatTimestamp(status.lastAttemptedSyncAt) : VALUE_STATE_LABELS.unavailable },
        { label: "Last successful sync", value: status.lastSuccessfulSyncAt ? formatTimestamp(status.lastSuccessfulSyncAt) : "None recorded" }
      ]} />
      {status.comparisonAsOf && status.providerId ? <div className="flex flex-wrap gap-3 text-xs">
        <span>Comparison as of <time dateTime={status.comparisonAsOf}>{formatTimestamp(status.comparisonAsOf)}</time></span>
        <Link className="underline underline-offset-4" to={workstationRouteWithQuery("portfolioBrokerageSync",
          { fundAccountId: status.fundAccountId, positionProvider: status.providerId })}>Review comparison positions</Link>
      </div> : null}
      {status.warnings.length > 0 ? (
        <ul aria-label="Sync warnings" className="list-disc space-y-1 pl-5 text-warning">
          {status.warnings.map(warning => <li key={warning}>{warning}</li>)}
        </ul>
      ) : null}
    </div>
  );
}

export function describeSyncFailure(error: unknown): string {
  if (isApiError(error) && error.status === 403) {
    return "You may not sync this account. It needs ViewTrades, ExecuteTrades or ManageOrders on the account, and AdminMaintenance or ManageDirectLending.";
  }
  if (isApiError(error) && error.status === 501) return "This host has no brokerage sync service.";
  return isDefiniteRefusal(error) ? "The host refused the sync. Nothing was read."
    : "The sync outcome is not known. It may still finish on the host. Refresh the portfolio before syncing again.";
}

/** Runs one sync of the link the host already holds. It never changes the link. */
export function BrokerageSyncNow({ fundAccountId, accountLabel, environment, onSynced }: {
  fundAccountId: string;
  accountLabel: string;
  environment: string | null | undefined;
  onSynced?: () => void | Promise<unknown>;
}) {
  const request = useRequestLifecycle({ operation: "Sync now" });
  const [status, setStatus] = useState<WorkstationBrokerageSyncStatus | null>(null);
  const [failure, setFailure] = useState<string | null>(null);

  async function run() {
    const token = request.start({ busyMode: "drop" });
    if (!token) return;
    setStatus(null);
    setFailure(null);
    try {
      const result = await runBrokerageSync(fundAccountId);
      token.safeSetState(setStatus, result);
      request.succeed(token);
      void onSynced?.();
    } catch (error) {
      token.safeSetState(setFailure, describeSyncFailure(error));
      request.fail(token, error);
    }
  }

  return (
    <section className="space-y-3 text-sm" aria-label={`Sync ${accountLabel}`}>
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" size="sm" onClick={() => void run()} disabled={request.status.inFlight}
          aria-label={`Sync now: ${accountLabel}`}>
          {request.status.inFlight ? "Syncing…" : "Sync now"}
        </Button>
        <BrokerEnvironmentBadge environment={environment} />
        <p className="text-muted-foreground">Reads {accountLabel} from the broker. Places no orders and moves no money.</p>
      </div>
      {request.status.inFlight ? <p role="status">Reading the broker account. This can take a minute.</p> : null}
      {failure ? <StatusBanner tone="danger" role="alert" title="Sync did not complete" detail={failure} /> : null}
      {status ? <BrokerageSyncOutcome status={status} /> : null}
    </section>
  );
}
