import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { AmountPassportTrigger } from "@/components/meridian/amount-passport";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { getReportRunReview, getRetainedReportRunReview, type ReportRunReview, type ReportReviewChange, type ReportReviewLine } from "@/lib/report-run-review-api";
import { isApiError } from "@/lib/api-errors";
import type { ReportingGovernanceReviewEvidence } from "@/types/reporting-governance";
import { parseExactDecimal } from "@/lib/exact-financial-value";
import { workstationRouteWithQuery } from "@/lib/workspace";

import { VALUE_STATE_LABELS } from "@/lib/format";
interface ReviewScope {
  periodId?: string;
  snapshotHash?: string;
}

function matchesReview(review: ReportRunReview, runId: string, version?: number, periodId?: string, snapshotHash?: string) {
  return review.runId === runId && (version === undefined || review.version === version)
    && (periodId === undefined || review.periodId === periodId)
    && (snapshotHash === undefined || review.snapshotHash === snapshotHash);
}

export function ReportReviewPanel({ runId, version, periodId, snapshotHash, onReview }: ReviewScope & {
  runId: string; version?: number; onReview?: (review: ReportRunReview | null) => void;
}) {
  const [review, setReview] = useState<ReportRunReview | null>(null);
  const [error, setError] = useState(false);
  const [retry, setRetry] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    setReview(null); setError(false); onReview?.(null);
    getReportRunReview(runId, { signal: controller.signal }).then((value) => {
      if (controller.signal.aborted) return;
      if (!matchesReview(value, runId, version, periodId, snapshotHash)) throw new Error("Review scope or revision mismatch");
      setReview(value); onReview?.(value);
    }).catch(() => { if (!controller.signal.aborted) setError(true); });
    return () => controller.abort();
  }, [runId, version, periodId, snapshotHash, retry, onReview]);
  return <Card className="panel-surface" aria-label="Changes since prior approved run">
    <CardHeader><CardTitle>Changes since prior approved run</CardTitle><CardDescription>
      Compare retained parameters, certified rows and report lines before approval.
    </CardDescription></CardHeader>
    <CardContent className="space-y-4">
      {error ? <><StatusBanner tone="warning" title="Review evidence unavailable" detail="The exact retained comparison could not be loaded. Retry before approving this run." />
        <Button variant="outline" size="sm" onClick={() => setRetry((value) => value + 1)}>Retry review evidence</Button></>
        : !review ? <p role="status">Loading retained review evidence…</p>
        : <ReportReviewEvidence review={review} />}
    </CardContent>
  </Card>;
}

