import { useState, type ReactNode } from "react";
import { DetailFields } from "@/components/meridian/detail-pane";
import { Button } from "@/components/ui/button";
import { useRequestLifecycle } from "@/hooks/use-request-lifecycle";
import { discoverBrokerAccess, reviewBrokerageAccount, type BrokerageDiscovery } from "@/lib/api/brokerage-review.api";
import { brokerageAmount } from "@/lib/brokerage-household-totals";
import { formatTimestamp, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { BrokerAccountReport } from "@/components/meridian/broker-account-report";
import type { BrokerageHouseholdAccount } from "@/types";

function Review<T>({ action, summary, load, children }: {
  action: string;
  summary: string;
  load: (signal: AbortSignal) => Promise<T>;
  children: (result: T) => ReactNode;
}) {
  const request = useRequestLifecycle({ operation: action });
  const [result, setResult] = useState<T | null>(null);
  async function run() {
    const token = request.start({ busyMode: "drop" });
    if (!token) return;
    setResult(null);
    try {
      const value = await load(token.signal);
      if (token.safeSetState(setResult, value)) request.succeed(token);
    } catch (error) {
      if (token.isCurrent()) request.fail(token, error);
    }
  }
  return (
    <section className="space-y-3 text-sm" aria-label={action}>
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" size="sm" variant="outline" onClick={() => void run()} disabled={request.status.inFlight}>
          {action}
        </Button>
        <p className="text-muted-foreground">{summary}</p>
      </div>
      {request.status.inFlight ? <p role="status">Checking…</p> : null}
      {request.status.error ? <p role="alert" className="text-warning">{request.status.error}</p> : null}
      {result ? children(result) : null}
    </section>
  );
}

const outcomes: Record<BrokerageDiscovery["providers"][number]["status"], string> = {
  Success: "All visible links matched",
  Partial: "Some links did not match. Check account mappings.",
  NoVisibleAccounts: "No matching accounts visible. Check access and account mappings.",
  Unavailable: "Broker unavailable. Check the connection and retry.",
  InvalidResponse: "Account list could not be verified. Check provider diagnostics.",
  NotRegistered: "No account discovery adapter registered."
};

export function BrokerDiscovery() {
  return (
    <Review action="Check broker access" summary="Request account lists from linked brokers across all authorized funds." load={discoverBrokerAccess}>
      {result => (
        <div className="space-y-2">
          <p role="status" className={result.isComplete ? "text-muted-foreground" : "text-warning"}>
            {!result.isComplete ? "Account discovery incomplete." : result.providers.length ? "Account discovery complete." : "No brokerage links visible."}
            {result.unverifiedLinks > 0 ? ` Unable to verify ${pluralizeCount(result.unverifiedLinks, "link")}.` : ""}
          </p>
          {result.providers.map(provider => (
            <DetailFields key={provider.providerId} label={provider.providerId} columns="auto" fields={[
              { label: provider.providerId, value: outcomes[provider.status] ?? "Unknown result" },
              { label: "Matched accounts", value: ["Success", "Partial", "NoVisibleAccounts"].includes(provider.status)
                ? String(provider.accountCount) : VALUE_STATE_LABELS.unavailable },
              { label: "Portfolio adapter", value: provider.portfolioSupported ? "Registered" : "Not registered" },
              { label: "Activity adapter", value: provider.activitySupported ? "Registered" : "Not registered" }
            ]} />
          ))}
          <p className="text-muted-foreground">Registration describes software support only. Account permissions and approval for financial actions are separate.</p>
        </div>
      )}
    </Review>
  );
}

function receipt(received?: boolean | null, complete?: boolean | null) {
  if (received == null) return "Receipt unknown";
  if (!received) return "Not received";
  return complete == null ? "Received, completeness unknown" : complete ? "Received, complete" : "Received, incomplete";
}

export function BrokerageAccountReview({ account }: { account: BrokerageHouseholdAccount }) {
  // Remount on every change of account or sync attempt, immediately hiding the previous evidence.
  return (
    <Review key={JSON.stringify([account.fundAccountId, account.providerId, account.externalAccountId, account.linkId, account.syncedAt])}
      action="Review sync and cash flow" summary={`Retained evidence for ${account.displayName} · ${account.providerId}`}
      load={signal => reviewBrokerageAccount(account, signal)}>
      {({ status, report, carried, problems, cash, performance }) => (
        <div className="space-y-3">
          <p role="status">{status ? `${status.health}${status.isStale && status.health !== "Stale" ? " · Stale" : ""} · ${status.environment ?? "Environment unknown"} · ${formatTimestamp(account.syncedAt)}` : "Sync status unavailable."}</p>
          {problems.map(problem => <p key={problem} className="text-warning">{problem}</p>)}
          {status ? <DetailFields columns="auto" label="Latest sync attempt" fields={[
            { label: "Portfolio", value: receipt(status.portfolioReceived, status.portfolioComplete) },
            { label: "Activity", value: receipt(status.activityReceived, status.activityComplete) },
            { label: "Last successful sync", value: status.lastSuccessfulSyncAt ? formatTimestamp(status.lastSuccessfulSyncAt) : VALUE_STATE_LABELS.unavailable }
          ]} /> : null}
          {status?.warnings.map(warning => <p key={warning} className="text-warning">{warning}</p>)}
          {carried && report ? <p className="text-warning">Earlier broker report retained from {formatTimestamp(report.syncedAt)}. Current balances and permissions are unconfirmed.</p> : null}
          {report ? <BrokerAccountReport state={report} /> : <p>No matching broker report available for this attempt.</p>}
          {cash ? (
            <div className="space-y-2">
              <h4 className="font-medium">Observed cash flow by currency</h4>
              <p className="text-muted-foreground">All retained activity for this link. Outflows show amounts paid. The three signed components explain net flow.</p>
              {cash.warnings.map(warning => <p key={warning} className="text-warning">{warning}</p>)}
              {!cash.currencyTotals?.length ? <p>No currency totals available.</p> : null}
              {cash.currencyTotals?.map(row => (
                <DetailFields key={row.currency} label={`Cash flow in ${row.currency}`} columns="auto" fields={[
                  { label: row.currency, value: pluralizeCount(row.transactionCount, "transaction") },
                  { label: "Inflows", value: brokerageAmount(row.totalInflows, row.currency) },
                  { label: "Outflows", value: brokerageAmount(row.totalOutflows, row.currency) },
                  { label: "Net cash flow", value: brokerageAmount(row.netCashFlow, row.currency) },
                  { label: "External capital", value: brokerageAmount(row.externalCapital, row.currency) },
                  { label: "Other activity", value: brokerageAmount(row.otherActivity, row.currency) },
                  { label: "Unclassified", value: brokerageAmount(row.unclassified, row.currency) }
                ]} />
              ))}
            </div>
          ) : null}
          {performance ? (
            <div className="space-y-2">
              <h4 className="font-medium">Cash-adjusted performance</h4>
              {performance.warnings.map(warning => <p key={warning} className="text-warning">{warning}</p>)}
              {performance.hasSufficientHistory && performance.currency && performance.points.length >= 2 ? (
                <>
                  <p className="text-muted-foreground">Change in equity less all net cash flow from {performance.points[0].date} through {performance.points.at(-1)?.date}.</p>
                  <DetailFields columns="auto" label="Performance over retained balances" fields={[
                    { label: "Opening equity", value: brokerageAmount(performance.beginningEquityExact, performance.currency) },
                    { label: "Closing equity", value: brokerageAmount(performance.endingEquityExact, performance.currency) },
                    { label: "Period net cash flow", value: brokerageAmount(performance.netCashFlowExact, performance.currency) },
                    { label: "Cash-adjusted change", value: brokerageAmount(performance.cashAdjustedReturnExact, performance.currency) }
                  ]} />
                </>
              ) : <p>Performance withheld.</p>}
            </div>
          ) : null}
        </div>
      )}
    </Review>
  );
}
