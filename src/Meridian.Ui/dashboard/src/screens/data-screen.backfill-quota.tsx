import { PricingEditor } from "./data-screen.pricing-editor";
import { Button } from "@/components/ui/button";
import { TimeText } from "@/components/ui/time-text";
import { formatCount, formatCurrency, formatNumber, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import type { ReactNode, RefObject } from "react";
import { Input } from "@/components/ui/input";
import type { useDataViewModel } from "./data-screen.view-model";
import type { AcquisitionCostEstimate, BackfillExecutionHistoryRow, BackfillPreviewResult, BackfillProviderAlternative, BackfillQuotaEstimate, BackfillQuotaReceipt } from "@/types";
import { BackfillBatchReceipts } from "@/screens/data-screen.backfill-batch-receipts";
import { BackfillInterruption } from "@/screens/data-screen.backfill-interruption";
import { BackfillStorageNotice } from "@/screens/data-screen.backfill-storage";

function duration(seconds: number) {
  if (seconds >= 3600) return `${formatNumber(seconds / 3600, { maximumFractionDigits: 1 })} hr`;
  if (seconds >= 60) {
    const minutes = Math.floor(seconds / 60);
    const remainder = seconds - minutes * 60;
    return remainder > 0 ? `${formatCount(minutes)} min ${formatNumber(remainder, { maximumFractionDigits: 1 })} sec` : `${formatCount(minutes)} min`;
  }
  return `${formatNumber(seconds, { maximumFractionDigits: 1 })} sec`;
}

function quotaUnits(value: number, unit: string | undefined) {
  return pluralizeCount(value, unit === "credits" ? "credit" : "request", { localizeCount: true });
}

function EvidenceFields({ fields }: { fields: ReadonlyArray<readonly [string, ReactNode]> }) {
  return (
    <dl className="grid grid-cols-2 gap-x-4 gap-y-2 sm:grid-cols-3">
      {fields.map(([label, value]) => (
        <div key={label}>
          <dt className="text-xs text-muted-foreground">{label}</dt>
          <dd className="mt-0.5 font-mono text-xs text-foreground">{value}</dd>
        </div>
      ))}
    </dl>
  );
}

const VERIFICATION_LABELS: Record<string, string> = {
  verified: "Verified terms",
  "user-configured": "Operator-entered terms",
  "vendor-documented": "Vendor-documented terms, not confirmed for this account",
  estimated: "Estimated terms",
  unverified: "Unverified terms"
};

function money(value: number, currency: string, maximumFractionDigits = 2) {
  return formatCurrency(value, { currency, maximumFractionDigits });
}

/** Modeled acquisition cost: never an invoice, and unknown inputs stay visible instead of reading as zero. */
export function BackfillModeledCost({ cost, title }: { cost: AcquisitionCostEstimate; title: string }) {
  const unit = (value: number) => quotaUnits(value, cost.usageUnit);
  const incremental = cost.incrementalCharge != null
    ? money(cost.incrementalCharge, cost.currency)
    : cost.incrementalChargeUpperBound != null
      ? `${money(cost.incrementalChargeLowerBound, cost.currency)} – ${money(cost.incrementalChargeUpperBound, cost.currency)}`
      : `At least ${money(cost.incrementalChargeLowerBound, cost.currency)}`;
  const beyond = cost.unitsBeyondAllowanceMinimum === cost.unitsBeyondAllowanceMaximum
    ? unit(cost.unitsBeyondAllowanceMinimum)
    : `${formatCount(cost.unitsBeyondAllowanceMinimum)} – ${unit(cost.unitsBeyondAllowanceMaximum)}`;
  const fields: [string, string][] = [
    ["Plan", `${cost.planName} · ${cost.billingPeriod}`],
    ["Currency", cost.currency],
    ["Included units", cost.includedUnitsPerPeriod == null ? VALUE_STATE_LABELS.unavailable : unit(cost.includedUnitsPerPeriod)],
    ["Usage as of", cost.usageAsOf ?? VALUE_STATE_LABELS.unavailable],
    ["Overage", cost.overageAllowed ? "Per unit" : "Refused"],
    ["Proposed usage", cost.usageUnit === "credits"
      ? `${unit(cost.proposedUnits)} (${pluralizeCount(cost.proposedRequests, "request", { localizeCount: true })})`
      : unit(cost.proposedUnits)],
    ["Included remaining", cost.includedUnitsRemaining == null ? VALUE_STATE_LABELS.unavailable : unit(cost.includedUnitsRemaining)],
    ["Beyond allowance", beyond],
    ["Incremental charge", incremental],
    ["Period total", cost.modeledPeriodTotal != null
      ? money(cost.modeledPeriodTotal, cost.currency)
      : `${money(cost.modeledPeriodTotalKnownPortion, cost.currency)} known`]
  ];
  if (cost.overageUnitPrice != null) {
    fields.push(["Overage price", `${money(cost.overageUnitPrice, cost.currency, 6)} per ${cost.usageUnit === "credits" ? "credit" : "request"}`]);
  }
  if (cost.unpricedUnits > 0) {
    fields.push(["Unpriced usage", unit(cost.unpricedUnits)]);
  }

  return (
    <div className="space-y-2" aria-label={title}>
      <h4 className="text-xs font-semibold text-foreground">{title}</h4>
      <EvidenceFields fields={fields} />
      <p className="text-xs text-muted-foreground">
        {VERIFICATION_LABELS[cost.verification] ?? cost.verification} · Modeled estimate, not an invoice
        {!cost.isComplete && " · Incomplete: some pricing or usage inputs are unknown"}
      </p>
      {cost.exceedsPlanAllowance && !cost.overageAllowed && (
        <p className="border-l-2 border-warning pl-3 text-xs font-medium text-foreground">
          This plan refuses usage beyond its allowance. The provider is expected to reject the excess requests.
        </p>
      )}
      <ul className="list-disc space-y-1 pl-4 text-xs text-muted-foreground">
        {cost.assumptions.map((assumption) => <li key={assumption}>{assumption}</li>)}
      </ul>
    </div>
  );
}

export function BackfillQuotaPanel({ preview, submissionEstimate, busy, selectAlternative }: {
  preview: BackfillPreviewResult;
  submissionEstimate?: BackfillQuotaEstimate;
  busy: boolean;
  selectAlternative: (alternative: BackfillProviderAlternative) => void;
}) {
  const quota = submissionEstimate ?? preview.quota;
  const available = quota?.requestsPerWindow != null && quota.windowSeconds != null;
  const fields: [string, string][] = [];
  if (available) {
    fields.push(
      ["Expected requests", formatCount(quota.expectedRequests, { fallback: VALUE_STATE_LABELS.unavailable })],
      ["Known historical limit", `${quotaUnits(quota.requestsPerWindow!, quota.quotaUnit)} / ${duration(quota.windowSeconds!)}`],
      ["Observed remaining", quota.observedRemainingRequests == null ? VALUE_STATE_LABELS.unavailable : quotaUnits(quota.observedRemainingRequests, quota.quotaUnit)],
      ["Estimated duration", quota.estimatedDurationSeconds == null ? VALUE_STATE_LABELS.unavailable : duration(quota.estimatedDurationSeconds)]
    );
    if (quota.reservedHeadroomPercent > 0 && quota.backfillRequestsPerWindow != null) {
      fields.push(["Backfill allowance", `${quotaUnits(quota.backfillRequestsPerWindow, quota.quotaUnit)} per window`]);
      if (quota.backfillRemainingRequests != null) {
        fields.push(["Available for backfill", quotaUnits(quota.backfillRemainingRequests, quota.quotaUnit)]);
      }
    }
    if (quota.dailyLimit != null) {
      fields.push(["Daily limit", `${quotaUnits(quota.dailyLimit, quota.quotaUnit)} per day`]);
      fields.push(["Observed daily remaining", quota.observedDailyRemaining == null ? VALUE_STATE_LABELS.unavailable : quotaUnits(quota.observedDailyRemaining, quota.quotaUnit)]);
      if (quota.reservedHeadroomPercent > 0 && quota.dailyBackfillAllowance != null) {
        fields.push(["Daily backfill allowance", quotaUnits(quota.dailyBackfillAllowance, quota.quotaUnit)]);
      }
    }
    const commitment = quota.queuedCommitment;
    if (commitment) {
      const committed = quotaUnits(commitment.committedUnits, quota.quotaUnit);
      fields.push(["Committed to queued jobs", commitment.unestimatedJobCount > 0 ? `At least ${committed}` : committed]);
      fields.push(["Outstanding jobs", `${formatCount(commitment.outstandingJobCount)} on ${commitment.period} UTC`]);
      if (commitment.dailyRemainingAfterCommitments != null) {
        fields.push(["Daily remaining after queued jobs", quotaUnits(commitment.dailyRemainingAfterCommitments, quota.quotaUnit)]);
      }
    }
  }
  const commitment = available ? quota?.queuedCommitment : null;

  const policies = [
    quota?.reservedHeadroomPercent ? `${quota.reservedHeadroomPercent}% headroom target` : null,
    quota?.maxConcurrentRequests != null ? `Maximum concurrent requests ${formatCount(quota.maxConcurrentRequests)}` : null,
    commitment?.enforced ? "Daily allowance enforced at submission" : null
  ].filter(Boolean);

  return (
    <section aria-labelledby="backfill-quota-title" className="mt-4 space-y-2 border-t border-border/70 pt-3" aria-live="polite">
      <h3 id="backfill-quota-title" className="text-sm font-semibold text-foreground">
        {submissionEstimate ? "Provider quota at submission" : "Provider quota"}
      </h3>
      {available ? <EvidenceFields fields={fields} /> : <p className="text-sm text-foreground">Limit unavailable</p>}
      {quota?.observedAt && <p className="text-xs text-muted-foreground">
        Observed <TimeText value={quota.observedAt} />
        {quota.resetAt && <> · Reset expected <TimeText value={quota.resetAt} /></>}
        {quota.dailyResetAt && quota.dailyResetAt !== quota.resetAt && <> · Daily reset <TimeText value={quota.dailyResetAt} /></>}
      </p>}
      {policies.length > 0 && <p className="text-xs text-muted-foreground">Provider administrator policy · {policies.join(" · ")}</p>}
      {quota && <p className="text-xs leading-5 text-muted-foreground">{quota.uncertainty}</p>}
      {commitment && <p className="text-xs leading-5 text-muted-foreground">Queued jobs are estimates, not provider-confirmed usage. {commitment.basis}</p>}
      {commitment?.wouldBeRefused && !submissionEstimate && (
        <p role="alert" className="border-l-2 border-destructive pl-3 text-sm font-medium text-foreground">
          The provider administrator enforces this daily allowance. This plan would be refused at submission.
        </p>
      )}
      {!submissionEstimate && preview.canManagePricing && (
        <PricingEditor key={preview.provider} provider={preview.provider}
          requests={quota?.modeledCost?.proposedRequests ?? quota?.expectedRequests ?? 1} />
      )}
      {quota?.modeledCost && (
        <BackfillModeledCost cost={quota.modeledCost} title={submissionEstimate ? "Modeled cost at submission" : "Modeled acquisition cost"} />
      )}
      {!quota?.modeledCost && quota?.modeledCostUnavailableReason && (
        <p className="text-xs text-muted-foreground">Modeled cost unavailable: {quota.modeledCostUnavailableReason}</p>
      )}
      {quota?.exceedsBudget && !submissionEstimate && (
        <div className="space-y-2 border-l-2 border-warning pl-3 text-sm">
          <p className="font-medium text-foreground">Plan exceeds the available backfill budget.</p>
          <p className="text-xs leading-5 text-muted-foreground">
            {commitment?.wouldBeRefused
              ? "Reduce the date range or symbol count and preview again, or schedule it for another day."
              : "Reduce the date range or symbol count and preview again, schedule for later, or queue with throttling."}
          </p>
          {preview.approvedAlternatives?.map((alternative) => (
            <Button key={alternative.provider} size="sm" variant="outline" disabled={busy}
              onClick={() => selectAlternative(alternative)}>
              Use {alternative.displayName}
            </Button>
          ))}
        </div>
      )}
    </section>
  );
}

export function BackfillReceiptEvidence({ receipt }: { receipt: BackfillQuotaReceipt }) {
  const signed = (value: number, magnitude: (number: number) => string) => `${value > 0 ? "+" : value < 0 ? "−" : ""}${magnitude(Math.abs(value))}`;
  return (
    <div className="space-y-3">
      <EvidenceFields fields={[
        ["Budget at submission", [
          `${receipt.estimate.reservedHeadroomPercent}% reserved`,
          receipt.estimate.maxConcurrentRequests == null ? "no concurrency cap" : `cap of ${receipt.estimate.maxConcurrentRequests}`,
          receipt.estimate.queuedCommitment?.enforced ? "daily allowance enforced" : null
        ].filter(Boolean).join(" · ")],
        ["Observed providers", receipt.observedProviders.join(", ") || "None observed"],
        ...(receipt.providersThatReturnedBars == null ? [] : [["Providers that returned bars", receipt.providersThatReturnedBars.join(", ") || "None"] as const]),
        ["Requests (at submission / actual)", `${formatCount(receipt.estimate.expectedRequests, { fallback: VALUE_STATE_LABELS.unavailable })} / ${formatCount(receipt.actualRequests, { fallback: VALUE_STATE_LABELS.unavailable })}`],
        ["Request variance", formatCount(receipt.requestVariance, { signed: true, fallback: VALUE_STATE_LABELS.unavailable })],
        ["Duration (at submission / actual)", `${receipt.estimate.estimatedDurationSeconds == null ? VALUE_STATE_LABELS.unavailable : duration(receipt.estimate.estimatedDurationSeconds)} / ${duration(receipt.actualDurationSeconds)}`],
        ["Duration variance", receipt.durationVarianceSeconds == null ? VALUE_STATE_LABELS.unavailable : signed(receipt.durationVarianceSeconds, duration)],
        ["Throttling events", formatCount(receipt.throttlingEventCount)]
      ]} />
      {receipt.observedModeledCost && (
        <BackfillModeledCost cost={receipt.observedModeledCost} title="Modeled cost of observed requests" />
      )}
      {receipt.throttlingEvents.length > 0 && (
        <ul className="list-disc space-y-1 pl-4 text-xs text-muted-foreground">
          {receipt.throttlingEvents.map((event, index) => (
            <li key={`${event.observedAt}-${index}`}>
              <TimeText value={event.observedAt} /> · {event.provider} · {event.reason.replaceAll("-", " ")}
              {event.waitSeconds != null && ` · wait ${duration(event.waitSeconds)}`}
            </li>
          ))}
          {receipt.throttlingEventCount > receipt.throttlingEvents.length && <li>Showing the first {receipt.throttlingEvents.length} events.</li>}
        </ul>
      )}
    </div>
  );
}

export function WorkstationBackfillReceipts({ rows, error }: { rows: BackfillExecutionHistoryRow[]; error: string | null }) {
  if (rows.length === 0 && !error) return null;
  return (
    <section aria-labelledby="workstation-backfill-receipts" className="space-y-2 border-t border-border/70 pt-4">
      <h3 id="workstation-backfill-receipts" className="text-sm font-semibold text-foreground">Workstation backfill receipts</h3>
      {error && <p role="status" className="text-xs text-muted-foreground">{error}</p>}
      {rows.map((row) => (
        <details key={row.executionId} className="rounded-md border border-border/70 px-3 py-2 text-sm">
          <summary className="cursor-pointer focus-visible:outline-primary">
            <span className="font-medium">{row.status}</span> · {row.requestedProvider} · {row.symbols.slice(0, 4).join(", ")}
            {row.symbols.length > 4 && ` +${row.symbols.length - 4}`}
          </summary>
          <div className="mt-3 space-y-2">
            <EvidenceFields fields={[
              ["Job ID", row.executionId],
              ["Scope", `${row.fromDate} to ${row.toDate}`],
              ["Eligible from", <TimeText value={row.scheduledAt} fallback={VALUE_STATE_LABELS.unavailable} />],
              ["Bars written", formatCount(row.barsDownloaded)]
            ]} />
            {row.throttledUntil && <p className="text-xs text-muted-foreground">Waiting for budget until approximately <TimeText value={row.throttledUntil} />.</p>}
            {row.quotaReceipt ? <BackfillReceiptEvidence receipt={row.quotaReceipt} /> : (
              <p className="text-xs text-muted-foreground">
                {row.completedAt ? "Execution measurements unavailable." : "Execution measurements appear after the run."}
              </p>
            )}
            {row.errorMessage && <p className="text-xs text-muted-foreground">{row.errorMessage}</p>}
            {row.interruptedByRestart && <BackfillInterruption executionId={row.executionId} />}
            {row.batchReceipts?.length || row.routingAttempts?.length ? (
              <BackfillBatchReceipts executionId={row.executionId} receipts={row.batchReceipts ?? []} attempts={row.routingAttempts ?? []} />
            ) : null}
          </div>
        </details>
      ))}
    </section>
  );
}

export function BackfillSubmissionPanel({ vm, providerField }: {
  vm: Pick<ReturnType<typeof useDataViewModel>,
    "preview" | "submission" | "busy" | "scheduleForLater" | "setScheduleForLater" |
    "scheduledStart" | "setScheduledStart" | "selectBackfillAlternative" | "queuedBackfills">;
  providerField: RefObject<HTMLSelectElement | null>;
}) {
  const quota = vm.preview?.quota;
  const latestSubmission = vm.queuedBackfills.find((row) => row.executionId === vm.submission?.executionId);
  const submissionStatus = latestSubmission?.status ?? vm.submission?.status;
  return (
    <>
      {vm.preview && <BackfillQuotaPanel preview={vm.preview} submissionEstimate={vm.submission?.quota} busy={vm.busy}
        selectAlternative={(alternative) => {
          providerField.current?.focus();
          vm.selectBackfillAlternative(alternative);
        }} />}
      {vm.preview?.storage && !vm.submission && <BackfillStorageNotice storage={vm.preview.storage} />}
      {quota && !vm.submission && (
        <div className="mt-3 space-y-2 text-sm">
          <label className="flex w-fit items-center gap-2">
            <input type="checkbox" checked={vm.scheduleForLater} disabled={vm.busy}
              onChange={(event) => vm.setScheduleForLater(event.target.checked)} />
            Schedule for later
          </label>
          {vm.scheduleForLater && (
            <label className="grid max-w-xs gap-1">
              Earliest start (UTC)
              <Input type="datetime-local" value={vm.scheduledStart} disabled={vm.busy}
                onChange={(event) => vm.setScheduledStart(event.target.value)} />
            </label>
          )}
        </div>
      )}
      {vm.submission && (
        <div className="mt-4 space-y-2 rounded-md border border-border/70 p-3" role="status">
          <p className="text-sm font-medium">{submissionStatus} · {vm.submission.provider}</p>
          <p className="break-all font-mono text-xs text-muted-foreground">Job {vm.submission.executionId}</p>
          {submissionStatus === "Scheduled" && <p className="text-xs">Eligible from <TimeText value={vm.submission.scheduledAt} />.</p>}
          {vm.submission.quota.exceedsBudget && <p className="text-xs">Requests are paced to the shared provider budget.</p>}
          {latestSubmission?.quotaReceipt && <BackfillReceiptEvidence receipt={latestSubmission.quotaReceipt} />}
        </div>
      )}
      {latestSubmission && (latestSubmission.batchReceipts?.length || latestSubmission.routingAttempts?.length) ? (
        <BackfillBatchReceipts executionId={latestSubmission.executionId} receipts={latestSubmission.batchReceipts ?? []} attempts={latestSubmission.routingAttempts ?? []} />
      ) : null}
    </>
  );
}