/** Renders one comparison, whether recomputed now or read back from retained evidence. */
export function ReportReviewEvidence({ review }: { review: ReportRunReview }) {
  return <>
    <div className="grid gap-2 text-sm md:grid-cols-2">
      <p>Reviewed run version {review.version}</p>
      {review.baselineRunId ? <p><Link className="underline" to={workstationRouteWithQuery("reportingRunDetail", { runId: review.baselineRunId })}>Open prior approved run</Link> · version {review.baselineVersion}</p>
        : <p>No prior approved comparable run.</p>}
      <p className="md:col-span-2">Period {review.periodId} · Presentation currency {review.currency ?? VALUE_STATE_LABELS.unavailable} · Accounting basis {review.accountingBasis ?? VALUE_STATE_LABELS.unavailable}</p>
      <TechnicalDetails label="Comparison identifiers" className="md:col-span-2">
        <dl className="space-y-2 text-sm">
          <div><dt className="font-semibold">Current run ID</dt><dd className="break-all font-mono">{review.runId}</dd></div>
          {review.baselineRunId ? <div><dt className="font-semibold">Prior approved run ID</dt><dd className="break-all font-mono">{review.baselineRunId}</dd></div> : null}
          <div><dt className="font-semibold">Review receipt</dt><dd className="break-all font-mono">{review.reviewId}</dd></div>
          <div><dt className="font-semibold">Snapshot</dt><dd className="break-all font-mono">{review.snapshotHash}</dd></div>
        </dl>
      </TechnicalDetails>
    </div>
    <p>{review.materialChangeCount === null
      ? review.materialityOutcome === "MaterialException" ? "Material changes require review · assessment incomplete" : "Materiality not assessed"
      : `${review.materialChangeCount} material line change${review.materialChangeCount === 1 ? "" : "s"}`}</p>
    {review.materialityPolicy ? <div className="text-sm" aria-label="Authoritative materiality policy">
      <p>Retained materiality policy · {review.materialityPolicy.currency}</p>
      <TechnicalDetails label="Materiality policy identifiers">
        <p className="break-all font-mono">Policy {review.materialityPolicy.policyId} · version {review.materialityPolicy.version}</p>
      </TechnicalDetails>
      <ul className="list-disc pl-5">{review.materialityPolicy.metrics.map((metric) => <li key={JSON.stringify([metric.gridId, metric.column])}>
        {metric.gridId} / {metric.column}: absolute tolerance {metric.absoluteVariance === null ? "Not assessed" : `${metric.absoluteVariance} ${review.materialityPolicy!.currency}`}; relative tolerance {metric.relativeVariancePercent === null ? "Not assessed" : `${metric.relativeVariancePercent}%`}.
      </li>)}</ul>
    </div> : null}
    {review.unavailableReasons.length > 0 ? <ul className="list-disc space-y-1 pl-5 text-sm text-muted-foreground">{review.unavailableReasons.map((reason) => <li key={reason}>{reason.replace(/^Materiality not assessed: /, "")}</li>)}</ul> : null}
    <Changes title="Parameter changes" changes={review.parameters} comparable={Boolean(review.baselineRunId)} />
    <Changes title="Certified dataset revisions" changes={review.sourceChanges} comparable={Boolean(review.baselineRunId)} />
    <section aria-label="Report line amounts"><h3 className="font-semibold">Line amounts</h3>
      <p className="text-sm text-muted-foreground">Evidence covers the run and snapshot. Individual amount references are unavailable.</p>
      <p className="text-sm text-muted-foreground">Variance = current − prior; percentage uses the absolute prior. A zero or missing prior has no percentage.</p>
      {review.lines.length === 0 ? <p className="text-sm text-muted-foreground">{review.baselineRunId ? "No changed line amounts were returned. Check evidence availability above." : "No comparison baseline."}</p>
        : <DenseDataTable<ReportReviewLine>
            rows={review.lines}
            getRowId={(line) => JSON.stringify([line.gridId, line.rowKey, line.column])}
            ariaLabel="Changed retained report lines"
            emptyText="No changed line amounts were returned."
            columns={[
              { id: "line", label: "Line", rowHeader: true, className: "whitespace-normal break-words", render: (line) => `${line.gridId} · ${line.rowKey} · ${line.column} (${line.state})` },
              ...(["previous", "current", "delta"] as const).map((field, index) => ({
                id: field, label: ["Prior", "Current", "Variance"][index], numeric: true,
                render: (line: ReportReviewLine) => isMeasuredLine(line)
                  ? <ReviewAmount label={`${["Prior", "Current", "Variance"][index]} ${line.gridId} / ${line.rowKey} / ${line.column}`} value={line[field]} currency={review.currency}
                      basis={index === 2 ? "Current retained value minus prior retained value." : "Exact value retained on the selected report revision."} />
                  : line[field] ?? VALUE_STATE_LABELS.unavailable
              })),
              { id: "percent", label: "Variance %", numeric: true, render: (line) => line.percent === null ? "Not applicable" : `${line.percent}%` },
              ...(review.materialityPolicy ? [{ id: "materiality", label: "Materiality", render: (line: ReportReviewLine) => line.materialityOutcome === "MaterialException" ? "Material exception" : line.materialityOutcome === "WithinTolerance" ? "Within tolerance" : "Not assessed" }] : []),
              { id: "evidence", label: "Evidence", render: () => <Link className="underline" to={workstationRouteWithQuery("reportingRunDetail", { runId: review.runId })}>Run evidence</Link> }
            ]}
          />}

    </section>
  </>;
}

/** Why retained review evidence could not be shown; each reason names what the operator can do. */
export function describeRetainedReviewFailure(reason: unknown): { title: string; detail: string } {
  if (isApiError(reason) && (reason.status === 401 || reason.status === 403))
    return { title: "Not authorized to read this review evidence",
      detail: "Your reporting permissions do not cover this run's scope. The approval still stands; ask someone with reporting access to inspect it." };
  if (isApiError(reason) && reason.status === 404)
    return { title: "Approved review evidence not found",
      detail: "The server holds no retained review with this identity for this run. Nothing is shown in its place." };
  return { title: "Approved review evidence could not be verified",
    detail: `${reason instanceof Error ? reason.message : "The retained review could not be read."} The receipt on the approval is unchanged; retry, or treat the approval basis as unverified.` };
}

