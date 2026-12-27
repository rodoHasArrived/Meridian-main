import { useEffect, useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import type { ApiRequestOptions } from "@/lib/api";
import type { AgreementDetail, AgreementProposal } from "@/types/intercompany-agreements";
import type { AgreementProposalChanges, ProfileRepinResult } from "@/types/intercompany-amendments";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";

const failure = (reason: unknown, fallback: string) => reason instanceof Error ? reason.message : fallback;
const show = (value?: string | null) => value == null || value === "" ? "Not set" : value;

/** Field-level changes of a pending proposal against the approved version it was based on (ADR-036). Read-only. */
export function ProposalFieldChanges({ agreementId, proposal, load }: {
  agreementId: string; proposal: AgreementProposal;
  load: (agreementId: string, proposalId: string, options?: ApiRequestOptions) => Promise<AgreementProposalChanges>;
}) {
  const [changes, setChanges] = useState<AgreementProposalChanges | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    setChanges(null); setError(null);
    load(agreementId, proposal.proposalId, { signal: controller.signal })
      .then(result => { if (!controller.signal.aborted) setChanges(result); })
      .catch(reason => { if (!controller.signal.aborted) setError(failure(reason, "Changed fields are unavailable.")); });
    return () => controller.abort();
  }, [agreementId, proposal.proposalId, proposal.updatedAtUtc, load]);
  if (error) return <p className="text-sm text-muted-foreground">Changed fields are unavailable: {error}</p>;
  if (!changes) return <p role="status" className="text-sm text-muted-foreground">Comparing the proposal with its base version…</p>;
  return <div className="space-y-1" aria-label="Changed agreement fields">
    <h5 className="font-semibold">Changed fields against {changes.baseAgreementVersion ? `version ${changes.baseAgreementVersion}` : "no approved version"}</h5>
    {changes.changes.length === 0 ? <p className="text-sm">The proposal repeats the base version's terms; nothing has changed yet.</p> :
      <DenseDataTable
        ariaLabel="Changed agreement field values"
        caption="Changed agreement fields"
        emptyText="No changed fields"
        maxVisibleRows={null}
        rows={changes.changes}
        getRowId={change => change.field}
        columns={[
          { id: "field", label: "Field", rowHeader: true, className: "break-all", render: change => change.field },
          { id: "before", label: "Base version", className: "break-words", render: change => show(change.before) },
          { id: "after", label: "Proposed", className: "break-words", render: change => show(change.after) }
        ]}
      />}
  </div>;
}

/**
 * After legal approval, drafts a successor revision for every accounting profile still pinned to an earlier version
 * (ADR-036). Drafts only: each one still goes through its own accounting review before accruals can use it.
 */
export function ProfileRepinPanel({ detail, draft, focus = false, disabled = false }: {
  detail: AgreementDetail; focus?: boolean; disabled?: boolean;
  draft: (agreementId: string, request: { requestId: string; agreementVersion: number; reason: string }, options?: ApiRequestOptions) => Promise<ProfileRepinResult>;
}) {
  const id = useId();
  const heading = useRef<HTMLHeadingElement>(null);
  const versions = detail.revisions.filter(item => item.action !== "Terminate").map(item => item.agreementVersion).sort((a, b) => b - a);
  const [version, setVersion] = useState(String(versions[0] ?? ""));
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [result, setResult] = useState<ProfileRepinResult | null>(null);
  const request = useRef<{ key: string; id: string } | null>(null);
  useEffect(() => { if (focus) heading.current?.focus(); }, [focus]);
  if (versions.length === 0) return null;
  async function submit() {
    const key = JSON.stringify([detail.agreementId, version, reason.trim()]);
    if (request.current?.key !== key) request.current = { key, id: crypto.randomUUID() };
    setBusy(true); setError(null); setResult(null);
    try { setResult(await draft(detail.agreementId, { requestId: request.current.id, agreementVersion: Number(version), reason: reason.trim() })); request.current = null; }
    catch (reason) { setError(failure(reason, "The re-pinned drafts were not confirmed. Retry to recover the same drafts.")); }
    finally { setBusy(false); }
  }
  return <section className="space-y-3 rounded-md border border-border p-3" aria-labelledby={`${id}-heading`}>
    <h4 id={`${id}-heading`} ref={heading} tabIndex={-1} className="font-semibold">Re-pin accounting profiles</h4>
    <p className="text-sm text-muted-foreground">Drafts a successor revision for each accounting profile still pinned to an earlier version of this agreement. Nothing is submitted or approved here; each draft needs its own accounting review before accruals can use it.</p>
    <FormGrid columns={2}>
      <FormRow label="Approved agreement version" labelFor={`${id}-version`}><Select id={`${id}-version`} value={version} disabled={busy || disabled} onChange={event => setVersion(event.target.value)}>{versions.map(item => <option key={item} value={item}>Version {item}</option>)}</Select></FormRow>
      <FormRow label="Re-pin reason" labelFor={`${id}-reason`}><Input id={`${id}-reason`} value={reason} maxLength={500} disabled={busy || disabled} onChange={event => setReason(event.target.value)} /></FormRow>
    </FormGrid>
    <Button type="button" variant="outline" disabled={busy || disabled || !version || !reason.trim()} onClick={() => void submit()}>Draft re-pinned profile revisions</Button>
    {error ? <StatusBanner tone="danger" role="alert" title="Re-pinned drafts not confirmed" detail={error} /> : null}
    {result ? <div className="space-y-2" aria-label="Re-pinned profile drafts"><p role="status" className="text-sm">Version {result.agreementVersion} applies from {result.effectiveFrom}{result.effectiveTo ? ` until ${result.effectiveTo}` : ""}. {result.profiles.length === 0 ? "No accounting profile depends on this agreement." : ""}</p>
      <ul className="space-y-1 text-sm">{result.profiles.map(item => <li key={item.arrangementId}><span className="font-semibold">{item.arrangementReference}</span> ({item.templateKind}) · {item.outcome === "Drafted" ? "Draft ready for review" : item.outcome === "AlreadyPinned" ? "Already pinned" : "Skipped"}{item.detail ? ` · ${item.detail}` : ""}</li>)}</ul></div> : null}
  </section>;
}
