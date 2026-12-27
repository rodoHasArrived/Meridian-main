import { useEffect, useMemo, useRef, useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import { reviewApi, type ReviewScope, type ReviewWorkspace, type RetainedEvidence, type Run, type Selection } from "@/lib/api/external-gl-review.api";
import type { AccountingSystemProvider, LedgerBook } from "@/types";
import { ReviewMappings } from "./external-gl-review-mappings";
import { ReviewResults, ReviewTransfers } from "./external-gl-review-results";

type Provider = Pick<AccountingSystemProvider, "providerId" | "displayName" | "state" | "supportsTrialBalance">;
type Initial = { providerId?: string; ledgerBookId?: string; periodId?: string; fundProfileId?: string };

export function ExternalGlReviewPanel({ initial, providers }: { initial: Initial; providers: Provider[] }) {
  const [books, setBooks] = useState<LedgerBook[] | null>(null);
  const [bookId, setBookId] = useState(initial.ledgerBookId ?? "");
  const [providerId, setProviderId] = useState(initial.providerId ?? "");
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    const request = { signal: controller.signal, allowDevelopmentFallback: false };
    void getLedgerBooks(request).then(next => {
      if (!controller.signal.aborted) setBooks(next);
    }).catch(() => { if (!controller.signal.aborted) setFailed(true); });
    return () => controller.abort();
  }, [attempt]);

  const book = books?.find(b => b.ledgerBookId === bookId && (!initial.fundProfileId || b.fundProfileId === initial.fundProfileId));
  const provider = providers.find(p => p.providerId === providerId);
  const pinned = Boolean(initial.fundProfileId && initial.ledgerBookId && initial.periodId);
  return <Card>
    <CardHeader>
      <CardTitle>Review external ledger periods</CardTitle>
      <CardDescription>Compare posted activity with retained provider revisions. This review never posts journals.</CardDescription>
    </CardHeader>
    <CardContent className="min-w-0 space-y-4">
      {failed ? <><StatusBanner role="alert" tone="danger" title="Ledger books are unavailable." />
        <Button type="button" onClick={() => { setFailed(false); setAttempt(n => n + 1); }}>Retry book list</Button></> :
        !books ? <p role="status">Loading available books…</p> :
        <FormGrid>
          <FormRow label="Book to reconcile" labelFor="gl-review-book">
            <Select id="gl-review-book" value={book?.ledgerBookId ?? ""} placeholder="Choose a book" disabled={pinned}
              onChange={e => setBookId(e.target.value)}>
              {books.filter(b => !initial.fundProfileId || b.fundProfileId === initial.fundProfileId).map(b =>
                <option key={b.ledgerBookId} value={b.ledgerBookId}>{b.displayName} · {b.fundProfileId} · {b.baseCurrency}</option>)}
            </Select>
          </FormRow>
          <FormRow label="Provider to reconcile" labelFor="gl-review-provider">
            <Select id="gl-review-provider" value={provider?.providerId ?? ""} placeholder="Choose a provider"
              onChange={e => setProviderId(e.target.value)}>
              {providers.filter(p => p.supportsTrialBalance).map(p =>
                <option key={p.providerId} value={p.providerId}>{p.displayName.replace(/\s+fixture\b/gi, "")} · {p.providerId.endsWith("-fixture") ? "Sample data" : p.state}</option>)}
            </Select>
          </FormRow>
        </FormGrid>}
      {pinned && books && !book && <StatusBanner role="alert" tone="danger" title="The close book is unavailable for this fund." />}
      {book && provider && <ScopedReview key={JSON.stringify([book.fundProfileId, book.ledgerBookId, providerId])}
        scope={{ fundProfileId: book.fundProfileId, ledgerBookId: book.ledgerBookId, providerId }}
        initialPeriod={bookId === initial.ledgerBookId ? initial.periodId : undefined}
        canReadProvider={provider.state === "Available" && providerId !== "trial-balance-file"}/>}
    </CardContent>
  </Card>;
}

export type RunAction = (work: () => Promise<unknown>, message: string) => Promise<void>;

