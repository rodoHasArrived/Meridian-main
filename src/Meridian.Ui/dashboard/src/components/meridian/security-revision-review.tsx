import { isIdentityReview, SecurityIdentityReview } from "./security-identity-review";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { useCallback, useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { AsOfText } from "@/components/ui/as-of-text";
import { getOperationsContinuityWorkflow, getOperationsContinuityWorkflows } from "@/lib/api";
import { createSecurityImpactPreview } from "@/lib/api/security-impact-preview.api";
import {
  approveSecurityMasterRevision,
  classifyWorkbenchWriteError,
  getSecurityCorrectionWindow,
  publishSecurityMasterRevision,
  submitSecurityMasterRevision,
  updateSecurityField,
  type SecurityCorrectionWindow,
  type SecurityMasterPendingRevision
} from "@/lib/api/security-master-workbench.api";
import type { OperationsContinuityWorkflow, OperationsContinuityWorkflowSummary } from "@/types";
import { SecurityCorrectionWindowNotice } from "./security-correction-window";
import { SecurityImpactPreview } from "./security-impact-preview";
import { buildWorkbenchErrorBanner, readSecurityPublication, type SecurityPublication } from "./security-passport-editor.view-model";
import { SecurityPublicationNotice } from "./security-publication-notice";

/** Reserved path of a proposed new security, which has no record, history or downstream impact yet. */
export const SECURITY_CREATION_PATH = "security.create";

export function isCreationRevision(revision: Pick<SecurityMasterPendingRevision, "fieldPath">): boolean {
  return revision.fieldPath?.trim().toLowerCase() === SECURITY_CREATION_PATH;
}

/** Injectable client so the panel can be tested without the network. */
export interface SecurityRevisionReviewService {
  listWorkflows: () => Promise<OperationsContinuityWorkflowSummary[]>;
  getWorkflow: (workflowId: string) => Promise<OperationsContinuityWorkflow>;
  getWindow: typeof getSecurityCorrectionWindow;
  createImpact: typeof createSecurityImpactPreview;
  submit: typeof submitSecurityMasterRevision;
  approve: typeof approveSecurityMasterRevision;
  publish: typeof publishSecurityMasterRevision;
  updateField: typeof updateSecurityField;
}

const defaultService: SecurityRevisionReviewService = {
  listWorkflows: () => getOperationsContinuityWorkflows({}, { allowDevelopmentFallback: false, requireCompleteResponse: true }),
  getWorkflow: (workflowId) => getOperationsContinuityWorkflow(workflowId, { allowDevelopmentFallback: false }),
  getWindow: getSecurityCorrectionWindow,
  createImpact: createSecurityImpactPreview,
  submit: submitSecurityMasterRevision,
  approve: approveSecurityMasterRevision,
  publish: publishSecurityMasterRevision,
  updateField: updateSecurityField
};

export interface SecurityRevisionReviewProps {
  revision: SecurityMasterPendingRevision;
  service?: Partial<SecurityRevisionReviewService>;
  /** The revision moved, or a follow-on draft was staged: the caller re-reads the inbox. */
  onChanged?: () => void;
  onPublished?: () => void;
  onClose?: () => void;
}

/**
 * One governed revision, taken from draft to publication (Security Master Priority 2). It works from the
 * revision alone, so a proposed new security can be reviewed before any record exists. The approval
 * workflow, its version and its report pack are read from the server rather than typed, and the server
 * still decides who may submit, approve and publish.
 */
export function SecurityRevisionReview(props: SecurityRevisionReviewProps) {
  // A revision that moved on is a different review: nothing inspected or acknowledged carries over.
  return <RevisionReview key={`${props.revision.securityId}:${props.revision.revisionId}:${props.revision.state}`} {...props} />;
}

function RevisionReview({ revision, service, onChanged, onPublished, onClose }: SecurityRevisionReviewProps) {
  const [client] = useState<SecurityRevisionReviewService>(() => ({ ...defaultService, ...service }));
  const creation = isCreationRevision(revision);
  const identity = isIdentityReview(revision);
  const { securityId, revisionId, state } = revision;
  const [workflows, setWorkflows] = useState<OperationsContinuityWorkflowSummary[] | null>(null);
  const [workflowId, setWorkflowId] = useState(revision.workflowId ?? "");
  const [workflow, setWorkflow] = useState<OperationsContinuityWorkflow | null>(null);
  const [correction, setCorrection] = useState<SecurityCorrectionWindow | null>(null);
  const [windowSeen, setWindowSeen] = useState(false);
  const [reviewer, setReviewer] = useState("");
  const [rationale, setRationale] = useState("");
  const [draftReceiptId, setReceiptId] = useState<string | null>(state === "Approved" ? (revision.impactReceiptId ?? null) : null);
  const [inspectedReceiptId, setInspectedReceiptId] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [published, setPublished] = useState<SecurityPublication | null>(null);
  const [carried, setCarried] = useState(false);

  const fail = useCallback((cause: unknown) => {
    const banner = buildWorkbenchErrorBanner(classifyWorkbenchWriteError(cause));
    setError(`${banner.title}. ${banner.message}`);
  }, []);

  useEffect(() => {
    if (state !== "Draft") return;
    let cancelled = false;
    client.listWorkflows()
      .then((rows) => { if (!cancelled) setWorkflows(rows.filter((row) => row.ledgerBookId)); })
      .catch((cause: unknown) => { if (!cancelled) fail(cause); });
    return () => { cancelled = true; };
  }, [client, state, fail]);

  useEffect(() => {
    setWorkflow(null);
    if (!workflowId) return;
    let cancelled = false;
    client.getWorkflow(workflowId)
      .then((detail) => { if (!cancelled) setWorkflow(detail); })
      .catch((cause: unknown) => { if (!cancelled) fail(cause); });
    return () => { cancelled = true; };
  }, [client, workflowId, fail]);

  const readWindow = useCallback(async () => {
    if (creation) return;
    setWindowSeen(false);
    setCorrection(null);
    setCorrection(await client.getWindow(securityId, revisionId));
  }, [client, creation, securityId, revisionId]);

  useEffect(() => {
    let cancelled = false;
    readWindow().catch((cause: unknown) => { if (!cancelled) fail(cause); });
    return () => { cancelled = true; };
  }, [readWindow, fail]);

  async function run(work: () => Promise<void>) {
    setBusy(true);
    setError(null);
    try {
      await work();
    } catch (cause: unknown) {
      fail(cause);
      // The end date may have moved since it was shown; show the current one to acknowledge.
      await readWindow().catch(() => undefined);
    } finally {
      setBusy(false);
    }
  }

  // The gate decision can outlive an interrupted revision transaction. A fresh receipt would
  // have a different digest, so only inspect the one retained in this bound approval.
  const recovering = state === "Submitted" && workflow?.approvalState === "Approved";
  const decision = recovering && workflow.workflowId === revision.workflowId && workflow.purpose === "SecurityMasterRevision"
    && workflow.subjectRevisionId === revisionId ? workflow.approvals?.at(-1) : null;
  const recorded = decision?.status === "Approved" && decision.reviewer ? decision : null;
  const receiptId = recovering
    ? recorded?.rationale?.trimEnd().match(/\[security-master-impact:([a-f0-9]{64})\]$/)?.[1] ?? null
    : draftReceiptId;
  const reportPackId = `security-master-revision:${revisionId}`;
  const windowReady = creation || (correction !== null && (correction.governsUntil === null || windowSeen));
  const inspected = receiptId !== null && receiptId === inspectedReceiptId;
  const impactReady = creation || inspected;
  const acknowledgement = correction?.governsUntil ? { acknowledgedGovernsUntil: correction.governsUntil } : {};
  const impact = !creation && receiptId ? { impactReceiptId: receiptId } : {};
  const separation = workflow?.approverSeparation;

  function blocker(): string | null {
    if (busy) return "An action is in progress.";
    if (state === "Draft") {
      if (!workflowId) return "Choose an accounting period and book.";
      if (!workflow || workflow.workflowId !== workflowId) return "Loading the approval workflow.";
      if (workflow.purpose === "SecurityMasterRevision") return "Select an accounting close for this draft.";
      return reviewer.trim() ? null : "Name an independent reviewer.";
    }
    if (!windowReady) return correction ? "Confirm that you have seen the end date." : "Loading how long the correction applies.";
    if (state === "Submitted") {
      if (!workflow || workflow.workflowId !== workflowId) return "Loading the approval workflow.";
      if (recovering && (!recorded || (!creation && !receiptId))) return "The approval does not identify a verified decision for this revision.";
      if (separation && !separation.canDecide) return separation.reason ?? "You cannot approve this revision.";
      if (!impactReady) return "Create and inspect the current impact evidence.";
      return recovering || rationale.trim() ? null : "Enter the approval rationale.";
    }
    return !creation && receiptId !== null && !inspected ? "Inspect the approved impact evidence." : null;
  }

  function advance() {
    void run(async () => {
      if (state === "Draft" && workflow) {
        await client.submit(securityId, {
          revisionId, workflowId, expectedWorkflowVersion: workflow.version, reviewer: reviewer.trim(),
          reportPackId, fundProfileId: revision.fundProfileId
        });
      } else if (state === "Submitted" && workflow) {
        await client.approve(securityId, {
          revisionId, workflowId, expectedWorkflowVersion: workflow.version,
          rationale: recovering ? "Reconcile the retained approval." : rationale.trim(),
          reportPackId, ...impact, ...acknowledgement
        });
      } else {
        const result = await client.publish(securityId, { revisionId, ...impact, ...acknowledgement });
        setPublished(readSecurityPublication(result, securityId, revisionId));
        onPublished?.();
      }
      onChanged?.();
    });
  }

  function carryForward(until: string) {
    void run(async () => {
      await client.updateField(securityId, {
        expectedVersion: published!.version,
        fieldPath: revision.fieldPath!,
        newValue: revision.fieldValue,
        effectiveFrom: until,
        justification: `Carries the value of revision ${revisionId} past its end date. ${revision.justification ?? ""}`.trim(),
        fundProfileId: revision.fundProfileId
      });
      setCarried(true);
      onChanged?.();
    });
  }

  const reason = blocker();
  const action = recovering ? "Complete recorded approval" : state === "Draft" ? "Submit for approval" : state === "Submitted" ? "Approve" : "Publish";
  const until = correction?.governsUntil ?? null;

  return (
    <section aria-label="Revision review" className="space-y-3 rounded-md border border-border p-3 text-sm">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div>
          <h3 className="font-semibold">{revision.proposedSummary ?? (identity ? "Review identity proposal" : `${revision.fieldPath ?? "Change"}: ${revision.fieldValue ?? "cleared"}`)}</h3>
          <p className="text-muted-foreground">
            {published ? "Published" : state} · drafted by {revision.draftedBy ?? revision.actor}
            {revision.fieldPath !== "security.lifecycle" && revision.effectiveFrom ? <> · effective <AsOfText value={revision.effectiveFrom} /></> : null}
          </p>
          {revision.justification ? <p>{revision.justification}</p> : null}
        </div>
        {onClose ? <Button size="sm" variant="ghost" onClick={onClose}>Close review</Button> : null}
      </div>

      {identity && <SecurityIdentityReview revision={revision} />}
      {creation ? (
        <details><summary>Inspect every proposed term</summary>
          <pre aria-label="Proposed security" className="max-h-64 overflow-auto text-xs">{formatDocument(revision.fieldValue)}</pre>
        </details>
      ) : null}

      <SecurityCorrectionWindowNotice correction={correction} seen={windowSeen}
        onSeenChange={published || state === "Draft" ? undefined : setWindowSeen} />

      {error ? <p role="alert" className="text-danger">{error}</p> : null}

      {published ? (
        <div className="space-y-2">
          <SecurityPublicationNotice publication={published} />
          {until && !carried ? (
            <Button size="sm" variant="outline" disabled={busy} onClick={() => carryForward(until)}>Carry the value forward as a new draft</Button>
          ) : null}
          {carried ? <p role="status">A follow-on draft is in the inbox. It needs its own review.</p> : null}
        </div>
      ) : (
        <>
          {state === "Draft" ? (
            <fieldset disabled={busy} className="grid min-w-0 gap-3 sm:grid-cols-2">
              <label className="min-w-0 space-y-1">
                <span className="text-muted-foreground">Accounting workflow</span>
                <Select aria-label="Accounting workflow" className="h-9 w-full text-sm" value={workflowId} onChange={(event) => setWorkflowId(event.target.value)}>
                  <option value="">{workflows === null ? "Loading workflows…" : workflows.length === 0 ? "No close with a book" : "Choose a workflow…"}</option>
                  {(workflows ?? []).map((row) => (
                    <option key={row.workflowId} value={row.workflowId}>{row.brokerSource} · {row.status} · Book {row.ledgerBookId} · Period {row.periodId}</option>
                  ))}
                </Select>
              </label>
              <label className="space-y-1">
                <span className="text-muted-foreground">Independent reviewer</span>
                <Input aria-label="Independent reviewer" value={reviewer} onChange={(event) => setReviewer(event.target.value)} />
              </label>
              {workflow && workflow.workflowId === workflowId && (
                <dl aria-label="Selected accounting scope" className="grid gap-2 sm:col-span-2 lg:grid-cols-3">
                  {[
                    ["Account", workflow.closeSubject?.accountName, workflow.fundAccountId],
                    ["Book", workflow.closeSubject?.bookName, workflow.ledgerBookId],
                    ["Period", workflow.closeSubject?.periodLabel, workflow.periodId]
                  ].map(([label, name, id]) => (
                    <div key={label}>
                      <dt className="text-muted-foreground">{label}</dt>
                      {name && <dd>{name}</dd>}
                      <dd className="break-all font-mono text-xs">{id || VALUE_STATE_LABELS.unavailable}</dd>
                    </div>
                  ))}
                </dl>
              )}
              <p className="text-muted-foreground sm:col-span-2">This draft gets its own approval. The selected accounting close stays unchanged.</p>
            </fieldset>
          ) : null}

          {recovering && recorded && <p role="status">
            {recorded.reviewer} already approved this revision. Check the retained decision before completing the interrupted update.
          </p>}
          {state === "Submitted" && !recovering && !creation ? (
            <Button size="sm" variant="outline" disabled={busy} onClick={() => void run(async () => {
              // Retire the old preview before requesting a replacement, including on a failed refresh.
              setReceiptId(null);
              setInspectedReceiptId(null);
              const today = new Date().toISOString().slice(0, 10);
              const receipt = await client.createImpact(securityId, revisionId, `${today}T00:00:00Z`, revision.fundProfileId ?? undefined);
              setReceiptId(receipt.contentSha256);
            })}>{receiptId ? "Refresh impact evidence" : "Create impact evidence"}</Button>
          ) : null}
          {receiptId && !creation ? (
            <SecurityImpactPreview key={receiptId} receiptId={receiptId} expectedSecurityId={securityId}
              expectedRevisionId={revisionId} expectedFundProfileId={revision.fundProfileId}
              boundReceiptId={recovering ? receiptId : state === "Approved" ? revision.impactReceiptId : null}
              onInspected={receipt => setInspectedReceiptId(receipt.contentSha256)} />
          ) : null}

          {state === "Submitted" && !recovering ? (
            <label className="block space-y-1">
              <span className="text-muted-foreground">Approval rationale</span>
              <Input aria-label="Approval rationale" value={rationale} onChange={(event) => setRationale(event.target.value)} />
            </label>
          ) : null}

          <div className="space-y-1">
            <Button disabled={reason !== null} onClick={advance}>{action}</Button>
            {reason ? <p className="text-xs text-muted-foreground">{reason}</p> : null}
          </div>
        </>
      )}
    </section>
  );
}

function formatDocument(value: string | null): string {
  try {
    return JSON.stringify(JSON.parse(value ?? ""), null, 2);
  } catch {
    return value ?? VALUE_STATE_LABELS.unavailable;
  }
}
