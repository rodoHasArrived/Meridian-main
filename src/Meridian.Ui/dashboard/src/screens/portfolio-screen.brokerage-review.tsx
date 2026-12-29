import { useState, type ReactNode } from "react";
import { DetailFields } from "@/components/meridian/detail-pane";
import { Button } from "@/components/ui/button";
import { DatePicker } from "@/components/ui/date-picker";
import { useRequestLifecycle } from "@/hooks/use-request-lifecycle";
import { discoverBrokerAccess, explainBrokerageValueChange, reviewBrokerageAccount, reviewBrokerageContracts, type BrokerageDiscovery } from "@/lib/api/brokerage-review.api";
import { brokerageAmount } from "@/lib/brokerage-household-totals";
import { formatTimestamp, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { BrokerAccountReport } from "@/components/meridian/broker-account-report";
import { ObservedBalance } from "./observed-balance";
import { BrokerageReturnFigures } from "./portfolio-screen.return-figures";
import { BrokerageValueBridgeResult } from "./portfolio-screen.value-bridge";
import type { BrokerageActivityCoverage, BrokerageActivityInterval, BrokerageHouseholdAccount } from "@/types";

function Review<T>({ action, summary, load, children, disabled }: {
  action: string;
  summary: string;
  disabled?: boolean;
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
        <Button type="button" size="sm" variant="outline" onClick={() => void run()} disabled={disabled || request.status.inFlight}>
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

function providerLabel(provider: BrokerageDiscovery["providers"][number]) {
  return provider.connectionId ? `${provider.providerId} · ${provider.connectionId}` : provider.providerId;
}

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
            <DetailFields key={`${provider.providerId}:${provider.connectionId ?? ""}`} label={providerLabel(provider)} columns="auto" fields={[
              { label: providerLabel(provider), value: outcomes[provider.status] ?? "Unknown result" },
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

const coverageLabels: Record<BrokerageActivityCoverage["status"], string> = {
  Covered: "Covered",
  Gaps: "Gaps in activity reads",
  Unverified: "Coverage unverified",
  Incomplete: "Activity read incomplete",
  Unsupported: "Cash activity unsupported",
  NoWindow: "No bounded window"
};

// A .NET timestamp can carry seven fractional digits. Passing through Date would round the bounds.
function boundary(value: string | null) {
  return value ? value.replace("T", " ").replace(/(Z|\+00:00)$/, " UTC") : "Open";
}

function intervalFields(intervals: BrokerageActivityInterval[] = [], label: string) {
  return intervals.map((interval, index) => ({
    label: intervals.length === 1 ? label : `${label} ${index + 1}`,
    value: `${boundary(interval.fromInclusive)} to ${boundary(interval.untilExclusive)}`
  }));
}

// Never infer coverage from transaction dates or a successful last fetch.
function coverageStatus(coverage?: BrokerageActivityCoverage | null) {
  if (coverage?.status === "Covered" && (!coverage.fromInclusive || !coverage.untilExclusive
    || !coverage.coveredIntervals?.length || coverage.missingIntervals?.length !== 0)) return "Unverified";
  return coverage?.status ?? "Unverified";
}

function ActivityCoverage({ coverage, label }: { coverage?: BrokerageActivityCoverage | null; label: string }) {
  const status = coverageStatus(coverage);
  return (
    <DetailFields label={label} fields={[
      { label, value: coverageLabels[status] ?? coverageLabels.Unverified, tone: status === "Covered" ? "default" : "warning" },
      ...coverage && status !== "Covered" && (coverage.fromInclusive || coverage.untilExclusive) ? [{
        label: "Window", value: `${boundary(coverage.fromInclusive)} to ${boundary(coverage.untilExclusive)}`
      }] : [],
      ...intervalFields(coverage?.coveredIntervals, "Covered interval"),
      ...intervalFields(coverage?.missingIntervals, "Missing interval")
    ]} />
  );
}

export function BrokerageAccountReview({ account }: { account: BrokerageHouseholdAccount }) {
  if (account.comparisonAsOf) {
    return (
      <div className="space-y-3">
        <p className="text-sm text-muted-foreground">
          Comparison as of <time dateTime={account.comparisonAsOf}>{formatTimestamp(account.comparisonAsOf)}</time>. This connection
          supplies balances and positions only. Cash flow and performance history are unavailable.
        </p>
        <ObservedBalance key={JSON.stringify([account.fundAccountId, account.linkId, account.syncedAt, account.comparisonAsOf])} accountId={account.fundAccountId} />
      </div>
    );
  }
  const scope = [account.fundAccountId, account.providerId, account.externalAccountId, account.environment, account.linkId, account.syncedAt];
  return <AccountReviewPeriod key={JSON.stringify(scope)} account={account} />;
}

function AccountReviewPeriod({ account }: { account: BrokerageHouseholdAccount }) {
  const [from, setFrom] = useState<string | null>(null);
  const [to, setTo] = useState<string | null>(null);
  const reversed = !!from && !!to && from > to;
  return (
    <>
      <Review action="Check contract multipliers" summary="Compare reported market values with option and futures terms."
        load={signal => reviewBrokerageContracts(account, signal)}>
        {review => (
          <div className="space-y-2">
            <p role="status">
              {formatTimestamp(review.retrievedAt)} · {review.positionsScanned} positions scanned · {review.contractsCompared} contracts compared · {review.contractsSkipped} skipped
            </p>
            {review.differences.length ? (
              <p className="text-warning">Check whether the broker reports full notional or variation margin before acting. Terms are unchanged.</p>
            ) : <p>{review.contractsCompared ? "No differences in the contracts compared." : "No contracts had enough comparable evidence."}</p>}
            {review.differences.map((row, index) => (
              <DetailFields key={row.securityId + index} columns="auto" label={row.symbol + " · " + row.assetClass + " · version " + row.securityVersion} fields={[
                { label: "Stored multiplier", value: row.storedMultiplier },
                { label: "Implied multiplier", value: row.impliedMultiplier },
                { label: "Contracts", value: row.quantity },
                { label: "Mark", value: row.marketPrice + " " + row.currency },
                { label: "Broker value", value: row.marketValue + " " + row.currency },
                { label: "Security ID", value: row.securityId }
              ]} />
            ))}
            <p className="text-muted-foreground">Implied multiplier equals broker value divided by quantity and mark. Comparison allows rounding of both the mark and the total to the currency’s minor unit. Missing terms, uncertain identities and unsupported marks are skipped.</p>
          </div>
        )}
      </Review>
      <fieldset className="space-y-2">
        <legend className="text-sm font-medium">Cash flow and performance dates (UTC, inclusive)</legend>
        <div className="flex flex-wrap items-end gap-3">
          <DatePicker className="max-w-48" label="From" placeholder="Earliest retained" value={from} onChange={setFrom} />
          <DatePicker className="max-w-48" label="Through" placeholder="Latest retained" value={to} onChange={setTo} />
          <Button type="button" size="sm" variant="outline" disabled={!from && !to}
            onClick={() => { setFrom(null); setTo(null); }}>Clear dates</Button>
        </div>
        {reversed ? <p role="alert" className="text-sm text-warning">Choose an end date on or after the start date.</p> : null}
      </fieldset>
      <Review key={JSON.stringify([from, to])} disabled={reversed}
        action="Review sync and cash flow" summary={`Retained evidence for ${account.displayName} · ${account.providerId}`}
        load={signal => reviewBrokerageAccount(account, signal, { from, to })}>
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
          {cash || performance ? (
            <p className="text-muted-foreground">Activity read coverage as of the sync. Intervals include the start and exclude the end.
              Late postings are possible. Coverage does not establish settlement or independent reconciliation.</p>
          ) : null}
          {cash ? (
            <div className="space-y-2">
              <h4 className="font-medium">Observed cash flow by currency</h4>
              <ActivityCoverage label="Cash flow coverage" coverage={cash.coverage} />
              <p className="text-muted-foreground">Retained observations in the selected period. Outflows show amounts paid. The three signed components explain net flow.</p>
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
              <h4 className="font-medium">Provisional cash-adjusted change</h4>
              <ActivityCoverage label="Performance coverage" coverage={performance.coverage} />
              {performance.warnings.map(warning => <p key={warning} className="text-warning">{warning}</p>)}
              {coverageStatus(performance.coverage) === "Covered" && performance.hasSufficientHistory && performance.currency && performance.points.length >= 2 ? (
                <>
                  <p className="text-muted-foreground">Change in equity less all observed net cash flow from {performance.points[0].date} through {performance.points.at(-1)?.date}.
                    This includes unclassified cash and holdings transferred in or out, and can differ from investment return.</p>
                  <DetailFields columns="auto" label="Performance over retained balances" fields={[
                    { label: "Opening equity", value: brokerageAmount(performance.beginningEquityExact, performance.currency) },
                    { label: "Closing equity", value: brokerageAmount(performance.endingEquityExact, performance.currency) },
                    { label: "Period net cash flow", value: brokerageAmount(performance.netCashFlowExact, performance.currency) },
                    { label: "Cash-adjusted change", value: brokerageAmount(performance.cashAdjustedReturnExact, performance.currency) }
                  ]} />
                </>
              ) : <p>Performance withheld.</p>}
              <BrokerageReturnFigures figures={coverageStatus(performance.coverage) === "Covered" ? performance.returnFigures ?? [] : []} />
            </div>
          ) : null}
        </div>
      )}
      </Review>
      <Review key={JSON.stringify(["bridge", from, to])} disabled={reversed}
        action="Explain the change in value" summary="Shows what moved this account's value between two recorded balances."
        load={signal => explainBrokerageValueChange(account, signal, { from, to })}>
        {bridge => <BrokerageValueBridgeResult bridge={bridge} onUseOpeningDate={setFrom} onUseClosingDate={setTo} />}
      </Review>
    </>
  );
}
