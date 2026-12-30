import { useId, useState } from "react";
import { createPortal } from "react-dom";
import { Sheet, SheetBody, SheetCloseButton, SheetContent, SheetHeader, SheetTitle } from "@/components/ui/sheet";
import { Button } from "@/components/ui/button";
import { StatusBadge } from "@/design-system/status";
import { readPhysicalAccountProfile } from "@/lib/api/treasury-review.api";
import { formatEnumLabel } from "@/lib/display-labels";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { PhysicalAccountProfile, ProfileBrokerReport } from "@/types/physical-account-profile";
import { calendarDay, Evidence, missing, money, secondary, useEvidence, when } from "./treasury-review.shared";

const grid = "grid min-w-0 grid-cols-2 gap-3 tabular-nums md:grid-cols-3";
const blocked = (value?: boolean) => value == null ? missing :
  value ? <StatusBadge status="blocked" label="Blocked" /> : "Not blocked";

export function AccountProfile({ profile, account, close }: { profile: string; account: string; close: () => void }) {
  const [revision, setRevision] = useState(0);
  const title = useId();
  return createPortal(<Sheet open onOpenChange={close}>
    <SheetContent aria-labelledby={title}>
      <SheetHeader className="flex items-center justify-between gap-2 pr-14">
        <SheetTitle id={title}>Physical account profile</SheetTitle>
        <Button variant="outline" size="sm" onClick={() => setRevision(r => r + 1)}>Refresh profile</Button>
        <SheetCloseButton label="Close profile" onClick={close} />
      </SheetHeader>
      <SheetBody className="min-w-0 break-words text-sm">
        <ProfileRead key={revision} profile={profile} account={account} />
      </SheetBody>
    </SheetContent>
  </Sheet>, document.body);
}

function ProfileRead({ profile, account }: { profile: string; account: string }) {
  const read = useEvidence(signal => readPhysicalAccountProfile(profile, account, signal));
  if (read.state === "loading") return <p role="status">Reading account profile…</p>;
  if (read.state === "error") return <p role="alert">Account profile unavailable. {read.message}</p>;
  const row = read.value;
  const { balance, margin, readiness, latestSync, broker, bankLink } = row;
  return <>
    <div className="break-words">
      <strong>{row.displayName} · {row.accountCode}</strong>
      <p className={secondary}>Fund {row.fundProfileId} · Reviewed {when(row.reviewedAt)} · Retained observations only</p>
    </div>
    <dl className={grid}>
      <Evidence label="Account type">{formatEnumLabel(row.accountType)}</Evidence>
      <Evidence label="Institution">{row.institution}</Evidence>
      <Evidence label="Base currency">{row.baseCurrency}</Evidence>
      <Evidence label="Operations">{row.isActive ? formatEnumLabel(row.operationalStatus) : "Deactivated"}</Evidence>
      <Evidence label="Readiness">{readiness ? <StatusBadge status={readiness.isReady ? "ready" : "review"}
        label={readiness.isReady ? "Ready" : "Review required"} /> : VALUE_STATE_LABELS.unavailable}</Evidence>
      <Evidence label="Open reconciliation breaks">{row.openBreaks}</Evidence>
      <Evidence label="Last successful sync">{when(readiness?.lastSuccessfulSyncAt)}</Evidence>
      <Evidence label="Latest sync">{formatEnumLabel(latestSync?.status, missing)}</Evidence>
      <Evidence label="Link at last sync">{formatEnumLabel(latestSync?.providerLinkStatus, missing)}</Evidence>
    </dl>
    {row.notices.length > 0 && <ul className="list-disc space-y-1 pl-4" aria-label="Evidence limits">
      {row.notices.map(note => <li key={note}>{note}</li>)}
    </ul>}
    {readiness && readiness.issues.length > 0 && <ul className="grid gap-1" aria-label="Readiness issues">
      {readiness.issues.map(issue => <li key={issue.code}><strong>{issue.severity}</strong> · {issue.title}</li>)}
    </ul>}

    <h3 className="border-t pt-3 font-semibold">Recorded balance</h3>
    {balance ? <>
      <p className={secondary}>{balance.read.source} · As of {calendarDay(balance.read.asOf)} · {balance.freshness}</p>
      <dl className={grid}>
        <Evidence label="Cash">{money(balance.read.cash, balance.read.currency)}</Evidence>
        <Evidence label="Securities">{money(balance.securitiesMarketValue, balance.read.currency)}</Evidence>
        <Evidence label="Pending settlement">{money(balance.read.pendingSettlement, balance.read.currency)}</Evidence>
        <Evidence label="Accrued interest">{money(balance.accruedInterest, balance.read.currency)}</Evidence>
      </dl>
    </> : <p>No balance was recorded through the review date.</p>}

    {(row.accountType === "Bank" || row.maskedBankAccount) && <dl className={grid}>
      <Evidence label="Bank account">{row.maskedBankAccount}</Evidence>
      <Evidence label="Plaid mapping">{bankLink ? formatEnumLabel(bankLink.status) + " · " + bankLink.environment : "No verified mapping available"}</Evidence>
      <Evidence label="Linked">{when(bankLink?.linkedAt)}</Evidence>
    </dl>}
    {broker && <>
      <h3 className="border-t pt-3 font-semibold">Broker report · {broker.providerId} · {broker.environment ?? "Environment unknown"}</h3>
      <p className={secondary}>Account kind on link · {formatEnumLabel(broker.accountKind).replace(/\bira\b/i, "IRA")} · Linked {when(broker.linkedAt)}</p>
      {broker.report && <BrokerReport report={broker.report} />}
    </>}
    {margin && <>
      <h3 className="border-t pt-3 font-semibold">Recorded margin snapshot · {margin.marginType === "RegT" ? "Regulation T" : formatEnumLabel(margin.marginType)}</h3>
      <p className={secondary}>Effective {when(margin.effectiveAt)} · This snapshot can predate the current broker link.</p>
      <dl className={grid}>
        <Evidence label="Margin call">{formatEnumLabel(margin.marginCallStatus)}</Evidence>
        <Evidence label="Loan balance">{money(margin.loanBalance, margin.currency)}</Evidence>
        <Evidence label="Collateral">{money(margin.collateralValue, margin.currency)}</Evidence>
        <MarginAmounts figures={margin} />
      </dl>
    </>}
    <details>
      <summary className="cursor-pointer font-medium">Account assignments and evidence</summary>
      <dl className={grid + " mt-3"}>
        <Evidence label="Account ID">{row.accountId}</Evidence>
        <Evidence label="Fund ID">{row.fundId}</Evidence>
        <Evidence label="Legal entity">{row.entityId}</Evidence>
        <Evidence label="Vehicle">{row.vehicleId}</Evidence>
        <Evidence label="Sleeve">{row.sleeveId}</Evidence>
        <Evidence label="Portfolio">{row.portfolioId}</Evidence>
        <Evidence label="Strategy">{row.strategyId}</Evidence>
        <Evidence label="Run">{row.runId}</Evidence>
        <Evidence label="Ledger reference">{row.ledgerReference}</Evidence>
        <Evidence label="Custody account">{row.maskedCustodyAccount}</Evidence>
        <Evidence label="Effective from">{when(row.effectiveFrom)}</Evidence>
        <Evidence label="Effective to">{when(row.effectiveTo)}</Evidence>
        <Evidence label="Readiness evaluated">{when(readiness?.evaluatedAt)}</Evidence>
        {latestSync && <>
          <Evidence label="Sync record">{latestSync.syncHistoryId}</Evidence>
          <Evidence label="Attempted">{when(latestSync.attemptedAt)}</Evidence>
          <Evidence label="Completed">{when(latestSync.completedAt)}</Evidence>
          <Evidence label="Sync fresh until">{when(latestSync.freshUntil)}</Evidence>
        </>}
        {balance && <>
          <Evidence label="Balance record">{balance.read.snapshotId}</Evidence>
          <Evidence label="Provider balance time">{when(balance.read.providerBalanceAt)}</Evidence>
          <Evidence label="Fetched">{when(balance.read.fetchedAt)}</Evidence>
          <Evidence label="Balance recorded">{when(balance.read.recordedAt)}</Evidence>
        </>}
        {broker && <Evidence label="Broker link">{broker.linkId}</Evidence>}
        {margin && <>
          <Evidence label="Margin record">{margin.marginSnapshotId}</Evidence>
          <Evidence label="Margin recorded">{when(margin.recordedAt)}</Evidence>
          <Evidence label="Margin fresh until">{when(margin.freshUntil)}</Evidence>
        </>}
      </dl>
    </details>
  </>;
}

