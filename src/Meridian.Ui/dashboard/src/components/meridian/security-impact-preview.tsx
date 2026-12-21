import { useEffect, useRef, useState } from "react";
import { SecurityResearchLineage } from "@/components/meridian/security-research-lineage";
import { SecurityCashFlowDiff } from "@/components/meridian/security-cash-flow-diff";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { TimeText } from "@/components/ui/time-text";
import { getSecurityImpactPreview, type SecurityImpactPreviewReceipt, type SecurityImpactProjection } from "@/lib/api/security-impact-preview.api";
import { formatCount, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { isOpaqueIdentifier } from "@/lib/identifiers";
import { impactValueText, matchesImpactInstant } from "@/lib/security-impact-evidence";
import { SecurityImpactReview } from "./security-impact-review";

interface PreviewProps {
  receiptId: string;
  onInspected?: (receipt: SecurityImpactPreviewReceipt) => void;
  expectedSecurityId?: string;
  expectedRevisionId?: string;
  expectedCanonicalVersion?: number;
  expectedFundProfileId?: string;
  expectedAsOf?: string;
  onReadingChange?: (busy: boolean) => void;
}

export function SecurityImpactPreview(props: PreviewProps) {
  // Drop the previous evidence and its filters before rendering under a different review scope.
  const key = [props.receiptId, props.expectedSecurityId, props.expectedRevisionId, props.expectedCanonicalVersion, props.expectedFundProfileId, props.expectedAsOf];
  return <RetainedImpact key={JSON.stringify(key)} {...props} />;
}

function RetainedImpact({ receiptId, onInspected, expectedSecurityId, expectedRevisionId,
  expectedCanonicalVersion, expectedFundProfileId, expectedAsOf, onReadingChange }: PreviewProps) {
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
        (expectedFundProfileId !== undefined && value.fundProfileId !== expectedFundProfileId) ||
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
    if (receipt && receipt.books.completeness !== "Unavailable") inspected.current?.(receipt);
  }, [receipt]);
  if (error) return <p role="alert">{error}</p>;
  if (!receipt) return <p role="status">Loading retained impact evidence…</p>;
  const issues = [...receipt.books.issues, ...receipt.reports.issues, ...receipt.issues];
  return <section aria-label="Retained edit impact" className="min-w-0 space-y-4 rounded border border-border p-3 text-sm">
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
    {receipt.books.completeness === "Unavailable" && <p role="alert" className="text-danger">
      Approval requires ledger book coverage. Restore the lookup and refresh the impact preview before review.
    </p>}
    <SecurityImpactReview receipt={receipt} />
    {issues.length > 0 && <ul aria-label="Coverage and calculation limitations" className="list-inside list-disc space-y-1">
      {issues.map((issue, index) => <li key={`${issue.code}:${index}`} className="break-words">{issue.reason}</li>)}
    </ul>}
    <SecurityResearchLineage key={receipt.contentSha256} receipt={receipt} />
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
  </section>;
}
function Projection({ label, value }: { label: string; value: SecurityImpactProjection | null }) {
  const reason = value?.projection.blockedReason || value?.projection.blocker?.message;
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
