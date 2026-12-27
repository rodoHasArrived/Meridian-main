import { useEffect, useRef, useState } from "react";
import { SecurityResearchLineage } from "@/components/meridian/security-research-lineage";
import { SecurityCashFlowDiff } from "@/components/meridian/security-cash-flow-diff";
import { getImpactReportReferences, type SecurityImpactReportReferences, getSecurityImpactPreview, type SecurityImpactPreviewReceipt, type SecurityImpactProjection } from "@/lib/api/security-impact-preview.api";
import { TimeText } from "@/components/ui/time-text";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { AsOfText } from "@/components/ui/as-of-text";

export function SecurityImpactPreview({ receiptId, onInspected, expectedSecurityId, expectedRevisionId,
  expectedCanonicalVersion, expectedFundProfileId, boundReceiptId }: {
  receiptId: string;
  onInspected?: (receipt: SecurityImpactPreviewReceipt) => void;
  expectedSecurityId?: string;
  expectedRevisionId?: string;
  expectedCanonicalVersion?: number;
  expectedFundProfileId?: string | null;
  /** Immutable digest from the server's approval or frozen batch, independent of a new preview. */
  boundReceiptId?: string | null;
}) {
  // The retained lookup authorizes the revision owner. Older receipts omit a separate fund
  // field. Only a server-bound receipt with matching revision and security can resume a decision.
  const review = Boolean(onInspected && (expectedSecurityId || expectedRevisionId || expectedFundProfileId !== undefined));
  const hasFund = Boolean(expectedFundProfileId?.trim());
  const bound = Boolean(hasFund && expectedSecurityId && expectedRevisionId && boundReceiptId === receiptId);
  const inspected = useRef(onInspected);
  inspected.current = onInspected;
  const [receipt, setReceipt] = useState<SecurityImpactPreviewReceipt | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    setReceipt(null); setError(null);
    getSecurityImpactPreview(receiptId, controller.signal).then(value => {
      if (controller.signal.aborted) return;
      if (value.contentSha256 !== receiptId ||
        (expectedFundProfileId !== undefined && value.fundProfileId != null && value.fundProfileId !== expectedFundProfileId) ||
        (expectedSecurityId && value.securityId.toLowerCase() !== expectedSecurityId.toLowerCase()) ||
        (expectedRevisionId && value.revisionId.toLowerCase() !== expectedRevisionId.toLowerCase()) ||
        (expectedCanonicalVersion !== undefined && value.canonicalVersion !== expectedCanonicalVersion)) {
        setError("The retained impact evidence does not match this correction.");
        return;
      }
      setReceipt(value);
      if (review && (!hasFund || (value.fundProfileId == null && !bound))) return;
      inspected.current?.(value);
    }).catch(() => { if (!controller.signal.aborted) setError("Impact evidence could not be loaded. Approval requires current evidence."); });
    return () => controller.abort();
  }, [receiptId, expectedSecurityId, expectedRevisionId, expectedCanonicalVersion, expectedFundProfileId, review, hasFund, bound]);
  if (error) return <p role="alert">{error}</p>;
  if (!receipt || receipt.contentSha256 !== receiptId) return <p role="status">Loading retained impact evidence…</p>;
  return <section key={receipt.contentSha256} aria-label="Retained edit impact" className="space-y-3 rounded border p-3 text-sm">
    <p>Canonical version {receipt.canonicalVersion} · Economic date <AsOfText value={receipt.asOf} /> · Captured <TimeText value={receipt.capturedAt} precision="second" /></p>
    <p>Retained fund profile: {receipt.fundProfileId ?? "Unavailable in this legacy receipt"}.</p>
    {review && !hasFund && <p role="status">This receipt is read-only. A named fund is required to complete the review.</p>}
    {review && hasFund && receipt.fundProfileId == null && (
      <p role="status">{bound
        ? "This older receipt is linked to the retained revision. The server checks the revision’s fund before applying a decision."
        : "This older receipt is read-only. Refresh the impact evidence to verify the fund before approving."}</p>
    )}
    <p className="font-medium">Accounting owns restatement decisions. This preview changes no reports or postings.</p>
    <p>Books: {receipt.books.completeness}. {receipt.books.basis}</p>
    <p>{receipt.books.bookIds.length} candidate {receipt.books.bookIds.length === 1 ? "book" : "books"}.</p>
    <div><p>Potentially affected retained periods</p><DenseDataTable
      ariaLabel="Potentially affected retained periods"
      emptyText="No affected retained periods"
      maxVisibleRows={null}
      rows={receipt.periods}
      getRowId={period => `${period.bookId}:${period.periodId}`}
      columns={[
        { id: "book", label: "Book", render: period => period.bookId },
        { id: "period", label: "Period", render: period => <>{period.startDate}–{period.endDate}</> },
        { id: "status", label: "Status", render: period => period.status },
        { id: "version", label: "Version", render: period => period.version }
      ]}
    /></div>
    <ImpactEvidence receipt={receipt} />
    <details><summary>Inspect previous and proposed contractual terms</summary>
      {receipt.previousTerms && receipt.proposedTerms ? <div className="grid grid-cols-2 gap-3">
        <pre aria-label="Previous terms" className="max-h-64 overflow-auto">{JSON.stringify(receipt.previousTerms.assetSpecificTerms, null, 2)}</pre>
        <pre aria-label="Proposed terms" className="max-h-64 overflow-auto">{JSON.stringify(receipt.proposedTerms.assetSpecificTerms, null, 2)}</pre>
      </div> : <p>Full contractual term evidence is unavailable.</p>}
    </details>
    <SecurityResearchLineage receipt={receipt} />
    <SecurityCashFlowDiff receiptId={receipt.contentSha256} />
    <div className="grid grid-cols-2 gap-3"><Projection label="Before" value={receipt.before} /><Projection label="Proposed" value={receipt.after} /></div>
    <p>If publication reports stale evidence after approval, create a fresh governed draft and approval workflow. The existing approval and receipt remain retained.</p>
    <details><summary>Retained evidence identity</summary><p className="break-all">Receipt {receipt.contentSha256}</p><p className="break-all">Dependencies {receipt.dependencyFingerprint}</p></details>
  </section>;
}

