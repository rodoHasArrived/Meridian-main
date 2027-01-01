import { Link } from "react-router-dom";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { AlertTriangle, ArrowRight, RotateCcw } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { StatusBanner } from "@/components/ui/status-banner";
import { EmptyState } from "@/components/data/empty-state";
import { useFundAccountScopeSelection, useOpenScopePicker } from "@/lib/operating-scope/scope-picker-context";
import { InlineFundAccountPicker } from "@/components/meridian/inline-fund-account-picker";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import type { DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { formatCurrency, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import type { TradingBrokerageOrderAwaitingEvidence, TradingBrokerageRecoveryRun, TradingExecutionReconciliationBreak, TradingOperatorReadiness } from "@/types";
import { formatNumber } from "@/lib/format";
import { BrokerNotes } from "./trading-screen.broker-notes";

type RecoveryBreak = TradingExecutionReconciliationBreak & { rowId: string };

const discrepancyColumns: DenseDataTableColumn<RecoveryBreak>[] = [
  { id: "symbol", label: "Symbol / discrepancy", render: (row) => <><span className="font-mono font-semibold">{row.symbol ?? "Account"}</span><p className="mt-1 text-xs text-muted-foreground whitespace-normal">{row.description}</p></> },
  { id: "order", label: "Order identity", render: (row) => <dl className="font-mono text-xs"><dt className="text-muted-foreground">Local</dt><dd>{row.localOrderId ?? VALUE_STATE_LABELS.unavailable}</dd><dt className="mt-1 text-muted-foreground">Broker</dt><dd>{row.brokerOrderId ?? VALUE_STATE_LABELS.unavailable}</dd><dt className="mt-1 text-muted-foreground">Client</dt><dd>{row.clientOrderId ?? VALUE_STATE_LABELS.unavailable}</dd></dl> },
  { id: "local", label: "Retained local state", render: (row) => <span className="font-mono whitespace-normal">{row.localValue ?? VALUE_STATE_LABELS.unavailable}</span> },
  { id: "broker", label: "Broker state", render: (row) => <span className="font-mono whitespace-normal">{row.brokerValue ?? VALUE_STATE_LABELS.unavailable}</span> }
];

const runColumns: DenseDataTableColumn<TradingBrokerageRecoveryRun>[] = [
  { id: "run", label: "Strategy run", render: (row) => <span className="font-mono">{row.runId}</span> },
  { id: "strategy", label: "Strategy", render: (row) => row.strategyId },
  { id: "status", label: "Status", render: (row) => row.status },
  { id: "impact", label: "Recovery impact", render: (row) => <span className="whitespace-normal">{row.detail}</span> }
];

const UNCERTAINTY_LABELS: Record<string, string> = {
  SubmissionOutcome: "Submission not confirmed",
  CancelOutcome: "Cancel not confirmed",
  AmendmentOutcome: "Replace not confirmed",
  WorkingOrderUnverified: "Not verified since retained",
  TerminalOutcomeUnverified: "Finished here, not confirmed"
};

const quantity = (value: number) => formatNumber(value, { maximumFractionDigits: 6 });

const awaitingColumns: DenseDataTableColumn<TradingBrokerageOrderAwaitingEvidence>[] = [
  { id: "order", label: "Order", render: (row) => <><span className="font-mono font-semibold">{row.symbol}</span> <span>{row.side}</span><dl className="mt-1 font-mono text-xs"><dt className="text-muted-foreground">Local</dt><dd>{row.orderId}</dd><dt className="mt-1 text-muted-foreground">Broker</dt><dd>{row.brokerOrderId ?? "No acknowledgement retained"}</dd></dl></> },
  { id: "open", label: "Open question", render: (row) => <><span className="font-semibold">{UNCERTAINTY_LABELS[row.uncertainty] ?? row.uncertainty}</span><p className="mt-1 text-xs text-muted-foreground whitespace-normal">{row.detail}</p></> },
  { id: "quantity", label: "Unconfirmed / order", align: "right", render: (row) => <span className="font-mono">{quantity(row.unconfirmedQuantity)} / {quantity(row.quantity)}</span> },
  { id: "filled", label: "Fill booked here", align: "right", render: (row) => <span className="font-mono">{quantity(row.filledQuantity)}</span> },
  { id: "status", label: "Last processed status", render: (row) => <>{row.lastKnownStatus}<p className="mt-1 font-mono text-xs text-muted-foreground">{timestamp(row.lastUpdatedAt ?? row.createdAt)}</p></> },
  { id: "run", label: "Strategy / run", render: (row) => <span className="font-mono text-xs whitespace-normal">{row.strategyId ?? "Manual"}{row.runId ? ` · ${row.runId}` : ""}</span> }
];

const ACCOUNT_SETUP_TITLE = "Choose a fund account";
const ACCOUNT_SETUP_DETAIL = "Recovery evidence is per account: its broker portfolio, retained orders and affected strategy runs load once a fund account is in scope. Live trading stays off until then.";
const ACCOUNT_SETUP_ROW_TITLE = "No fund account in scope";
const ACCOUNT_SETUP_ROW_DETAIL = "brokerage recovery is checked per account; live trading stays off until one is chosen.";
const FUND_ACCOUNT_GUID_MESSAGE = "Not a fund account id. Trading accepts a fund account GUID, for example 11111111-2222-3333-4444-555555555555.";

function timestamp(value: string | null | undefined) {
  if (!value || !Number.isFinite(Date.parse(value))) return VALUE_STATE_LABELS.unavailable;
  return formatTimestamp(value, { precision: "second" });
}

export function BrokerageRecoveryPanel({ showWarnings = false, readiness, fundAccountId, brokerageEnvironment, busy, error, onRecover, variant = "full", reviewHref }: {
  showWarnings?: boolean;
  readiness: TradingOperatorReadiness | null;
  fundAccountId?: string;
  /** Only an explicit paper gateway allows neutral setup copy without an account. */
  brokerageEnvironment?: string | null;
  busy: boolean;
  error: string | null;
  onRecover: () => Promise<void>;
  /**
   * `full` is the recovery workspace (Trading overview). `row` is for routes whose job is
   * something else: one blocked-state line that links to the full panel, and nothing at all
   * once evidence is reconciled (the data-confidence card already names the broker posture).
   */
  variant?: "full" | "row";
  /** Where the row's Review link opens the full panel. Required for the row variant. */
  reviewHref?: string;
}) {
  const openScopePicker = useOpenScopePicker();
  // Inside the shell the header scope bar carries the account step.
  const inShell = useFundAccountScopeSelection() !== null;
  const suppliedRecovery = readiness?.brokerageRecovery;
  const scopeMatches = Boolean(fundAccountId && suppliedRecovery?.fundAccountId?.toLowerCase() === fundAccountId.toLowerCase());
  const recovery = scopeMatches ? suppliedRecovery : null;
  const portfolio = recovery?.portfolio;
  const reconciliation = scopeMatches ? readiness?.executionReconciliation : null;
  const blocked = busy || Boolean(error) || !recovery || recovery.status !== "Ready"
    || !portfolio?.isComplete || !portfolio.isFresh || !portfolio.isConsistent
    || reconciliation?.status !== "Ready" || !reconciliation.brokerConnected || !reconciliation.brokerHealthy
    || reconciliation.breakCount !== 0 || reconciliation.breaks.length !== 0 || recovery.blockingReasons.length !== 0;
  const environment = brokerageEnvironment?.trim().toLowerCase() ?? "";
  const needsAccountSetup = !fundAccountId && !error && environment === "paper";
  const awaitingOrders = recovery?.ordersAwaitingBrokerEvidence ?? null;
  const discrepancies = (reconciliation?.breaks ?? []).map((item, index) => ({ ...item, rowId: `${item.kind}:${index}` }));
  const reasons = [...new Set([...(recovery?.blockingReasons ?? []), ...(portfolio?.warnings ?? [])])];
  const money = (value: number | null | undefined) => portfolio?.currency
    ? `${formatCurrency(value, { currency: portfolio.currency, fallback: VALUE_STATE_LABELS.unavailable })} (${portfolio.currency})`
    : "Unavailable — currency unverified";

  const blockedDetail = error ? `Synchronization unavailable: ${error}` : busy
    ? "Checking portfolio and broker orders. Trading remains blocked until reconciliation completes."
    : !fundAccountId ? "Select a fund account to load its brokerage recovery evidence."
      : !recovery ? "Current account recovery evidence is unavailable. Synchronize and reconcile before trading."
        : recovery.detail;

  const accountEmptyState = (
    <EmptyState
      icon="inbox"
      title={ACCOUNT_SETUP_TITLE}
      detail={ACCOUNT_SETUP_DETAIL}
      action={openScopePicker ? "Choose account" : undefined}
      onAction={openScopePicker ?? undefined}
      role={needsAccountSetup ? "status" : undefined}
      ariaLabel={needsAccountSetup ? "Brokerage recovery readiness" : undefined}
      compact
    />
  );

  if (variant === "row") {
    const warnings = showWarnings && (!suppliedRecovery || scopeMatches) ? [...new Set([
      ...reasons,
      ...(readiness?.warnings ?? []),
      ...(readiness?.liveOperationBlockers ?? []),
      ...(readiness?.controls?.circuitBreakerOpen ? [readiness.controls.circuitBreakerReason || "Circuit breaker open"] : []),
      ...discrepancies.map(row => `${row.symbol ?? "Account"} · ${row.description}`)
    ])] : [];
    const warningList = warnings.length ? (
      <ul aria-label="Execution warnings" className="list-disc pl-5 text-xs text-danger [overflow-wrap:anywhere]">
        {warnings.map(warning => <li key={warning}>{warning}</li>)}
      </ul>
    ) : null;
    if (!blocked) {
      return warningList;
    }
    const reviewLink = reviewHref ? (
      <Link
        to={reviewHref}
        className="inline-flex shrink-0 items-center gap-1 font-semibold text-primary underline-offset-2 hover:underline"
        aria-label="Review brokerage recovery"
      >
        Review
        <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
      </Link>
    ) : null;
    if (!fundAccountId) {
      // Choosing an account is actionable in every environment; live and unknown
      // environments retain their blocking status. In the shell the header scope bar carries the
      // account step; outside it, the row opens the scope picker or links to the full panel.
      return (
        <>
          <section
            role="region"
            aria-label="Brokerage recovery"
            aria-busy={busy}
            className={`flex min-w-0 items-center gap-3 rounded-[2px] border border-l-[3px] border-border bg-card px-3 py-2 text-xs${needsAccountSetup ? "" : " border-l-danger"}`}
          >
            {/* The account is chosen in the header scope bar (its inline account step), so this
                row only states why brokerage recovery has nothing to show yet. */}
            <p role="status" aria-label="Brokerage recovery readiness" aria-live="polite" className="min-w-0 flex-1 text-muted-foreground">
              {needsAccountSetup ? ACCOUNT_SETUP_ROW_TITLE : "Live trading blocked — recovery required"} · {needsAccountSetup ? ACCOUNT_SETUP_ROW_DETAIL : blockedDetail}
            </p>
            {inShell ? (
              <span className="shrink-0 text-muted-foreground">Choose the account in the scope bar above.</span>
            ) : openScopePicker ? (
              <Button size="sm" variant="outline" onClick={openScopePicker}>Choose account</Button>
            ) : reviewLink}
          </section>
          {warningList}
        </>
      );
    }
    return (
      <>
        <section
          role="region"
          aria-label="Brokerage recovery"
          aria-busy={busy}
          className="flex min-w-0 items-center gap-3 rounded-[2px] border border-l-[3px] border-border border-l-danger bg-card px-3 py-2 text-xs"
        >
          <AlertTriangle className="h-3.5 w-3.5 shrink-0 text-danger" aria-hidden="true" />
          {/* Same status text and live region as the full panel, so the blocked state is announced
              identically wherever it is shown. */}
          <p role="status" aria-label="Brokerage recovery readiness" aria-live="polite" className="min-w-0 flex-1">
            <span className="font-semibold text-danger">Live trading blocked — recovery required</span>
            <span className="text-muted-foreground"> · {blockedDetail}</span>
          </p>
          {reviewLink}
        </section>
        {warningList}
      </>
    );
  }

  return (
    <Card id="brokerage-recovery" role="region" aria-label="Brokerage recovery" aria-busy={busy}>
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>Brokerage recovery</CardTitle>
            <CardDescription className="mt-1">Account portfolio and retained execution evidence from shared reconciliation.</CardDescription>
          </div>
          {/* With no account there is nothing to synchronize: the one next step is choosing it. */}
          {fundAccountId ? (
            <Button size="sm" variant="outline" disabled={busy} onClick={() => void onRecover()}>
              <RotateCcw aria-hidden="true" className="mr-2 h-3.5 w-3.5" />
              {busy ? "Reconciling…" : "Synchronize and reconcile"}
            </Button>
          ) : null}
        </div>
      </CardHeader>
      <CardContent className="space-y-4">
        {/* With no account and a reported non-live environment the empty state below is the
            status: nothing has failed, so no danger banner above it. */}
        {needsAccountSetup ? null : (
          <StatusBanner tone={blocked ? "danger" : "success"} role="status" aria-label="Brokerage recovery readiness" aria-live="polite"
            title={blocked ? "Live trading blocked — recovery required" : "Brokerage evidence reconciled"}
            detail={blockedDetail} />
        )}
        {reasons.length > 0 ? <ul aria-label="Recovery blockers" className="list-disc space-y-1 pl-5 text-xs text-danger">{reasons.map((reason) => <li key={reason}>{reason}</li>)}</ul> : null}
        {!fundAccountId ? (
          // Account selection is available even when recovery is blocked. Selecting a scope
          // never bypasses the recovery checks or enables live trading.
          <InlineFundAccountPicker
            title={ACCOUNT_SETUP_TITLE}
            detail={ACCOUNT_SETUP_DETAIL}
            normalize={normalizeFundAccountGuid}
            invalidMessage={FUND_ACCOUNT_GUID_MESSAGE}
            role={needsAccountSetup ? "status" : undefined}
            ariaLabel={needsAccountSetup ? "Brokerage recovery readiness" : undefined}
            fallback={accountEmptyState}
          />
        ) : !recovery && !busy && !error ? null : (
        <TechnicalDetails label="Brokerage recovery evidence">
        <dl className="grid gap-x-5 gap-y-3 text-xs sm:grid-cols-2 xl:grid-cols-4">
          <RecoveryFact label="Fund account" value={fundAccountId ?? "Not selected"} />
          <RecoveryFact label="Broker account" value={recovery ? `${recovery.providerId ?? "Unknown provider"} · ${recovery.externalAccountId ?? "Unlinked"}` : VALUE_STATE_LABELS.unavailable} />
          <RecoveryFact label="Connection health" value={!reconciliation ? "Unknown" : !reconciliation.brokerConnected ? "Disconnected" : !portfolio?.isFresh || busy || error ? "Unverified · last observed connected" : reconciliation.brokerHealthy ? "Connected · healthy" : "Connected · degraded"} />
          <RecoveryFact label="Portfolio evidence" value={!portfolio ? VALUE_STATE_LABELS.unavailable : `${portfolio.isComplete ? "Complete" : "Incomplete"} · ${portfolio.isFresh ? "Fresh" : "Stale"} · ${portfolio.isConsistent ? "Consistent" : "Inconsistent"}`} />
          <RecoveryFact label="Latest sync attempt" value={timestamp(portfolio?.lastAttemptedAt)} />
          <RecoveryFact label="Last successful sync" value={timestamp(portfolio?.lastSuccessfulAt)} />
          <RecoveryFact label="Portfolio observed" value={timestamp(portfolio?.observedAt)} />
          <RecoveryFact label="Orders reconciled" value={timestamp(reconciliation?.reconciledAt)} />
          <RecoveryFact label="Cash" value={money(portfolio?.cash)} />
          <RecoveryFact label="Buying power" value={money(portfolio?.buyingPower)} />
          <RecoveryFact label="Portfolio value" value={money(portfolio?.portfolioValue)} />
          <RecoveryFact label="Holdings / matched open orders" value={`${portfolio?.positionCount ?? "Unknown"} / ${reconciliation?.matchedOpenOrderCount ?? "Unknown"}`} />
        </dl>

        <div>
          <h4 className="mb-2 text-xs font-semibold">Local orders versus broker state</h4>
          <TableWorkbench<RecoveryBreak> workbenchId="trading-broker-order-discrepancies" sourceKey={`${fundAccountId}:${reconciliation?.reconciledAt ?? "unavailable"}`}
            sourceDescription="All local/broker order discrepancies in the selected account reconciliation. An empty list does not establish recovery."
            completePopulation={Boolean(reconciliation) && scopeMatches && !busy && !error}
            getSearchText={(row) => `${row.symbol ?? ""} ${row.description} ${row.localOrderId ?? ""} ${row.brokerOrderId ?? ""}`}
            columns={discrepancyColumns.map((column) => ({ ...column, exportValue: (row: RecoveryBreak) => column.id === "symbol" ? `${row.symbol ?? "Account"}: ${row.description}` : column.id === "order" ? [row.localOrderId, row.brokerOrderId, row.clientOrderId].filter(Boolean).join(" | ") : column.id === "local" ? row.localValue : row.brokerValue }))} rows={discrepancies} getRowId={(row) => row.rowId}
            ariaLabel="Local and broker order discrepancies"
            emptyText={reconciliation?.status === "Ready" && !blocked ? "No unresolved order discrepancies." : "Order comparison is not verified. An empty result does not establish recovery."} />
        </div>
        <div>
          <h4 className="mb-2 text-xs font-semibold">Orders awaiting broker evidence</h4>
          <TableWorkbench<TradingBrokerageOrderAwaitingEvidence> workbenchId="trading-broker-orders-awaiting-evidence" sourceKey={`${fundAccountId}:${reconciliation?.reconciledAt ?? "unavailable"}:${awaitingOrders?.length ?? "unknown"}`}
            sourceDescription="Every retained order in the selected account whose broker outcome is not established. Quantities are the last state processed here, not the broker's."
            completePopulation={Boolean(awaitingOrders) && scopeMatches && !busy && !error}
            getSearchText={(row) => `${row.symbol} ${row.side} ${row.orderId} ${row.brokerOrderId ?? ""} ${row.strategyId ?? ""} ${row.runId ?? ""} ${row.uncertainty}`}
            columns={awaitingColumns.map((column) => ({ ...column, exportValue: (row: TradingBrokerageOrderAwaitingEvidence) => column.id === "order" ? `${row.symbol} ${row.side} ${row.orderId} | ${row.brokerOrderId ?? ""}` : column.id === "open" ? `${row.uncertainty}: ${row.detail}` : column.id === "quantity" ? `${row.unconfirmedQuantity} / ${row.quantity}` : column.id === "filled" ? row.filledQuantity : column.id === "status" ? row.lastKnownStatus : [row.strategyId, row.runId].filter(Boolean).join(" | ") }))}
            rows={awaitingOrders ?? []} getRowId={(row) => row.orderId}
            ariaLabel="Orders awaiting broker evidence"
            emptyText={awaitingOrders ? "No retained order is waiting for broker evidence." : "Retained orders could not be read. An empty list does not mean none are waiting."} />
          <p className="mt-2 text-xs text-muted-foreground">Synchronize and reconcile asks the broker about each of these. Until it answers, no listed order is sent again and trading on this account stays blocked. The unconfirmed quantity is the last known order quantity less the fill booked here; a replace that is not confirmed may have changed it.</p>
          {awaitingOrders && fundAccountId ? <BrokerNotes key={fundAccountId} accountId={fundAccountId} orders={awaitingOrders} /> : null}
        </div>
        <div>
          <h4 className="mb-2 text-xs font-semibold">Affected strategy runs</h4>
          <TableWorkbench<TradingBrokerageRecoveryRun> workbenchId="trading-broker-affected-runs" sourceKey={`${fundAccountId}:${reconciliation?.reconciledAt ?? "unavailable"}`}
            sourceDescription="All affected strategy runs in the selected account's retained brokerage recovery snapshot."
            completePopulation={Boolean(recovery) && scopeMatches && !busy && !error} getSearchText={(row) => `${row.runId} ${row.strategyId} ${row.status} ${row.detail}`}
            columns={runColumns.map((column) => ({ ...column, exportValue: (row: TradingBrokerageRecoveryRun) => column.id === "run" ? row.runId : column.id === "strategy" ? row.strategyId : column.id === "status" ? row.status : row.detail }))} rows={recovery?.affectedRuns ?? []} getRowId={(row) => row.runId}
            ariaLabel="Affected strategy runs" emptyText={recovery ? "No retained strategy runs reported for this account." : "Affected runs unavailable until account evidence is loaded."} />
        </div>
        <p className="text-xs text-muted-foreground">Synchronization checks broker truth and retained orders. It does not resubmit orders or resume strategy runs. Live operation also requires all trading readiness gates.</p>
        </TechnicalDetails>
        )}
      </CardContent>
    </Card>
  );
}

function RecoveryFact({ label, value }: { label: string; value: string }) {
  return <div className="min-w-0"><dt className="text-muted-foreground">{label}</dt><dd className="mt-1 break-words font-mono text-foreground">{value}</dd></div>;
}
