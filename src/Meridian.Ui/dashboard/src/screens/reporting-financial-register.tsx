import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TimeText } from "@/components/ui/time-text";
import { loadImpactRegister, recordImpactDecision } from "@/lib/reporting-financial-impact-api";
import { secureReportingArtifactDownloadPath } from "@/lib/reporting-governance-routes";
import { redactReportingCredentialText as redact } from "@/lib/reporting-link-safety";
import type { ImpactRevision } from "@/types/reporting-financial-impact";
import type { GovernedReportingRun } from "@/types/reporting-governance";
import { RetainedCorrection } from "@/screens/reporting-financial-correction";
import { EvidenceDisclosure, EvidenceStatus, EvidenceTable, FinancialNotice, ReportLink, useRetainedEvidence } from "@/screens/reporting-financial-evidence";

const decisions = new Map([
  ["Confirm", "Confirm the publication is affected"],
  ["Remediate", "Start remediation"],
  ["SubmitReview", "Submit the approved replacement for review"],
  ["SubmitDisposition", "Submit a materiality disposition for review"],
  ["Complete", "Complete independent replacement review"],
  ["Document", "Document the materiality disposition"],
  ["Return", "Return to the preparer"],
  ["Reassess", "Reassess with a retained preview"]
]);

export function FinancialImpactRegisterPanel({ run }: { run: Pick<GovernedReportingRun, "runId" | "restatementOfRunId"> }) {
  return <EvidenceDisclosure label="Correction and restatement register">
    <ImpactRegisterReader run={run} />
  </EvidenceDisclosure>;
}

function ImpactRegisterReader({ run }: { run: Pick<GovernedReportingRun, "runId" | "restatementOfRunId"> }) {
  const load = (signal: AbortSignal) => loadImpactRegister(run.runId, signal);
  const register = useRetainedEvidence(load);
  const [notice, setNotice] = useState("");
  const groups = new Map<string, ImpactRevision[]>();
  for (const row of register.data?.history ?? []) {
    const prior = groups.get(row.impactId) ?? [];
    prior.push(row);
    groups.set(row.impactId, prior);
  }
  const refresh = () => void register.run(load);
  return <div className="space-y-3">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <p className="max-w-prose text-sm text-muted-foreground">All visible correction histories in this reporting series.
        An unresolved review can block replacement release. The release authority checks the entire series.</p>
      <Button type="button" variant="outline" size="sm" onClick={refresh} disabled={register.busy}>Refresh register</Button>
    </div>
    {notice ? <p role="status" className="text-sm">{notice}</p> : null}
    <EvidenceStatus state={register} retry={refresh} />
    {register.data && !groups.size ? <p role="status" className="text-sm">No correction reviews are visible in this series.</p> : null}
    {[...groups].map(([id, history]) => {
      const row = history[history.length - 1];
      const available = register.data?.actions.find(item => item.impactId === id && item.expectedVersion === row.version);
      const allowed = available?.decisions.filter(value => decisions.has(value)) ?? [];
      return <section key={row.revisionHash} className="space-y-3 rounded-sm border border-border p-3">
        <FinancialNotice tone={["Completed", "Documented"].includes(row.status) ? "info" : "warning"}
          title={`${row.status} · ${redact(row.correctionReference)} · ${row.scope.periodId}`}
          detail={<>Assigned to {redact(row.owner)} · {redact(row.requiredAction)}<br />
            Publication {row.publication.revision} · <ReportLink runId={row.publication.runId} />
            {row.replacementRunId ? <> · Replacement · <ReportLink runId={row.replacementRunId} /></> : null}</>} />
        {row.materiality ? <p className="break-all text-sm">{redact(row.materiality.policyId)} · policy version {row.materiality.version}
          {" · "}{row.materiality.outcome} · {row.materiality.currency} · {row.materiality.policyHash}</p> : null}
        <p className="text-sm">Latest decision by {redact(row.actor)} on <TimeText value={row.atUtc} precision="second" /> · {redact(row.note)}</p>
        <EvidenceDisclosure label="Inspect retained correction preview">
          <RetainedCorrection simulationId={row.simulationId} />
        </EvidenceDisclosure>
        <EvidenceDisclosure label="Original publication and governed evidence">
          <div className="space-y-2 break-all text-xs">
            <p>Journal · {row.journalEntryId}</p>
            <p>Source report · <ReportLink runId={row.simulationRunId} /></p>
            <p>Publication snapshot · {row.publication.snapshotHash}</p>
            <p>Release manifest · {row.publication.manifestHash}</p>
            {row.publication.artifacts.map(artifact => <p key={artifact.artifactId}>
              <a className="text-primary underline underline-offset-2"
                href={secureReportingArtifactDownloadPath(row.publication.runId, artifact.artifactId)}>
                Download governed evidence · {redact(artifact.artifactId)}
              </a> · {artifact.byteLength} bytes · SHA-256 {artifact.artifactHash}
            </p>)}
          </div>
        </EvidenceDisclosure>
        <EvidenceDisclosure label={`Decision history · ${history.length} revisions`}>
          <EvidenceTable id="impact-history" title="Append-only correction decisions" source={row.revisionHash} rows={history} fields={[
            { label: "Revision", value: item => `${item.version} · ${item.status}` },
            { label: "Decision", value: item => item.decision },
            { label: "Operator", value: item => item.actor },
            { label: "Timestamp", value: item => item.atUtc },
            { label: "Review note", value: item => item.note },
            { label: "Evidence", value: item => item.evidenceReference },
            { label: "Revision hash", value: item => item.revisionHash }
          ]} />
        </EvidenceDisclosure>
        {allowed.length ? <DecisionEditor row={row} allowed={allowed} run={run}
          onRecorded={updated => {
            setNotice(`Recorded ${updated.decision} for ${redact(updated.correctionReference)} at revision ${updated.version}.`);
            refresh();
          }} /> : <p className="text-sm text-muted-foreground">No decision is available to you on this revision.</p>}
      </section>;
    })}
  </div>;
}

