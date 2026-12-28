import { VALUE_STATE_LABELS } from "@/lib/format";
import { useEffect, useEffectEvent, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { describeApiError, isApiError } from "@/lib/api-errors";
import { getOperationsContinuityWorkflows } from "@/lib/api/operations-continuity.api";
import {
  decideImportBatch, getImportBatch, isBatchId, stageImportBatch,
  type ImportBatchAction, type ImportReview, type SecurityImportFile, type SecurityImportPlan
} from "@/lib/api/security-import.api";
import type { OperationsContinuityWorkflowSummary } from "@/types";

type Props = {
  file?: SecurityImportFile;
  eligibleRows: number[];
  initialId?: string;
  disabled: boolean;
  start: (busy: boolean) => void;
  reserve: () => void;
  staged: (plan: SecurityImportPlan) => void;
};

export function SecurityImportBatch({ file, eligibleRows, initialId, disabled, start, reserve, staged }: Props) {
  const [show, setShow] = useState(!!initialId);
  const [batchId, setBatchId] = useState(initialId ?? "");
  const [review, setReview] = useState<ImportReview>();
  const [reviewer, setReviewer] = useState("");
  const [reason, setReason] = useState("");
  const [source, setSource] = useState("");
  const [sources, setSources] = useState<OperationsContinuityWorkflowSummary[]>();
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState("");
  const [retryId, setRetryId] = useState("");
  const [stale, setStale] = useState(false);
  const [onlyErrors, setOnlyErrors] = useState(false);
  const running = useRef(false);
  const canStage = !!file && eligibleRows.length > 0 && eligibleRows.length <= 500;
  const locked = !!busy || disabled;

  function accept(next: ImportReview) {
    setBatchId(next.batchId);
    setReview(next);
    setStale(false);
    setReason("");
    setReviewer("");
    setOnlyErrors(false);
  }

  async function run(label: string, action: () => Promise<void>, writing = false) {
    if (running.current) return;
    running.current = true;
    start(true);
    setBusy(label);
    setNotice("");
    try {
      await action();
    } catch (error) {
      if (writing) setStale(true);
      if (isApiError(error) && [401, 403].includes(error.status)) {
        setReview(undefined);
        setNotice("You do not have access to this import action.");
      } else if (isApiError(error) && error.status === 409) {
        setNotice("The import changed. Reload the batch and review the current rows.");
      } else {
        setNotice(describeApiError(error, writing
          ? "The action could not be confirmed. Reload the batch before retrying."
          : "The import could not be opened. Check access and the batch ID.").summary);
      }
    } finally {
      running.current = false;
      start(false);
      setBusy("");
    }
  }

  function load(id: string) {
    void run("Loading retained rows…", async () => {
      setReview(undefined);
      const loaded = await getImportBatch(id);
      if (retryId && loaded.unstagedRows.length === 0) setRetryId("");
      accept(loaded);
    });
  }

  // Only a new link triggers a read. Reviewer input and action state must survive re-renders.
  const openLinkedBatch = useEffectEvent(load);
  useEffect(() => {
    if (initialId && isBatchId(initialId)) openLinkedBatch(initialId);
  }, [initialId]);

  function chooseSource() {
    setShow(true);
    if (!canStage || sources) return;
    void run("Checking accounting scope…", async () => {
      const list = (await getOperationsContinuityWorkflows({}, { allowDevelopmentFallback: false, requireCompleteResponse: true }))
        .filter(item => item.ledgerBookId && isBatchId(item.periodId));
      setSources(list);
      if (list.length === 1) setSource(list[0].workflowId);
    });
  }

  function stage() {
    if (!file || !source || !canStage) return;
    void run("Checking and staging new securities…", async () => {
      const id = retryId || crypto.randomUUID();
      reserve();
      setRetryId(id);
      setBatchId(id);
      const result = await stageImportBatch(file, id, source, eligibleRows);
      accept(result.review);
      setRetryId("");
      staged(result.plan);
    }, true);
  }

  function decide(action: ImportBatchAction) {
    if (!review || stale) return;
    void run("Recording decisions for eligible rows…", async () => {
      accept(await decideImportBatch(review, action, reason, reviewer));
    }, true);
  }

  const counts = (state: string) => review?.rows.filter(row => row.state === state).length ?? 0;
  const draftCount = counts("Draft");
  const draftLabel = draftCount === 1 ? "draft" : "drafts";
  const errors = review?.rows.filter(row => row.error).length ?? 0;
  const advisories = new Map<string, number>();
  for (const row of review?.rows ?? []) for (const issue of row.advisories ?? []) {
    advisories.set(issue, (advisories.get(issue) ?? 0) + 1);
  }
  const rows = review?.rows.filter(row => !onlyErrors || row.error) ?? [];
  if (!show) return <Button size="sm" variant={canStage && eligibleRows.length > 1 ? "default" : "outline"} type="button" disabled={locked} onClick={chooseSource}>
    {canStage ? "Review new securities as a batch" : "Open an import batch"}
  </Button>;

  return <section aria-label="Batch review" className="space-y-3 rounded-md border p-3">
    <h3 className="font-semibold">Batch review</h3>
    {busy && <p role="status">{busy}</p>}
    {notice && <p role="alert">{notice}</p>}
    {canStage && (!review || (!!retryId && !!review.unstagedRows.length)) && <div className="space-y-2">
      <p>{eligibleRows.length} new {eligibleRows.length === 1 ? "row qualifies" : "rows qualify"}. Changes, conflicts and blocking issues need individual review. The close workflow supplies the account and period only.</p>
      {sources?.length === 0 && <p role="alert">No close workflow with a book and accounting period is available. You can still stage individual drafts.</p>}
      {!sources && !busy && <Button variant="outline" size="sm" type="button" onClick={chooseSource}>Retry account lookup</Button>}
      {!!sources?.length && <div className="flex flex-wrap items-end gap-2">
        <label className="min-w-0 flex-1">Account, book and period
          <Select className="w-full" value={source} disabled={locked || !!retryId} onChange={e => setSource(e.target.value)}>
            <option value="">Choose a close workflow</option>
            {sources.map(item => <option value={item.workflowId} key={item.workflowId}>
              {item.brokerSource} · {item.fundAccountId} · {item.ledgerBookId} · {item.periodId}
            </option>)}
          </Select>
        </label>
        <Button type="button" size="sm" disabled={locked || !source} onClick={stage}>{retryId ? (review ? "Retry remaining rows" : "Retry this batch") : "Stage batch"}</Button>
      </div>}
    </div>}
    <div className="flex flex-wrap items-end gap-2">
      <label className="min-w-0 flex-1">Batch ID
        <Input className="font-mono" value={batchId} disabled={locked || !!retryId} onChange={event => {
          setReview(undefined);
          setBatchId(event.target.value.trim());
          setNotice("");
        }} />
      </label>
      <Button type="button" size="sm" variant="outline" disabled={locked || !isBatchId(batchId)} onClick={() => load(batchId)}>
        {review ? "Reload batch" : "Load batch"}
      </Button>
    </div>
    {review && <>
      <div className="space-y-1 break-all">
        <p>Prepared by {review.maker} · Fund {review.accounting.fundProfileId} · Period {review.accounting.periodId}</p>
        <p>Account {review.accounting.fundAccountId} · Book {review.accounting.ledgerBookId}</p>
        <p className="font-mono text-xs">File SHA-256 {review.fileSha256}</p>
        <a className="underline" href={"/workstation/accounting/security-master?securityImportBatch=" + encodeURIComponent(review.batchId)}>
          Link for the independent reviewer
        </a>
      </div>
      <p role="status">{review.rows.length} {review.rows.length === 1 ? "revision" : "revisions"} · {draftCount} {draftLabel} · {counts("Submitted")} submitted · {counts("Approved")} approved · {counts("Published")} published</p>
      {advisories.size > 0 && <div role="note" className="space-y-1">
        <p>Check before valuation or posting</p>
        {Array.from(advisories).map(([issue, count]) => <p key={issue}>{issue} · {count} {count === 1 ? "row" : "rows"}</p>)}
      </div>}
      {!!review.unstagedRows.length && <p role="alert">No draft for source rows {review.unstagedRows.join(", ")}. Review these separately.</p>}
      {!!errors && <div className="flex flex-wrap items-center gap-3">
        <p role="alert">{errors} rows could not advance.</p>
        <Button type="button" size="sm" variant="outline" onClick={() => setOnlyErrors(!onlyErrors)}>{onlyErrors ? "Show all revisions" : "Show errors"}</Button>
      </div>}
      <div className="security-master-review-rows">
        <DenseDataTable
          ariaLabel="Retained import revisions"
          caption="Retained proposals and independent approval states"
          rows={rows}
          emptyText={onlyErrors ? "No errors in this batch." : "No retained revisions."}
          getRowId={row => row.revisionId}
          columns={[
            { id: "row", label: "Row", rowHeader: true, render: row => row.sourceRowNumber },
            { id: "terms", label: "Identifier and terms", render: ({ security, advisories, revisionId, workflowId }) =>
              <details>
                <summary className="cursor-pointer break-words">{security.identifiers.map(id => id.value).join(", ")} · {security.commonTerms.displayName}</summary>
                {advisories?.map(issue => <p key={issue}>{issue}</p>)}
                <p className="break-all">Revision {revisionId} · Workflow {workflowId}</p>
                <pre className="max-w-xl whitespace-pre-wrap break-words">{JSON.stringify(security, null, 2)}</pre>
              </details> },
            { id: "class", label: "Class", render: row => row.security.assetClass },
            { id: "currency", label: "Currency", render: row => row.security.commonTerms.currency || VALUE_STATE_LABELS.unavailable },
            { id: "state", label: "Decision", render: row => <>{row.state}{row.error && <p>{row.error}</p>}</> },
            { id: "actor", label: "Last actor", className: "break-all", render: row => row.actor }
          ]}
        />
      </div>
      {counts("Draft") + counts("Submitted") + counts("Approved") > 0 && <>
        <p>Each action applies to every row in the stated status, including rows outside the current view.</p>
        <div className="flex flex-wrap items-end gap-3">
          {!!draftCount && <label>Independent reviewer<Input value={reviewer} maxLength={128} disabled={locked} onChange={e => setReviewer(e.target.value)} /></label>}
          {!!(draftCount + counts("Submitted")) && <label className="min-w-0 flex-1">Review reason<Input value={reason} maxLength={4000} disabled={locked} onChange={e => setReason(e.target.value)} /></label>}
          {!!draftCount && <Button type="button" size="sm" disabled={locked || stale || !reviewer.trim() || !reason.trim()} onClick={() => decide("submit")}>Submit {draftCount} {draftLabel}</Button>}
          {!!counts("Submitted") && <Button type="button" size="sm" disabled={locked || stale || !reason.trim()} onClick={() => decide("approve")}>Approve {counts("Submitted")} submitted</Button>}
          {!!counts("Approved") && <Button type="button" size="sm" disabled={locked || stale} onClick={() => decide("publish")}>Publish {counts("Approved")} approved</Button>}
        </div>
      </>}
    </>}
  </section>;
}
