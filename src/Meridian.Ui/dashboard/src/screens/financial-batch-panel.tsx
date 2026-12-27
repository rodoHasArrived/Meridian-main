import { useEffect, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogTitle } from "@/components/ui/dialog";
import { FileUpload } from "@/components/ui/file-upload";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PanelSurface } from "@/components/ui/panel-surface";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { financialBatchApi, type BatchChange, type BatchSource, type BatchUpload, type FinancialBatch } from "@/lib/api/financial-batches.api";
import { formatTimestamp } from "@/lib/format";
import { workstationRouteWithQuery } from "@/lib/workspace";
import type { StatementConnectorDescriptor, StatementFetchSchedule, StatementImportAccount, StatementMappingProfile } from "@/types";
import { FinancialBatchEvidence } from "./financial-batch-evidence";
import { FinancialBatchReview } from "./financial-batch-review";

interface Catalog { connectors: StatementConnectorDescriptor[]; profiles: StatementMappingProfile[] }
type Confirmation = "Publish" | "Cancel" | "Discard" | "Reload";
const editable = new Set(["Created", "Staged", "NeedsAttention", "Complete"]);

function message(error: unknown) {
  const display = describeApiError(error, "The statement batch could not be updated. Refresh the history and check its status.");
  return [display.summary, ...display.details].join(" ");
}

export function FinancialBatchPanel({ accounts, ...catalog }: Catalog & { accounts: StatementImportAccount[] }) {
  const [accountId, setAccountId] = useState("");
  const [start, setStart] = useState("");
  const [end, setEnd] = useState("");
  const [kind, setKind] = useState<BatchSource["sourceKind"]>("broker");
  const [tolerance, setTolerance] = useState("");
  const [bound, setBound] = useState<BatchSource>();
  const selected = accounts.find(a => a.accountId === accountId);
  if (bound && selected?.accountCode === bound.externalAccountId && selected.institution === bound.sourceInstitution) {
    return <PeriodSession {...catalog} source={bound} reset={() => setBound(undefined)} />;
  }

  return <PanelSurface className="flex flex-col gap-3 p-4">
    <h3 className="text-base font-semibold">Reconcile a period from multiple statements</h3>
    <p className="text-sm text-muted-foreground">
      Add files or an imported provider delivery, resolve overlapping activity and verify opening and closing balances.
      Use File upload for bank mappings that require individual row approval.
    </p>
    {accounts.length === 0 && <StatusBanner tone="warning" title="No authorized statement accounts available" />}
    <form className="grid gap-3 md:grid-cols-2 lg:grid-cols-3" onSubmit={e => {
      e.preventDefault();
      if (selected && start && end >= start) {
        setBound({ fundAccountId: selected.accountId, externalAccountId: selected.accountCode, sourceInstitution: selected.institution,
          periodStart: start, periodEnd: end, sourceKind: kind, toleranceProfileId: tolerance.trim() || null });
      }
    }}>
      <div>
        <Label htmlFor="batch-account">Statement account</Label>
        <Select id="batch-account" required value={accountId} onChange={e => setAccountId(e.target.value)}>
          <option value="">Choose an account</option>
          {accounts.map(a => <option key={a.accountId} value={a.accountId}>{a.accountCode} · {a.institution}</option>)}
        </Select>
      </div>
      <div><Label htmlFor="batch-period-start">Accounting period start</Label>
        <Input id="batch-period-start" type="date" required value={start} onChange={e => setStart(e.target.value)} /></div>
      <div><Label htmlFor="batch-period-end">Accounting period end</Label>
        <Input id="batch-period-end" type="date" required min={start} value={end} onChange={e => setEnd(e.target.value)} /></div>
      <div>
        <Label htmlFor="batch-kind">Source</Label>
        <Select id="batch-kind" value={kind} onChange={e => setKind(e.target.value === "custodian" ? "custodian" : "broker")}>
          <option value="broker">Broker</option><option value="custodian">Custodian</option>
        </Select>
      </div>
      <div><Label htmlFor="batch-tolerance">Tolerance profile (optional)</Label>
        <Input id="batch-tolerance" value={tolerance} onChange={e => setTolerance(e.target.value)} placeholder="Use the default" /></div>
      <div className="flex items-end"><Button type="submit" disabled={!selected || !start || end < start}>Load period</Button></div>
    </form>
  </PanelSurface>;
}

