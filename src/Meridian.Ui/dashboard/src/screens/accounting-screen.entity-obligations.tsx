import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { FormGrid } from "@/components/ui/form";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import type { EntityOperationScope } from "@/types/entity-operations";
import type { IntercompanyObligationMonitor } from "@/types/intercompany-obligations";
import type { ObligationHorizon } from "@/types/intercompany-amendments";
import { EntityOperationTable, MutationFeedback, OperationError, OperationField, today, useEntityData, useEntityMutation } from "./accounting-screen.entity-operations.shared";
import { LegacyIntercompanyCoverageReview } from "./accounting-screen.entity-legacy-coverage";
import { IntercompanyAgreementWorkQueue } from "./accounting-screen.intercompany-work-queue";

const agreementLink = (id: string, intent?: "amend" | "repin") => `/accounting/configure?${new URLSearchParams({ agreementId: id, ...(intent ? { intent } : {}) })}#configure-section-agreements`;
const horizonRoute = "/api/ledger/intercompany/obligation-horizon";
/** The amendment workflow step a finding leads to (ADR-036). Every step opens a draft; none approves anything. */
function FindingAction({ code, agreementId }: { code: string; agreementId: string }) {
  if (code === "intercompany.agreement.expiring" || code === "intercompany.agreement.expired-exposure")
    return <Link className="underline underline-offset-4" to={agreementLink(agreementId, "amend")}>Start amendment</Link>;
  if (code === "intercompany.agreement.amendment-pending")
    return <Link className="underline underline-offset-4" to={agreementLink(agreementId)}>Review pending proposal</Link>;
  if (code === "intercompany.profile.coverage-gap")
    return <Link className="underline underline-offset-4" to={agreementLink(agreementId, "repin")}>Draft re-pinned profile revisions</Link>;
  return null;
}
/** Reviewed per-tenant default for the expiry horizon: proposed by one person, approved by another (ADR-036). */
function ObligationHorizonPolicy({ data, canManage, onChanged }: { data: ObligationHorizon; canManage: boolean; onChanged: () => void }) {
  const mutation = useEntityMutation();
  const [days, setDays] = useState(String(data.expiryHorizonDays));
  const [reason, setReason] = useState("");
  const pending = data.settings.find((item) => item.status === "Proposed");
  async function decide(action: "Approve" | "Reject") {
    if (!pending) return;
    const body = { action, expectedVersion: pending.version, reason: reason.trim() || null };
    if (await mutation.run(`${horizonRoute}/${encodeURIComponent(pending.settingId)}/decisions`, { requestId: mutation.identity(body), ...body },
      action === "Approve" ? "The new default horizon is active." : "The proposed horizon was rejected.")) { setReason(""); onChanged(); }
  }
  async function propose() {
    const body = { expiryHorizonDays: Number(days), reason: reason.trim() };
    if (await mutation.run(horizonRoute, { requestId: mutation.identity(body), ...body }, "Proposed for review by another operator.")) { setReason(""); onChanged(); }
  }
  return <TechnicalDetails label={`Tenant default expiry horizon · ${data.expiryHorizonDays} days${data.settingId ? "" : " (built-in default)"}`}>
    <div className="space-y-3 text-sm"><p className="text-muted-foreground">Used when an evaluation names no horizon. A change takes effect only after someone other than its proposer approves it.</p>
      {pending ? <p>Awaiting review: {pending.expiryHorizonDays} days, proposed by {pending.events[0]?.actor} · {pending.events[0]?.reason}</p> : null}
      {canManage ? <><FormGrid columns={2}>{pending ? null : <OperationField label="Proposed default horizon (calendar days)" value={days} onChange={setDays} type="number" required />}<OperationField label={pending ? "Decision note (required to reject)" : "Reason for the change"} value={reason} onChange={setReason} /></FormGrid>
        <div className="flex flex-wrap gap-2">{pending ? <><Button type="button" variant="outline" disabled={mutation.busy} onClick={() => void decide("Approve")}>Approve horizon change</Button><Button type="button" variant="outline" disabled={mutation.busy || !reason.trim()} onClick={() => void decide("Reject")}>Reject horizon change</Button></>
          : <Button type="button" variant="outline" disabled={mutation.busy || !/^\d+$/.test(days) || Number(days) > 3660 || !reason.trim()} onClick={() => void propose()}>Propose default horizon</Button>}</div>
        <MutationFeedback state={mutation} /></> : null}
    </div></TechnicalDetails>;
}
function SafeDrillThrough({ href }: { href?: string | null }) {
  return href?.startsWith("/accounting/") && !href.includes("\\") ? <Link className="underline underline-offset-4" to={href}>Inspect retained source</Link> : null;
}
export function EntityObligationMonitor({ scope }: { scope: EntityOperationScope }) {
  const [asOf, setAsOf] = useState(() => new URLSearchParams(window.location.search).get("obligationAsOf") ?? today());
  const [horizon, setHorizon] = useState("30");
  const [horizonEdited, setHorizonEdited] = useState(false);
  const horizonPolicy = useEntityData<ObligationHorizon>(scope.capabilities.canViewLedger ? horizonRoute : null, true);
  // Only a well-formed reviewed setting replaces the built-in 30 days; anything else leaves the explicit field as it is.
  const horizonData = horizonPolicy.data && Number.isInteger(horizonPolicy.data.expiryHorizonDays) && Array.isArray(horizonPolicy.data.settings) ? horizonPolicy.data : null;
  useEffect(() => { if (!horizonEdited && horizonData) setHorizon(String(horizonData.expiryHorizonDays)); }, [horizonEdited, horizonData]);
  const [request, setRequest] = useState<string | null>(null);
  const monitor = useEntityData<IntercompanyObligationMonitor>(request);
  const entityName = (id?: string | null) => scope.graph?.entities.find((item) => item.entityId === id)?.name ?? id ?? "Unknown entity";
  function evaluate() {
    const query = new URLSearchParams({ fundProfileId: scope.book.fundProfileId, ledgerBookId: scope.book.ledgerBookId, asOf, expiryHorizonDays: horizon });
    const path = `/api/ledger/intercompany/obligations?${query}`;
    if (path === request) monitor.refresh(); else setRequest(path);
  }
  return <section className="space-y-4" aria-label="Intercompany obligation monitoring"><h3 className="font-semibold">Contract coverage and obligation monitor</h3><p className="text-sm text-muted-foreground">Read-only advisories for the selected authoritative book. Findings and unavailable observations do not change close readiness or posting eligibility.</p>
    <form onSubmit={(event) => { event.preventDefault(); evaluate(); }} className="space-y-3"><FormGrid columns={3}><OperationField label="Obligation monitoring as of" value={asOf} onChange={(value) => { setAsOf(value); setRequest(null); }} type="date" required /><OperationField label="Agreement expiry horizon (calendar days)" value={horizon} onChange={(value) => { setHorizon(value); setHorizonEdited(true); setRequest(null); }} type="number" required /><p className="self-center text-sm">{scope.book.displayName} · {scope.book.baseCurrency}</p></FormGrid><Button type="submit" variant="outline" disabled={!scope.capabilities.canViewLedger || monitor.loading || !asOf || !/^\d+$/.test(horizon)}>Evaluate intercompany obligations</Button></form>
    {horizonData ? <ObligationHorizonPolicy data={horizonData} canManage={scope.capabilities.canManageLedger} onChanged={horizonPolicy.refresh} /> : null}
    {!scope.capabilities.canViewLedger ? <p className="text-sm text-muted-foreground">Ledger report access is required to inspect intercompany obligations.</p> : null}
    <OperationError error={monitor.error} />{monitor.loading ? <p role="status">Reading authoritative agreements, lifecycle, and balance coverage…</p> : null}
    {monitor.data ? <><StatusBanner title={`${monitor.data.status} · ${monitor.data.isComplete ? "Complete observation" : "Incomplete observation"}`} tone={monitor.data.status === "Current" ? "info" : "warning"} detail={`As of ${monitor.data.asOf} · evaluated ${monitor.data.evaluatedAtUtc}`} />
      {monitor.data.findings.length ? <ul className="space-y-2" aria-label="Intercompany advisory findings">{monitor.data.findings.map((finding, index) => <li key={`${finding.code}:${finding.agreementId ?? finding.journalEntryId ?? index}`} className="space-y-1 rounded border border-border p-3 text-sm"><p className="font-semibold">{finding.severity} · {finding.message}</p><p className="text-muted-foreground">{finding.code}{finding.entityId ? ` · ${entityName(finding.entityId)}` : ""}</p><div className="flex flex-wrap gap-3">{finding.agreementId ? <FindingAction code={finding.code} agreementId={finding.agreementId} /> : null}{finding.agreementId ? <Link className="underline underline-offset-4" to={agreementLink(finding.agreementId)}>Inspect agreement {finding.agreementVersion ?? ""}</Link> : null}<SafeDrillThrough href={finding.drillThrough} /></div></li>)}</ul> : <p className="text-sm">No advisory findings in the evaluated population.</p>}
      {monitor.data.balanceSchedule ? <div className="space-y-3"><h4 className="font-semibold">Canonical posted balance schedule</h4><p className="text-sm text-muted-foreground">Amounts and reviewed legacy attribution come from the shared balance schedule. Transaction and functional currencies remain separate.</p><EntityOperationTable label="Intercompany obligation balances" rows={monitor.data.balanceSchedule.rows} getRowId={(row) => [row.ledgerBookId, row.entityId, row.counterpartyEntityId, row.accountingArrangementId, row.accountingArrangementRevisionId, row.chartAccountNodeId, row.role, row.transactionCurrency, row.functionalCurrency, row.intercompanyAgreementId, row.intercompanyAgreementVersion, row.intercompanyAgreementPayloadHash].join(":")} emptyText="No posted intercompany balance rows in this observation." columns={[
        { id: "parties", label: "Posting entity → counterparty", rowHeader: true, render: (row) => `${entityName(row.entityId)} → ${entityName(row.counterpartyEntityId)}` },
        { id: "transaction", label: "Transaction balance", render: (row) => `${row.transactionSignedBalance} ${row.transactionCurrency}` },
        { id: "functional", label: "Functional balance", render: (row) => `${row.functionalSignedBalance} ${row.functionalCurrency}` },
        { id: "mapping", label: "Coverage authority", render: (row) => row.mappingVerified ? "Verified mapping" : "Unresolved mapping" },
        { id: "agreement", label: "Legal revision", render: (row) => row.intercompanyAgreementId ? <Link className="underline underline-offset-4" to={agreementLink(row.intercompanyAgreementId)}>Version {row.intercompanyAgreementVersion}</Link> : "No retained legal revision" },
        { id: "source", label: "Source evidence", render: (row) => <TechnicalDetails label={`${row.journalEntryIds.length} posted journals`}><ul className="space-y-1 break-all text-sm">{row.journalEntryIds.map((journalId) => <li key={journalId}><Link className="underline underline-offset-4" to={`/accounting/journal-entries/detail?${new URLSearchParams({ journalEntryId: journalId, ledgerBookId: row.ledgerBookId, fundProfileId: scope.book.fundProfileId })}`}>{journalId}</Link></li>)}</ul><p className="break-all text-sm">Binding revisions: {row.bindingRevisionIds.join(", ")}</p></TechnicalDetails> }
      ]} />{monitor.data.balanceSchedule.issues.map((issue, index) => <p key={index} className="text-sm text-warning">{issue.code} · {issue.message}</p>)}</div> : <p className="text-sm text-warning">The balance schedule is unavailable; coverage cannot be established from registry membership.</p>}
      <TechnicalDetails label="Guarantee disclosure register"><p className="mb-2 text-sm text-muted-foreground">Disclosure only. Guarantees never satisfy ordinary receivable/payable coverage.</p>{monitor.data.guarantees.length ? <ul className="space-y-3 text-sm">{monitor.data.guarantees.map((agreement) => <li key={agreement.agreementId}><Link className="underline underline-offset-4" to={agreementLink(agreement.agreementId)}>{agreement.code} · {agreement.name}</Link><p>{agreement.currency} · {agreement.effectiveStatus} · applicable version {agreement.applicableRevision?.agreementVersion ?? "None"}</p><p>Beneficiary {agreement.applicableRevision?.terms.terms?.structuredTerms?.guarantee?.beneficiaryReference ?? "Unstructured / unknown"} · limit {agreement.applicableRevision?.terms.terms?.structuredTerms?.guarantee?.limitAmount ?? "Unknown"}</p></li>)}</ul> : <p className="text-sm">No guarantee records in this observation.</p>}</TechnicalDetails>
      <TechnicalDetails label="Observation source versions and fingerprints"><p className="break-all text-sm">{monitor.data.sourceFingerprint}</p><ul className="space-y-1 break-all text-sm">{monitor.data.sourceVersions.map((source, index) => <li key={index}>{source.sourceKind} · {source.sourceId} · version {source.version} · {source.contentHash}</li>)}</ul></TechnicalDetails>
    </> : !request ? <p className="text-sm text-muted-foreground">Choose an as-of date and evaluate to inspect an explicit population.</p> : null}
    <IntercompanyAgreementWorkQueue scope={scope} asOf={asOf} expiryHorizonDays={/^\d+$/.test(horizon) ? Number(horizon) : Number.NaN} />
    {scope.capabilities.canManageLedger ? <LegacyIntercompanyCoverageReview scope={scope} asOf={asOf} onSaved={() => { setRequest(null); }} /> : null}
  </section>;
}
