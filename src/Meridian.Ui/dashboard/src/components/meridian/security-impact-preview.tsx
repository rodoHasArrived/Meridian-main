import { useEffect, useRef, useState } from "react";
import { SecurityResearchLineage } from "@/components/meridian/security-research-lineage";
import { SecurityCashFlowDiff } from "@/components/meridian/security-cash-flow-diff";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { getImpactReportReferences, type SecurityImpactReportReferences, getSecurityImpactPreview, type SecurityImpactPreviewReceipt, type SecurityImpactProjection } from "@/lib/api/security-impact-preview.api";
import { TimeText } from "@/components/ui/time-text";
import { formatCount, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { isOpaqueIdentifier } from "@/lib/identifiers";
import { impactValueText, matchesImpactInstant } from "@/lib/security-impact-evidence";
import { SecurityReviewedRevisionUsage } from "./security-revision-usage-panel";
import { SecurityImpactReview } from "./security-impact-review";

interface PreviewProps {
  receiptId: string;
  onInspected?: (receipt: SecurityImpactPreviewReceipt) => void;
  expectedSecurityId?: string;
  expectedRevisionId?: string;
  expectedCanonicalVersion?: number;
  expectedFundProfileId?: string | null;
  /** Digest retained with an approval or a frozen batch on the server. */
  boundReceiptId?: string | null;
  expectedAsOf?: string;
  showReviewedUsage?: boolean;
  onReadingChange?: (busy: boolean) => void;
}

export function SecurityImpactPreview(props: PreviewProps) {
  // Drop the previous evidence and its filters before rendering under a different review scope.
  const key = [props.receiptId, props.expectedSecurityId, props.expectedRevisionId, props.expectedCanonicalVersion, props.expectedFundProfileId,
    props.expectedAsOf, props.boundReceiptId, Boolean(props.onInspected)];
  return <RetainedImpact key={JSON.stringify(key)} {...props} />;
}

function RetainedImpact({ receiptId, onInspected, expectedSecurityId, expectedRevisionId,
  expectedCanonicalVersion, expectedFundProfileId, expectedAsOf, boundReceiptId, showReviewedUsage, onReadingChange }: PreviewProps) {
  const review = Boolean(onInspected && (expectedSecurityId || expectedRevisionId || expectedFundProfileId !== undefined));
  const hasFund = Boolean(expectedFundProfileId?.trim());
  // Only the original server binding can authorize a legacy receipt without a retained fund.
  const bound = Boolean(hasFund && expectedSecurityId && expectedRevisionId && boundReceiptId === receiptId);
  const inspected = useRef(onInspected);
  inspected.current = onInspected;
  const [receipt, setReceipt] = useState<SecurityImpactPreviewReceipt | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    onReadingChange?.(true);
    getSecurityImpactPreview(receiptId, controller.signal).then(value => {
      if (controller.signal.aborted) return;
      if (value.contentSha256 !== receiptId ||
        (expectedSecurityId && value.securityId.toLowerCase() !== expectedSecurityId.toLowerCase()) ||
        (expectedRevisionId && value.revisionId.toLowerCase() !== expectedRevisionId.toLowerCase()) ||
        (expectedFundProfileId !== undefined && value.fundProfileId != null && value.fundProfileId !== expectedFundProfileId) ||
        (expectedAsOf !== undefined && !matchesImpactInstant(value.asOf, expectedAsOf)) ||
        (expectedCanonicalVersion !== undefined && value.canonicalVersion !== expectedCanonicalVersion)) {
        setError("The retained impact evidence does not match this correction.");
        return;
      }
      setReceipt(value);
    }).catch(() => { if (!controller.signal.aborted) setError("Impact evidence could not be loaded. Approval requires current evidence."); })
      .finally(() => { if (!controller.signal.aborted) onReadingChange?.(false); });
    return () => { controller.abort(); onReadingChange?.(false); };
  }, [receiptId, expectedSecurityId, expectedRevisionId, expectedCanonicalVersion, expectedFundProfileId, expectedAsOf, onReadingChange]);
  useEffect(() => {
    if (!receipt || receipt.books.completeness === "Unavailable") return;
    if (review && (!hasFund || (receipt.fundProfileId == null && !bound))) return;
    inspected.current?.(receipt);
  }, [receipt, review, hasFund, bound]);
  if (error) return <p role="alert">{error}</p>;
  if (!receipt || receipt.contentSha256 !== receiptId) return <p role="status">Loading retained impact evidence…</p>;
  const issues = [...receipt.books.issues, ...receipt.reports.issues, ...receipt.issues];
  return <>
  <section aria-label="Retained edit impact" className="min-w-0 space-y-4 rounded border border-border p-3 text-sm">
    <div className="space-y-1">
      <h3 className="font-semibold">Retained correction impact</h3>
      <p>
        Canonical version {formatCount(receipt.canonicalVersion)} · Projection as of{" "}
        <TimeText value={receipt.asOf} precision="second" fallback={VALUE_STATE_LABELS.unavailable} title={receipt.asOf} /> · Captured{" "}
        <TimeText value={receipt.capturedAt} precision="second" fallback={VALUE_STATE_LABELS.unavailable} title={receipt.capturedAt} />
      </p>
      {receipt.proposedTerms?.effectiveFrom && <p>Proposed terms effective from {receipt.proposedTerms.effectiveFrom}</p>}
      <p>Retained fund profile: {isOpaqueIdentifier(receipt.fundProfileId) ? "See evidence identity" : receipt.fundProfileId ?? "Unavailable in this legacy receipt"}.</p>
    </div>
    {review && !hasFund && <p role="status">This receipt is read-only. A named fund is required to complete the review.</p>}
    {review && hasFund && receipt.fundProfileId == null && (
      <p role="status">{bound
        ? "This older receipt is linked to the retained revision. The server checks the revision’s fund before applying a decision."
        : "This older receipt is read-only. Refresh the impact evidence to verify the fund before approving."}</p>
    )}
    {receipt.books.completeness === "Unavailable" && <p role="alert" className="text-danger">
      Approval requires ledger book coverage. Restore the lookup and refresh the impact preview before review.
    </p>}
    <p className="font-medium">Accounting owns restatement decisions. This preview changes no reports or postings.</p>
    <SecurityImpactReview receipt={receipt} />
    <ImpactEvidence key={receipt.contentSha256} receipt={receipt} />
    {issues.length > 0 && <ul aria-label="Coverage and calculation limitations" className="list-inside list-disc space-y-1">
      {issues.map((issue, index) => <li key={`${issue.code}:${index}`} className="break-words">{issue.reason}</li>)}
    </ul>}
    <SecurityResearchLineage key={`lineage:${receipt.contentSha256}`} receipt={receipt} />
    <p className="border-t border-border pt-3">Projected cash flows use retained terms and inputs. Actual receipts, settlement and ledger postings remain unverified.</p>
    <SecurityCashFlowDiff receiptId={receipt.contentSha256} />
    <div className="grid gap-3 sm:grid-cols-2"><Projection label="Before" value={receipt.before} /><Projection label="Proposed" value={receipt.after} /></div>
    <p>If publication reports stale evidence after approval, create a fresh governed draft and approval workflow. The existing approval and receipt remain retained.</p>
    <TechnicalDetails label="Retained evidence identity" contentClassName="space-y-1 break-all font-mono text-xs">
      <p>Security {receipt.securityId} · revision {receipt.revisionId}</p>
      {receipt.fundProfileId && <p>Fund profile {receipt.fundProfileId}</p>}
      <p>Receipt {receipt.contentSha256}</p>
      <p>Dependencies {receipt.dependencyFingerprint}</p>
      {receipt.before?.contentSha256 && <p>Before calculation {receipt.before.contentSha256}</p>}
      {receipt.after?.contentSha256 && <p>Proposed calculation {receipt.after.contentSha256}</p>}
      {issues.map((issue, index) => <p key={index}>{issue.code} · {issue.reason}</p>)}
    </TechnicalDetails>
  </section>
  {showReviewedUsage && !onInspected && expectedSecurityId && expectedRevisionId && expectedCanonicalVersion === receipt.canonicalVersion &&
    <SecurityReviewedRevisionUsage securityId={receipt.securityId} version={receipt.canonicalVersion} />}
  </>;
}