/**
 * The comparison the checker actually reviewed when approving, read back from retained evidence.
 * It is loaded only when asked for and never recomputed: if the evidence cannot be read or verified,
 * this says so rather than showing today's comparison in its place.
 */
export function ApprovedReviewEvidencePanel({ runId, evidence, periodId, snapshotHash }: ReviewScope & { runId: string; evidence: ReportingGovernanceReviewEvidence }) {
  const [state, setState] = useState<{ phase: "loading" } | { phase: "ready"; review: ReportRunReview } | { phase: "failed"; title: string; detail: string }>({ phase: "loading" });
  const [retry, setRetry] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    setState({ phase: "loading" });
    getRetainedReportRunReview(runId, evidence.reviewId, { signal: controller.signal })
      .then((review) => {
        if (controller.signal.aborted) return;
        if (review.reviewId !== evidence.reviewId || !matchesReview(review, runId, evidence.reviewedVersion, periodId, snapshotHash))
          throw new Error("The retained review does not match the approved scope and version.");
        setState({ phase: "ready", review });
      })
      .catch((reason: unknown) => { if (!controller.signal.aborted) setState({ phase: "failed", ...describeRetainedReviewFailure(reason) }); });
    return () => controller.abort();
  }, [runId, evidence.reviewId, evidence.reviewedVersion, periodId, snapshotHash, retry]);
  return <section className="space-y-4 rounded-md border border-border/70 p-3" aria-label="Approved review evidence">
    <div className="space-y-1">
      <h3 className="font-semibold">Review evidence the approval was bound to</h3>
      <p className="text-sm text-muted-foreground">
        Retained when version {evidence.reviewedVersion} was approved and read back by its SHA-256 identity, so later data or policy changes do not alter it.
      </p>
    </div>
    {state.phase === "loading" ? <p role="status">Loading approved review evidence…</p>
      : state.phase === "failed" ? <><StatusBanner tone="warning" role="alert" title={state.title} detail={state.detail} />
        <Button variant="outline" size="sm" onClick={() => setRetry((value) => value + 1)}>Retry approved review evidence</Button></>
      : <ReportReviewEvidence review={state.review} />}
  </section>;
}

function Changes({ title, changes, comparable }: { title: string; changes: ReportReviewChange[]; comparable: boolean }) {
  return <section aria-label={title}><h3 className="font-semibold">{title}</h3>
    {changes.length === 0 ? <p className="text-sm text-muted-foreground">{comparable ? "No changes returned. Check evidence availability above." : "No comparison baseline."}</p>
      : <DenseDataTable<ReportReviewChange>
          rows={changes}
          getRowId={(change) => change.key}
          ariaLabel={title}
          emptyText="No changes returned."
          columns={[
            { id: "field", label: "Field or row", rowHeader: true, className: "whitespace-normal break-words", render: (change) => change.key },
            { id: "previous", label: "Prior", className: "max-w-lg whitespace-normal break-words font-mono", render: (change) => change.previous ?? "Not present" },
            { id: "current", label: "Current", className: "max-w-lg whitespace-normal break-words font-mono", render: (change) => change.current ?? "Not present" }
          ]}
        />}

  </section>;
}

function ReviewAmount({ label, value, currency, basis }: { label: string; value: string | null; currency: string | null; basis: string }) {
  const displayValue = value ?? VALUE_STATE_LABELS.unavailable;
  return <AmountPassportTrigger compact ariaLabel={`Inspect ${label}: ${displayValue}${currency ? ` ${currency}` : ""}`}
    selection={{ label, displayValue, currency, unit: currency ?? "Unit unavailable", origin: "unavailable", basis,
      category: "Retained report comparison", zero: parseExactDecimal(value)?.coefficient === 0n,
      unavailableReason: "An amount-scoped passport reference was not retained for this report comparison. Run and snapshot evidence is available." }}>
    {displayValue}
  </AmountPassportTrigger>;
}

function isMeasuredLine(line: ReportReviewLine): boolean {
  return line.isMeasure ?? [line.previous, line.current, line.delta].some((value) => parseExactDecimal(value) !== null);
}