function ScopedReview({ scope, initialPeriod, canReadProvider }: {
  scope: ReviewScope; initialPeriod?: string; canReadProvider: boolean;
}) {
  const { providerId, fundProfileId, ledgerBookId } = scope;
  const api = useMemo(() => reviewApi({ providerId, fundProfileId, ledgerBookId }), [providerId, fundProfileId, ledgerBookId]);
  const [workspace, setWorkspace] = useState<ReviewWorkspace | null>(null);
  const [revision, setRevision] = useState<RetainedEvidence | null>(null);
  const [revisionId, setRevisionId] = useState("");
  const [run, setRun] = useState<Run | null>(null);
  const [runId, setRunId] = useState("");
  const [offset, setOffset] = useState(0);
  const [periodId, setPeriodId] = useState(initialPeriod ?? "");
  const [selections, setSelections] = useState<Selection[]>([]);
  const [source, setSource] = useState("");
  const [opening, setOpening] = useState("");
  const [error, setError] = useState("");
  const [message, setMessage] = useState("");
  const [busy, setBusy] = useState(false);
  const [refresh, setRefresh] = useState(0);
  const active = useRef(false);
  const request = useRef<{ key: string; id: string } | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    void Promise.all([api.workspace(offset, signal), revisionId ? api.revision(revisionId, signal) : null,
      runId ? api.run(runId, signal) : null]).then(([next, evidence, selected]) => {
      if (signal.aborted) return;
      setWorkspace(next); setRevision(evidence); setRun(selected);
    }).catch(() => {
      if (signal.aborted) return;
      setError("This review could not be loaded. Check the selected company, book access and retained evidence.");
      setWorkspace(null); setRevision(null); setRun(null);
    });
    return () => controller.abort();
  }, [api, offset, revisionId, runId, refresh]);

  const update: RunAction = async (work, success) => {
    if (active.current) return;
    active.current = true;
    setBusy(true); setError(""); setMessage("");
    try {
      await work();
      setMessage(success);
      setRefresh(n => n + 1);
    } catch {
      setError("The action could not be confirmed. Refresh the history before retrying. Check your permissions, source revisions and evidence.");
    } finally {
      active.current = false; setBusy(false);
    }
  };

  const period = workspace?.periods.find(p => p.periodId === periodId);
  const imports = workspace?.history.revisions.filter(r => r.kind === "Import" && r.status === "Imported") ?? [];
  const sources = imports.filter(r => r.periodStart === period?.startDate && r.periodEnd === period?.endDate);
  const prior = period ? imports.filter(r => r.periodEnd && Date.parse(period.startDate) - Date.parse(r.periodEnd) === 86400000) : [];
  const canAdd = period && (canReadProvider && source === "new" || sources.some(r => r.revisionId === source))
    && (!opening || prior.some(r => r.revisionId === opening)) && selections.length < 36 && !selections.some(s => s.periodId === periodId);

  function start() {
    const key = JSON.stringify(selections);
    if (request.current?.key !== key) request.current = { key, id: crypto.randomUUID() };
    const id = request.current.id;
    void update(async () => {
      const next = await api.start(id, selections);
      setRun(next); setRunId(next.runId); setSelections([]); request.current = null;
    }, "Review saved. Check every period for missing evidence and differences.");
  }

  return <div className="min-w-0 space-y-4 text-sm" aria-busy={busy}>
    <div className="flex flex-wrap items-center gap-3">
      <Button type="button" variant="outline" disabled={busy} onClick={() => {
        setError(""); setMessage(""); setWorkspace(null); setRefresh(n => n + 1);
      }}>Refresh review</Button>
      {busy && <span role="status">Saving reviewed evidence…</span>}
      {message && <span role="status">{message}</span>}
    </div>
    {error && <StatusBanner role="alert" tone="danger" title={error}/>}
    {workspace && <fieldset disabled={busy} className="min-w-0 space-y-5">
      <legend className="sr-only">Reconcile the selected book</legend>
      <section className="space-y-3" aria-label="Retained source history">
        <h3 className="font-semibold">Source history</h3>
        <FormGrid>
          <FormRow label="Ledger period" labelFor="gl-review-period">
            <Select id="gl-review-period" value={period?.periodId ?? ""} placeholder="Choose a period" onChange={e => {
              setPeriodId(e.target.value); setSource(""); setOpening("");
            }}>
              {workspace.periods.map(p => <option key={p.periodId} value={p.periodId}>{p.label} · {p.startDate} – {p.endDate}</option>)}
            </Select>
          </FormRow>
          <FormRow label="Retained revision" labelFor="gl-review-revision">
            <Select id="gl-review-revision" value={revisionId} placeholder="Inspect an import, mapping or export" onChange={e => {
              setRevision(null); setRevisionId(e.target.value);
            }}>
              {workspace.history.revisions.map(r => <option value={r.revisionId} key={r.revisionId}>
                {r.kind} {r.sequence} · {r.periodEnd ?? r.recordId} · {r.status} · {formatTimestamp(r.recordedAtUtc)}
              </option>)}
            </Select>
          </FormRow>
        </FormGrid>
        <div className="flex flex-wrap items-center gap-2">
          {canReadProvider && <Button type="button" disabled={!period} onClick={() => void update(async () => {
            const captured = await api.capture(periodId);
            setRevision(null); setRevisionId(captured.revisionId); setSource(captured.revisionId); setOffset(0);
          }, "A new provider revision was retained.")}>Import selected period</Button>}
          <span>{pluralizeCount(workspace.history.total, "retained revision")}</span>
          {workspace.history.total > workspace.history.limit && <>
            <Button type="button" variant="outline" disabled={!offset} onClick={() => {
              setOffset(Math.max(0, offset - workspace.history.limit)); setRevisionId(""); setRevision(null);
            }}>Newer revisions</Button>
            <Button type="button" variant="outline" disabled={offset + workspace.history.limit >= workspace.history.total}
              onClick={() => { setOffset(offset + workspace.history.limit); setRevisionId(""); setRevision(null); }}>Older revisions</Button>
          </>}
        </div>
        {!canReadProvider && <p>Choose retained evidence. A trial balance file cannot establish journal completeness on its own.</p>}
        {revision && <div className="space-y-1 rounded-md border border-border p-3">
          <p><Badge variant="outline">{revision.revision.status}</Badge> {revision.revision.recordId} · {revision.revision.actor}</p>
          <p className="break-all text-xs">Revision {revision.revision.revisionId}</p>
          {revision.revision.connectionId && <p className="break-all text-xs">Connection {revision.revision.connectionId}</p>}
          {revision.import && <p>{pluralizeCount(revision.import.chartAccounts.length, "account")} · {pluralizeCount(revision.import.journalEntries.length, "journal")} · {pluralizeCount(revision.import.trialBalance.length, "balance")}</p>}
          {revision.mapping && <p>{revision.mapping.displayName} · {pluralizeCount(Object.keys(revision.mapping.accountMappings).length, "account mapping")}</p>}
          {revision.export && <p>{revision.export.exportPackageId} · {revision.export.createdBy}</p>}
        </div>}
      </section>
      <ReviewMappings key={revisionId} api={api} scope={scope} workspace={workspace} selected={revision} update={update}/>
      <section aria-label="Multi-period review" className="space-y-3">
        <h3 className="font-semibold">Compare opening, activity and closing balances</h3>
        <FormGrid>
          <FormRow label="Current period source" labelFor="gl-review-source">
            <Select id="gl-review-source" value={source} placeholder="Choose evidence for this period" onChange={e => setSource(e.target.value)}>
              {canReadProvider && <option value="new">Read provider on comparison</option>}
              {sources.map(r => <option key={r.revisionId} value={r.revisionId}>Import {r.sequence} · {formatTimestamp(r.recordedAtUtc)}</option>)}
            </Select>
          </FormRow>
          <FormRow label="Opening balance source" labelFor="gl-review-opening">
            <Select id="gl-review-opening" value={opening} onChange={e => setOpening(e.target.value)}>
              <option value="">Use preceding balance when required</option>
              {prior.map(r => <option key={r.revisionId} value={r.revisionId}>Import {r.sequence} · {r.periodEnd}</option>)}
            </Select>
          </FormRow>
        </FormGrid>
        <Button type="button" variant="outline" disabled={!canAdd} onClick={() => setSelections(old => [...old,
          { periodId, fetchProvider: source === "new", importRevisionId: source === "new" ? undefined : source,
            openingImportRevisionId: opening || undefined }])}>Add period</Button>
        {selections.map(s => <div key={s.periodId} className="flex flex-wrap items-center gap-2">
          <span>{workspace.periods.find(p => p.periodId === s.periodId)?.label} · {s.fetchProvider ? "New read" : s.importRevisionId?.slice(0, 12)}</span>
          <Button type="button" variant="outline" onClick={() => setSelections(old => old.filter(p => p.periodId !== s.periodId))}>Remove period</Button>
        </div>)}
        <Button type="button" disabled={!selections.length} onClick={start}>Compare {pluralizeCount(selections.length, "selected period")}</Button>
        <FormRow label="Review history" labelFor="gl-review-runs">
          <Select id="gl-review-runs" value={runId} placeholder="Choose a retained review" onChange={e => { setRun(null); setRunId(e.target.value); }}>
            {workspace.runs.map(r => <option key={r.runId} value={r.runId}>{formatTimestamp(r.createdAtUtc)} · {r.completed}/{r.total} complete · {r.differences} with differences · {r.requestedBy}</option>)}
          </Select>
        </FormRow>
        {run && <ReviewResults key={run.runId} api={api} run={run} update={update} canCertify={workspace.canCertify} />}
      </section>
      {workspace.transfers.length > 0 && <ReviewTransfers api={api} workspace={workspace} update={update}/>}
    </fieldset>}
  </div>;
}