function projectionGap(value: SecurityImpactProjection | null) {
  const projection = value?.projection;
  if (projection?.blockedReason) return projection.blockedReason;
  if (projection?.blocker) return projection.blocker.reason || projection.blocker.message || "Calculation blocked.";
  return projection?.schedule?.length ? null : "No retained payments available. The difference is unknown.";
}

function Projection({ label, value }: { label: string; value: SecurityImpactProjection | null }) {
  const reason = projectionGap(value);
  return <section className="min-w-0 space-y-1" aria-label={`${label} cash flows`}><h4 className="font-semibold">{label} cash flows</h4>
    {!value || reason ? <p>{reason ?? "No projection available. The change is unknown."}</p> : <>
      <p>{pluralizeCount(value.projection.schedule.length, "scheduled entry", { plural: "scheduled entries", localizeCount: true })}
        {value.projection.isNormalizedPer100 && " per 100 units"} · {value.modelVersion} · Currency · {value.security?.currency ?? VALUE_STATE_LABELS.unavailable}</p>
      <TechnicalDetails label={`Inspect ${label.toLowerCase()} scheduled values`}>
        <pre tabIndex={0} aria-label={`${label} projected schedule`} className="max-h-64 overflow-auto">
          {impactValueText(value.projection.schedule) ?? "Exact scheduled values are unavailable in this browser."}
        </pre>
      </TechnicalDetails>
    </>}
  </section>;
}