function DecisionEditor({ row, allowed, run, onRecorded }: {
  row: ImpactRevision; allowed: string[]; run: Pick<GovernedReportingRun, "runId" | "restatementOfRunId">; onRecorded: (row: ImpactRevision) => void;
}) {
  const [decision, setDecision] = useState("");
  const [note, setNote] = useState("");
  const [simulation, setSimulation] = useState("");
  const [replacement, setReplacement] = useState(run.restatementOfRunId === row.publication.runId ? run.runId : "");
  const save = useRetainedEvidence<ImpactRevision>();
  const submitting = decision === "SubmitReview";
  const reassessing = decision === "Reassess";
  const valid = allowed.includes(decision) && note.trim() && (!submitting || replacement.trim()) && (!reassessing || simulation.trim());
  async function record() {
    if (!valid) return;
    const updated = await save.run(signal => recordImpactDecision({
      runId: row.publication.runId, impactId: row.impactId, expectedVersion: row.version, decision, note: note.trim(),
      ...(submitting ? { replacementRunId: replacement.trim() } : {}),
      ...(reassessing ? { simulationId: simulation.trim() } : {})
    }, signal));
    if (updated) onRecorded(updated);
  }
  return <fieldset className="space-y-3" disabled={save.busy}>
    <legend className="text-sm font-medium">Record a decision on revision {row.version}</legend>
    <label className="grid gap-1 text-sm">Review action
      <Select value={decision} onChange={event => { save.reset(); setDecision(event.target.value); setNote(""); }}>
        <option value="">Choose a review action</option>
        {allowed.map(value => <option key={value} value={value}>{decisions.get(value)}</option>)}
      </Select>
    </label>
    {submitting ? <label className="grid gap-1 text-sm">Approved replacement run ID
      <Input maxLength={256} value={replacement} onChange={event => setReplacement(event.target.value)} />
    </label> : null}
    {reassessing ? <label className="grid gap-1 text-sm">Retained preview ID for the same journal and source report
      <Input maxLength={64} value={simulation} onChange={event => setSimulation(event.target.value)} />
    </label> : null}
    {decision === "SubmitDisposition" ? <p className="text-sm text-muted-foreground">Every changed measure needs a current,
      exact preview and an applicable threshold. An independent reviewer must verify the disposition.</p> : null}
    {decision ? <label className="grid gap-1 text-sm">Review note
      <Input maxLength={1000} value={note} onChange={event => setNote(event.target.value)} />
    </label> : null}
    <Button type="button" size="sm" disabled={!valid} busy={save.busy} onClick={() => void record()}>Record decision</Button>
    <EvidenceStatus state={save} />
    {save.error ? <p className="text-sm text-muted-foreground">Refresh the register and check the latest decision before retrying.</p> : null}
  </fieldset>;
}