function PeriodSession({ source, reset, ...catalog }: Catalog & { source: BatchSource; reset: () => void }) {
  const [batches, setBatches] = useState<FinancialBatch[]>();
  const [selected, setSelected] = useState("");
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [dirty, setDirty] = useState(false);
  const [generation, setGeneration] = useState(0);
  const [confirmation, setConfirmation] = useState<Confirmation>();
  const sending = useRef(false);
  const createId = useRef("");
  useEffect(() => {
    const controller = new AbortController();
    setError("");
    setBatches(undefined);
    financialBatchApi.list(source, controller.signal).then(list => {
      if (!controller.signal.aborted) {
        setBatches(list);
        setSelected(list.find(b => !["Cancelled", "Superseded"].includes(b.status))?.batchId ?? list[0]?.batchId ?? "");
      }
    }).catch(failure => { if (!controller.signal.aborted) setError(message(failure)); });
    return () => controller.abort();
  }, [source, generation]);

  const batch = batches?.find(b => b.batchId === selected);
  const active = batches?.find(b => b.status === "Accepted");
  const pending = batches?.some(b => !["Accepted", "Superseded", "Cancelled"].includes(b.status));
  const subject = batch ? { ...source, sourceKind: batch.subject.sourceKind, toleranceProfileId: batch.subject.toleranceProfileId } : source;

  function reload() {
    createId.current = "";
    setDirty(false);
    setGeneration(value => value + 1);
  }
  async function send(command: BatchChange | BatchUpload) {
    if (sending.current) return;
    sending.current = true;
    setBusy(true);
    setError("");
    try {
      const updated = "file" in command
        ? await financialBatchApi.stage(subject, batch!, command)
        : await financialBatchApi.change(command.action === "Create" ? source : subject, batch, command);
      createId.current = "";
      setSelected(updated.batchId);
      setBatches(list => [updated, ...(list ?? []).filter(b => b.batchId !== updated.batchId)]);
      setDirty(false);
      if (updated.status === "Accepted" && updated.supersedes) reload();
    } catch (failure) {
      setError(message(failure));
    } finally {
      sending.current = false;
      setBusy(false);
    }
  }
  function confirm() {
    setConfirmation(undefined);
    if (confirmation === "Discard") reset();
    else if (confirmation === "Reload") reload();
    else if (confirmation) void send({ action: confirmation });
  }
  const scope = batch?.subject.scope;
  const mayEdit = batch && !batch.isReadOnly && editable.has(batch.status);
  const publishing = batch && !batch.isReadOnly && ["Interrupted", "Publishing"].includes(batch.status);
  const authority = batch?.receipt?.closeHandoff;
  const bound = authority && authority.entityId === scope?.entityId && authority.fundAccountId === scope?.fundAccountId
    && Number.isSafeInteger(authority.workflowVersion) && authority.workflowVersion >= 0;

  return <fieldset disabled={busy} aria-busy={busy} className="flex min-w-0 flex-col gap-3">
    <legend className="sr-only">Period statement batches</legend>
    <PanelSurface className="flex min-w-0 flex-col gap-3 p-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="text-base font-semibold">{source.sourceInstitution} · {source.externalAccountId} · {source.periodStart} – {source.periodEnd}</h3>
        <div className="flex flex-wrap gap-2">
          <Button type="button" size="sm" variant="outline" onClick={() => dirty ? setConfirmation("Discard") : reset()}>Change period</Button>
          <Button type="button" size="sm" variant="outline" onClick={() => dirty ? setConfirmation("Reload") : reload()}>Refresh history</Button>
        </div>
      </div>
      {error && <StatusBanner role="alert" tone="danger" title="Check statement batch" detail={error} />}
      {busy && <p role="status">Saving the batch. Keep this period open until the server confirms its status.</p>}
      {!batches && !error && <p role="status">Checking the authorized account and period…</p>}
      {batch?.isReadOnly && <p role="status">This period is closed. Batch history and source rows are read-only.</p>}
      {batches?.length === 0 && <p role="status">No batch has been opened for this source and period.</p>}
      {batches && <div className="flex flex-wrap items-end gap-2">
        {batches.length > 0 && <div className="min-w-0 flex-1">
          <Label htmlFor="batch-history">Batch history</Label>
          <Select id="batch-history" value={selected} disabled={dirty} onChange={e => { setSelected(e.target.value); setError(""); }}>
            {batches.map(b => <option key={b.batchId} value={b.batchId}>{b.status} · {formatTimestamp(b.history[0]?.at)} · {b.batchId}</option>)}
          </Select>
        </div>}
        {!batch?.isReadOnly && !pending && (!active || active.batchId === selected) && <Button type="button" size="sm" onClick={() => {
          createId.current ||= crypto.randomUUID();
          void send({ action: "Create", batchId: createId.current, supersedes: active?.batchId });
        }}>{active ? "Start replacement" : "Create batch"}</Button>}
      </div>}
      {batch && <>
        <p role="status" className="text-sm font-semibold">{batch.status} · Version {batch.version} · {batch.subject.sourceKind} · {batch.subject.toleranceProfileId || "Default tolerance"}</p>
        <p className="break-all font-mono text-xs text-muted-foreground">Book {scope?.ledgerBookId} · Entity {scope?.entityId}</p>
        {batch.supersedes && <p className="break-all text-xs">Replacement for {batch.supersedes}. The earlier batch stays current until this one is accepted.</p>}
        <FinancialBatchEvidence key={`${batch.batchId}-${batch.version}`} source={subject} batch={batch} />
      </>}
    </PanelSurface>
    {batch && <div key={`${batch.batchId}-${batch.version}`} className="flex min-w-0 flex-col gap-3">
      {mayEdit && <AddSegment {...catalog} batch={batch} source={source} change={send} disabled={dirty} />}
      {batch.segments.length > 0 && <FinancialBatchReview batch={batch} canEdit={!!mayEdit} change={send} markDirty={() => setDirty(true)} />}
      {dirty && <p role="status" className="text-xs">Save decisions and recheck before publishing or adding another file. Refresh history to discard edits.</p>}
      {publishing && <StatusBanner tone="warning" title="Publication needs confirmation"
        detail="Check the retained workflow, then resume the same selection. Recovery uses the original statement bytes." />}
      {batch.receipt && scope && <PanelSurface className="space-y-2 break-all p-4 text-sm">
        <p className="font-semibold">Reconciliation run {batch.receipt.runId}</p>
        <p>{formatTimestamp(batch.receipt.acceptedAt)} · Operations workflow {batch.receipt.operationsWorkflowId}</p>
        {batch.status === "Accepted" && <Link className="text-primary underline" to={workstationRouteWithQuery(bound ? "accountingClose" : "accountingOperationsContinuity", {
          workflowId: batch.receipt.operationsWorkflowId, ledgerBookId: scope.ledgerBookId, periodId: scope.periodId,
          ...(bound ? { fundProfileId: scope.fundProfileId, entityId: scope.entityId, fundAccountId: scope.fundAccountId,
            workflowVersion: String(authority.workflowVersion), asOfDate: source.periodEnd, recordScope: "1" } : {})
        })}>{bound ? "Review close readiness" : "Review Operations workflow"}</Link>}
      </PanelSurface>}
      <div className="flex flex-wrap gap-2">
        {!batch.isReadOnly && (batch.status === "Complete" || publishing) && <Button type="button" disabled={dirty} onClick={() => setConfirmation("Publish")}>
          {publishing ? "Resume publication" : "Review publication"}</Button>}
        {mayEdit && <Button type="button" variant="outline" onClick={() => setConfirmation("Cancel")}>Cancel batch</Button>}
      </div>
    </div>}
    <Dialog open={!!confirmation} onOpenChange={open => { if (!open) setConfirmation(undefined); }}>
      <DialogContent aria-labelledby="batch-confirm">
        <DialogTitle id="batch-confirm">{confirmation === "Publish" ? "Publish to reconciliation?" : confirmation === "Cancel" ? "Cancel this batch?" : "Discard unsaved edits?"}</DialogTitle>
        <DialogDescription>
          {source.externalAccountId} · {source.periodStart} – {source.periodEnd} · version {batch?.version}.
          {confirmation === "Publish" ? ` Publish ${batch?.assessment?.included} rows with ${batch?.assessment?.excluded} exclusions. Journal posting and period close require separate review.`
            : confirmation === "Cancel" ? " The pending delivery will be cancelled and its evidence retained." : " The last saved assessment will be kept."}
        </DialogDescription>
        <div className="flex gap-2"><Button type="button" variant="outline" onClick={() => setConfirmation(undefined)}>Go back</Button>
          <Button type="button" onClick={confirm}>{confirmation === "Publish" ? "Publish to reconciliation" : confirmation === "Cancel" ? "Confirm cancellation" : "Discard edits"}</Button>
        </div>
      </DialogContent>
    </Dialog>
  </fieldset>;
}