function ImpactEvidence({ receipt }: { receipt: SecurityImpactPreviewReceipt }) {
  const [current, setCurrent] = useState<SecurityImpactReportReferences | null>(null);
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    if (!receipt.fundProfileId) return;
    const controller = new AbortController();
    getImpactReportReferences(receipt.contentSha256, controller.signal).then(result => {
      if (!controller.signal.aborted) setCurrent(result);
    }).catch(() => { if (!controller.signal.aborted) setFailed(true); });
    return () => controller.abort();
  }, [receipt.contentSha256, receipt.fundProfileId]);
  const { reports, books } = receipt;
  const ids = Array.isArray(reports.runIds) ? reports.runIds : [];
  const usable = reports.completeness === "Complete" || reports.completeness === "Partial";
  const references = new Set(usable ? ids.filter(id => typeof id === "string" && id.trim()) : []);
  const uncertain = reports.completeness !== "Complete" || !Array.isArray(reports.runIds)
    || references.size !== ids.length || reports.issues.length > 0;
  const issues = [...books.issues, ...reports.issues, ...receipt.issues];
  return <>
    <section aria-label="Known affected report references" className="space-y-1">
      <h4 className="font-semibold">Known affected report references</h4>
      <p>Released reports: {reports.completeness}. A reference identifies a dependent run. Its values may be unchanged.</p>
      {references.size > 0 ? <ul>{Array.from(references, id =>
        <li className="break-all" key={id}>Run <code>{id}</code></li>)}</ul>
        : <p>{uncertain ? "No verified run references available." : "No matching released runs in the checked scope."}</p>}
      {current && current.lines.length > 0 && <>
        <p className="font-medium">Current report lines in {receipt.fundProfileId} · Checked separately from retained runs</p>
        <ul>{current.lines.map((line, index) => <li className="break-all" key={index}>
          {line.period} · Report <code>{line.reportId}</code> v{line.version} · {line.lineKey} · Evidence <code>{line.evidenceId}</code>
        </li>)}</ul>
      </>}
      {!current && !failed && receipt.fundProfileId && <p role="status">Checking current report lines…</p>}
    </section>
    <section aria-label="Unknown impact" className="space-y-1 rounded border border-border p-3">
      <h4 className="font-semibold">Unknown impact</h4>
      <ul className="list-disc space-y-1 pl-5">
        {!receipt.fundProfileId && <li>Current report lines require a retained fund profile.</li>}
        {failed && <li>Current report lines could not be verified. Reporting access is required.</li>}
        {current?.unknownImpact.map(gap => <li key={gap}>{gap}</li>)}
        {uncertain && <li>Released report coverage is incomplete. Check the current report lines.</li>}
        {books.completeness !== "Complete" && <li>Additional books and accounting periods may be affected.</li>}
        {!issues.some(issue => issue.code === "LotImpactUnverified") && <li>Exact live lot and cross-fund exposure is unverified.</li>}
        {(projectionGap(receipt.before) || projectionGap(receipt.after)) &&
          <li>Contractual cash-flow differences cannot be established from both schedules.</li>}
        {issues.map((issue, index) => <li key={index}><strong>{issue.code}</strong> {issue.reason}</li>)}
      </ul>
    </section>
  </>;
}