function MarginAmounts({ figures }: { figures: NonNullable<PhysicalAccountProfile["margin"]> | ProfileBrokerReport }) {
  return <>
    <Evidence label="Initial margin">{money(figures.initialMargin, figures.currency)}</Evidence>
    <Evidence label="Maintenance margin">{money(figures.maintenanceMargin, figures.currency)}</Evidence>
    <Evidence label="Excess liquidity">{money(figures.excessLiquidity, figures.currency)}</Evidence>
    <Evidence label="Buying power">{money(figures.buyingPower, figures.currency)}</Evidence>
  </>;
}

function BrokerReport({ report }: { report: ProfileBrokerReport }) {
  return <>
    <p>{formatEnumLabel(report.freshness)} · {report.isComplete ? "Complete" : "Partial"} · Reported {when(report.reportedAt)} · Synced {when(report.syncedAt)}</p>
    <dl className={grid}>
      <Evidence label="Margin regime">{report.marginRegime === "RegulationT" ? "Regulation T" : formatEnumLabel(report.marginRegime, missing)}</Evidence>
      <Evidence label="Trading">{blocked(report.tradingBlocked)}</Evidence>
      <Evidence label="Transfers">{blocked(report.transfersBlocked)}</Evidence>
      <Evidence label="Account block">{blocked(report.accountBlocked)}</Evidence>
      <Evidence label="Short selling">{report.shortingEnabled == null ? missing : report.shortingEnabled ? "Enabled" : "Disabled"}</Evidence>
      <Evidence label="Options approved level">{report.optionsApprovedLevel}</Evidence>
      <Evidence label="Options trading level">{report.optionsTradingLevel}</Evidence>
      <Evidence label="Reported restrictions">{report.restrictionCount}</Evidence>
      <Evidence label="Settled cash">{money(report.settledCash, report.currency)}</Evidence>
      <Evidence label="Unsettled cash">{money(report.unsettledCash, report.currency)}</Evidence>
      <Evidence label="Margin debit">{money(report.marginDebit, report.currency)}</Evidence>
      <MarginAmounts figures={report} />
    </dl>
    <p className={secondary}>Buying power and settled cash do not establish withdrawal capacity. A reported flag alone cannot authorize a transfer.</p>
  </>;
}