function projectionGap(value: SecurityImpactProjection | null) {
  const projection = value?.projection;
  if (projection?.blockedReason) return projection.blockedReason;
  if (projection?.blocker) return projection.blocker.reason || projection.blocker.message || "Calculation blocked.";
  return projection?.schedule?.length ? null : "No retained payments available. The difference is unknown.";
}

function Projection({ label, value }: { label: string; value: SecurityImpactProjection | null }) {
  const reason = projectionGap(value);
  return <section aria-label={`${label} cash flows`}><h4>{label} cash flows</h4>
    {!value || reason ? <p>{reason ?? "Unavailable; no zero delta is implied."}</p> : <><p>{value.projection.schedule.length} scheduled entries · {value.modelVersion}</p><details><summary>Inspect scheduled values</summary><pre className="max-h-64 overflow-auto">{JSON.stringify(value.projection.schedule, null, 2)}</pre></details></>}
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
        {uncertain && <li>Released report coverage is incomplete, so a zero-impact conclusion is unavailable.</li>}
        {books.completeness !== "Complete" && <li>Additional books and accounting periods may be affected.</li>}
        {!issues.some(issue => issue.code === "LotImpactUnverified") && <li>Exact live lot and cross-fund exposure is unverified.</li>}
        {(projectionGap(receipt.before) || projectionGap(receipt.after)) &&
          <li>Contractual cash-flow differences cannot be established from both schedules.</li>}
        {issues.map((issue, index) => <li key={index}><strong>{issue.code}</strong> {issue.reason}</li>)}
      </ul>
    </section>
  </>;
}