function AddSegment({ connectors, profiles, batch, source, change, disabled }: Catalog & {
  batch: FinancialBatch; source: BatchSource; change: (command: BatchUpload | BatchChange) => void; disabled: boolean;
}) {
  const [file, setFile] = useState<File>();
  const [connector, setConnector] = useState("");
  const [profile, setProfile] = useState("");
  const [selector, setSelector] = useState("");
  const [start, setStart] = useState(source.periodStart);
  const [end, setEnd] = useState(source.periodEnd);
  const [replace, setReplace] = useState("");
  const [schedules, setSchedules] = useState<StatementFetchSchedule[]>();
  const [error, setError] = useState("");
  const [loading, setLoading] = useState(false);
  const controller = useRef<AbortController | null>(null);
  useEffect(() => () => controller.current?.abort(), []);
  async function retrieve() {
    const current = new AbortController();
    controller.current = current;
    setLoading(true);
    setError("");
    try {
      const results = await financialBatchApi.schedules(current.signal);
      if (!current.signal.aborted) setSchedules(results.filter(s => s.progress?.status === "Imported" && s.progress.hasRetainedDocument &&
        s.fundAccountId === source.fundAccountId && s.periodStart === source.periodStart && s.periodEnd === source.periodEnd &&
        s.accountingScope?.ledgerBookId === batch.subject.scope.ledgerBookId && s.sourceKind === batch.subject.sourceKind &&
        s.externalAccountId === source.externalAccountId && s.sourceInstitution === source.sourceInstitution));
    } catch (failure) {
      if (!current.signal.aborted) setError(message(failure));
    } finally {
      if (!current.signal.aborted) setLoading(false);
    }
  }
  const valid = file && start >= source.periodStart && end <= source.periodEnd && start <= end;
  return <PanelSurface className="p-4">
    <fieldset disabled={disabled} className="flex min-w-0 flex-col gap-3">
      <legend className="mb-2 text-sm font-semibold">Add source evidence</legend>
      <div className="grid gap-2 md:grid-cols-3">
        <div><Label htmlFor="segment-start">Segment start</Label>
          <Input type="date" id="segment-start" min={source.periodStart} max={source.periodEnd} value={start} onChange={e => setStart(e.target.value)} /></div>
        <div><Label htmlFor="segment-end">Segment end</Label>
          <Input type="date" id="segment-end" min={start} max={source.periodEnd} value={end} onChange={e => setEnd(e.target.value)} /></div>
        <div><Label htmlFor="segment-replace">Delivery action</Label>
          <Select id="segment-replace" value={replace} onChange={e => setReplace(e.target.value)}>
            <option value="">Add segment</option>
            {batch.segments.filter(s => !s.replacedBy).map(s => <option value={s.id} key={s.id}>Replace {s.name} · {s.start} – {s.end}</option>)}
          </Select></div>
        <div><Label htmlFor="segment-connector">File connector</Label>
          <Select id="segment-connector" value={connector} onChange={e => { setConnector(e.target.value); setProfile(""); }}>
            <option value="">Detect format</option>
            {connectors.filter(c => c.supportsFileImport).map(c => <option key={c.connectorId} value={c.connectorId}>{c.displayName}</option>)}
          </Select></div>
        <div><Label htmlFor="segment-profile">Mapping profile</Label>
          <Select id="segment-profile" value={profile} onChange={e => setProfile(e.target.value)}>
            <option value="">Connector default</option>
            {profiles.map(p => <option key={p.profileId} value={p.profileId}>{p.displayName}</option>)}
          </Select></div>
        <div><Label htmlFor="segment-selector">CAMT selector (optional)</Label>
          <Input id="segment-selector" value={selector} onChange={e => setSelector(e.target.value)} /></div>
      </div>
      <FileUpload label="Statement segment" disabled={disabled} multiple={false} onFilesSelected={files => setFile(files[0])}
        accept=".csv,.txt,.ofx,.qfx,.xml,.json,.bai,.bai2,.camt,.053" />
      {batch.assessment && <p className="text-xs">Changing the source will require a fresh check and new row decisions.</p>}
      <div className="flex flex-wrap gap-2">
        <Button type="button" size="sm" disabled={!valid} onClick={() => file && change({ file, connectorId: connector,
          mappingProfileId: profile, selector, start, end, replace: replace || undefined })}>{replace ? "Replace segment" : "Stage file"}</Button>
        <Button type="button" size="sm" variant="outline" busy={loading} onClick={() => void retrieve()}>Find imported provider deliveries</Button>
      </div>
      {error && <StatusBanner role="alert" tone="warning" title={error} />}
      {schedules?.length === 0 && <p role="status">No imported provider deliveries match this period. Check Scheduled fetch.</p>}
      {schedules?.map(s => <Button key={s.scheduleId} type="button" size="sm" variant="outline" onClick={() =>
        change({ action: "Schedule", scheduleId: s.scheduleId, checkpointVersion: s.progress!.version, replace: replace || undefined })}>
        {replace ? "Replace with" : "Use"} {s.connectorId} · {s.scheduleId} · {s.progress?.records} rows for the full period
      </Button>)}
    </fieldset>
  </PanelSurface>;
}
