import { useCallback, useEffect, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { formatCurrencyAmount, formatNumber, formatRatioAsPercent, VALUE_STATE_LABELS } from "@/lib/format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import {
  deploymentDraftEndpoint, deploymentDraftRevisionsEndpoint, deploymentDraftWithdrawalsEndpoint, workstationRunDeploymentDraftsEndpoint
} from "@/lib/workstation-endpoints.strategy-lifecycle";
import type {
  CreateStrategyDeploymentDraftRequest, LossToleranceAction, ReviseStrategyDeploymentDraftRequest, StrategyDeploymentDraft,
  StrategyDeploymentDraftRevision, StrategyRunApprovedDeployment, StrategyRunDeploymentDrafts
} from "@/types";
import {
  buildDeploymentDraft, draftErrorMessages, DRAFT_READINESS, DRAFT_SEVERITY, LOSS_TOLERANCE_ACTION, lossToleranceActionLabel, type DeploymentDraftForm
} from "./strategy-screen.deployment-draft.format";

const TEXTAREA = "mt-1 min-h-16";
const UNAVAILABLE = "The deployment drafts for this run are unavailable.";

function isRunDrafts(value: unknown): value is StrategyRunDeploymentDrafts {
  const candidate = value as Partial<StrategyRunDeploymentDrafts> | null | undefined;
  return Boolean(candidate) && Array.isArray(candidate?.draftsFromThisRun) && Array.isArray(candidate?.notes);
}

function isDraft(value: unknown): value is StrategyDeploymentDraft {
  const candidate = value as Partial<StrategyDeploymentDraft> | null | undefined;
  return Boolean(candidate) && typeof candidate?.draftId === "string" && Boolean(candidate?.current) && Boolean(candidate?.capital) &&
    Array.isArray(candidate?.findings) && Array.isArray(candidate?.parameters);
}

function formatDay(value: string): string {
  const parsed = new Date(value);
  return Number.isNaN(parsed.getTime()) ? value : parsed.toISOString().slice(0, 10);
}

/** An amount that is not retained is named as unavailable. It is never shown as zero. */
function amount(value: number | null, currency: string | null): string {
  return value === null ? VALUE_STATE_LABELS.unavailable : formatCurrencyAmount(value, currency, { showCode: Boolean(currency) });
}

function Errors({ messages }: { messages: string[] }) {
  if (messages.length === 0) return null;
  return (
    <ul role="alert" className="mt-2 list-disc space-y-1 pl-5 text-sm text-foreground">
      {messages.map((message) => <li key={message}>{message}</li>)}
    </ul>
  );
}

function Fact({ label, value }: { label: string; value: string }) {
  return <div><dt className="text-xs text-muted-foreground">{label}</dt><dd className="tabular-nums text-foreground">{value}</dd></div>;
}

function formOf(revision: StrategyDeploymentDraftRevision | null): DeploymentDraftForm {
  return {
    name: revision?.name ?? "",
    plannedCapital: revision ? String(revision.plannedCapital) : "",
    currency: revision?.currency ?? "",
    lossTolerance: revision?.lossTolerance === null || revision?.lossTolerance === undefined ? "" : String(revision.lossTolerance),
    lossToleranceAction: revision?.lossToleranceAction ?? "warn",
    feedReference: revision?.feedReference ?? "",
    evaluationSchedule: revision?.evaluationSchedule ?? "",
    parameterChanges: Object.entries(revision?.parameterOverrides ?? {}).map(([key, value]) => `${key}=${value}`).join("\n"),
    notes: revision?.notes ?? ""
  };
}

/** The fields of one wording. Used to write the first wording and to revise it. */
function DraftFields({ form, onChange, idPrefix }: { form: DeploymentDraftForm; onChange: (next: DeploymentDraftForm) => void; idPrefix: string }) {
  const set = (key: keyof DeploymentDraftForm) => (event: { target: { value: string } }) => onChange({ ...form, [key]: event.target.value });
  return (
    <>
      <label className="block">Name<Input aria-label={`${idPrefix} name`} value={form.name} maxLength={200} required onChange={set("name")} /></label>
      <div className="grid gap-2 sm:grid-cols-3">
        <label>Planned capital<Input aria-label={`${idPrefix} planned capital`} inputMode="decimal" value={form.plannedCapital} required onChange={set("plannedCapital")} /></label>
        <label>Currency code (blank states none)<Input aria-label={`${idPrefix} currency`} value={form.currency} maxLength={3} onChange={set("currency")} /></label>
        <label>Loss tolerance (blank states none)<Input aria-label={`${idPrefix} loss tolerance`} inputMode="decimal" value={form.lossTolerance} onChange={set("lossTolerance")} /></label>
      </div>
      <label className="block">When the run passes its loss tolerance
        <Select aria-label={`${idPrefix} loss tolerance action`} value={form.lossToleranceAction}
          onChange={(event) => onChange({ ...form, lossToleranceAction: event.target.value as LossToleranceAction })}>
          <option value="warn">{LOSS_TOLERANCE_ACTION.warn}: it keeps trading and is listed for review</option>
          <option value="pause">{LOSS_TOLERANCE_ACTION.pause}: it places no new orders until someone resumes it</option>
        </Select>
      </label>
      {form.lossToleranceAction === "pause" ? (
        <p className="text-xs text-muted-foreground">
          The loss is measured between day closes, so the pause comes with the first price of the next day. Open orders and positions stay as they are.
          After someone resumes the run, only a larger measured loss pauses it again; a loss after a restart with open positions cannot be measured.
        </p>
      ) : null}
      <div className="grid gap-2 sm:grid-cols-2">
        <label>Market data feed<Input aria-label={`${idPrefix} feed`} value={form.feedReference} maxLength={200} onChange={set("feedReference")} /></label>
        <label>Evaluation schedule<Input aria-label={`${idPrefix} schedule`} value={form.evaluationSchedule} maxLength={200} onChange={set("evaluationSchedule")} /></label>
      </div>
      <label className="block">Parameter changes, one name=value per line
        <TextArea rows={2} aria-label={`${idPrefix} parameter changes`} className={TEXTAREA} value={form.parameterChanges} onChange={set("parameterChanges")} />
      </label>
      <label className="block">Notes
        <TextArea rows={2} aria-label={`${idPrefix} notes`} className={TEXTAREA} value={form.notes} maxLength={4000} onChange={set("notes")} />
      </label>
    </>
  );
}

function ReviseForm({ draft, onChanged }: { draft: StrategyDeploymentDraft; onChanged: () => void }) {
  const [form, setForm] = useState<DeploymentDraftForm>(() => formOf(draft.current));
  const [reason, setReason] = useState("");
  const [withdrawReason, setWithdrawReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [errors, setErrors] = useState<string[]>([]);

  async function revise(event: FormEvent) {
    event.preventDefault();
    const built = buildDeploymentDraft(form);
    if (!built.draft) { setErrors(built.errors); return; }
    setBusy(true); setErrors([]);
    const request: ReviseStrategyDeploymentDraftRequest = {
      ...built.draft, fundAccountId: draft.current.fundAccountId, expectedRevision: draft.current.revision, reason
    };
    try {
      await apiPostJson<unknown>(deploymentDraftRevisionsEndpoint(draft.draftId), request, { allowDevelopmentFallback: false });
      setReason("");
      onChanged();
    } catch (error) {
      setErrors(draftErrorMessages(error, "The revision was not recorded."));
    } finally {
      setBusy(false);
    }
  }

  async function withdraw() {
    setBusy(true); setErrors([]);
    try {
      await apiPostJson<unknown>(deploymentDraftWithdrawalsEndpoint(draft.draftId), { reason: withdrawReason }, { allowDevelopmentFallback: false });
      onChanged();
    } catch (error) {
      setErrors(draftErrorMessages(error, "The draft was not withdrawn."));
    } finally {
      setBusy(false);
    }
  }

  return (
    <details className="rounded-md border border-border/60 px-3 py-2">
      <summary className="cursor-pointer text-sm font-medium text-foreground">Revise or withdraw</summary>
      <form onSubmit={(event) => void revise(event)} className="mt-2 space-y-2 text-sm">
        <DraftFields form={form} onChange={setForm} idPrefix="Revision" />
        <label className="block">Reason for the revision
          <TextArea rows={2} aria-label="Reason for the revision" className={TEXTAREA} value={reason} required maxLength={2000} onChange={(event) => setReason(event.target.value)} />
        </label>
        <p className="text-xs text-muted-foreground">A revision is bound to the source run as it is retained now. Earlier wordings are kept.</p>
        <Button type="submit" size="sm" disabled={busy || !reason.trim()}>{busy ? "Recording…" : "Record revision"}</Button>
      </form>
      <div className="mt-3 space-y-2 border-t border-border/40 pt-2 text-sm">
        <label className="block">Reason for withdrawing
          <Input aria-label="Reason for withdrawing the draft" value={withdrawReason} maxLength={2000} onChange={(event) => setWithdrawReason(event.target.value)} />
        </label>
        <p className="text-xs text-muted-foreground">Withdrawing keeps the wordings. It cancels no promotion, stops no run and touches no order.</p>
        <Button type="button" size="sm" variant="outline" disabled={busy || !withdrawReason.trim()} onClick={() => void withdraw()}>Withdraw draft</Button>
      </div>
      <Errors messages={errors} />
    </details>
  );
}

function DraftCard({ draft, onChanged, readOnly }: { draft: StrategyDeploymentDraft; onChanged: () => void; readOnly?: boolean }) {
  const readiness = DRAFT_READINESS[draft.readiness] ?? { label: draft.readiness, severity: "info" as const };
  const currency = draft.current.currency;
  const capital = draft.capital;
  return (
    <li aria-label={`Deployment draft ${draft.current.name}`} className="space-y-2 rounded-md border border-border/70 bg-secondary/20 px-3 py-3">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <span className="text-sm font-semibold text-foreground">{draft.current.name}</span>
        <StatusBadge status={readiness.severity} label={readiness.label} />
      </div>
      <p className="text-xs text-muted-foreground">
        Towards {draft.targetMode} · revision {draft.current.revision} · {draft.current.revisedBy} · {formatDay(draft.current.revisedAt)}
      </p>
      <p className="text-sm text-foreground">{draft.readinessDetail}</p>
      <dl className="grid gap-2 text-sm sm:grid-cols-3">
        <Fact label="Planned capital" value={amount(capital.plannedCapital, currency)} />
        <Fact label="Source run capital" value={amount(capital.sourceCapital, currency)} />
        <Fact label="Planned ÷ source" value={capital.capitalRatio === null ? VALUE_STATE_LABELS.unavailable : `${formatNumber(capital.capitalRatio, { maximumFractionDigits: 4 })}×`} />
        <Fact label="Source run largest drawdown" value={capital.sourceMaxDrawdownFraction === null ? VALUE_STATE_LABELS.unavailable : formatRatioAsPercent(capital.sourceMaxDrawdownFraction, { maximumFractionDigits: 2 })} />
        <Fact label="That drawdown at planned capital" value={amount(capital.drawdownAtPlannedCapital, currency)} />
        <Fact label="Stated loss tolerance" value={capital.lossTolerance === null ? "Not stated" : amount(capital.lossTolerance, currency)} />
        <Fact label="Past the loss tolerance" value={lossToleranceActionLabel(draft.current)} />
        <Fact label="Market data feed" value={draft.current.feedReference ?? "Not stated"} />
        <Fact label="Evaluation schedule" value={draft.current.evaluationSchedule ?? "Not stated"} />
        <Fact label="Fund account" value={draft.current.fundAccountId ?? "Not stated"} />
      </dl>
      {draft.parameters.length > 0 ? (
        <ul aria-label="Parameter changes" className="space-y-1 text-xs">
          {draft.parameters.map((parameter) => (
            <li key={parameter.key} className="flex flex-wrap items-center justify-between gap-2 border-t border-border/40 pt-1">
              <span className="font-mono text-foreground">{parameter.key} = {parameter.requestedValue}</span>
              <span className="text-muted-foreground">
                {parameter.coveredBySource ? "Same as the source run" : `Source run: ${parameter.sourceValue ?? "not a parameter"}`}
              </span>
            </li>
          ))}
        </ul>
      ) : null}
      <ul aria-label="Findings" className="space-y-1 text-xs">
        {draft.findings.map((finding) => {
          const badge = DRAFT_SEVERITY[finding.severity] ?? { label: finding.severity, severity: "info" as const };
          return (
            <li key={`${finding.code}:${finding.summary}`} aria-label={`${badge.label}: ${finding.summary}`} className="border-t border-border/40 pt-1">
              <div className="flex flex-wrap items-start justify-between gap-2">
                <span className="text-foreground">{finding.summary}</span>
                <StatusBadge status={badge.severity} label={badge.label} />
              </div>
              {finding.detail ? <p className="text-muted-foreground">{finding.detail}</p> : null}
            </li>
          );
        })}
      </ul>
      {draft.evidenceReference ? (
        <p className="text-xs text-muted-foreground">
          To cite this revision, add this to the promotion approval&apos;s evidence references:{" "}
          <span className="break-all font-mono text-foreground">{draft.evidenceReference}</span>
        </p>
      ) : null}
      {draft.approval ? (
        <p className="text-xs text-muted-foreground">
          Promotion <span className="font-mono">{draft.approval.promotionId}</span> cited revision {draft.approval.citedRevision}
          {draft.approval.targetRunId ? <> and created run <span className="break-all font-mono">{draft.approval.targetRunId}</span></> : null}.
        </p>
      ) : null}
      {draft.status === "withdrawn" ? (
        <p className="text-xs text-muted-foreground">Withdrawn by {draft.withdrawnBy} · {draft.withdrawnAt ? formatDay(draft.withdrawnAt) : ""} · {draft.withdrawalReason}</p>
      ) : !readOnly && <ReviseForm key={draft.current.revision} draft={draft} onChanged={onChanged} />}
      {draft.revisions.length > 1 ? (
        <details className="text-xs text-muted-foreground">
          <summary className="cursor-pointer">Earlier wordings ({draft.revisions.length - 1})</summary>
          <ul className="mt-1 space-y-1">
            {draft.revisions.slice(1).map((revision) => (
              <li key={revision.revision}>
                Revision {revision.revision} · {amount(revision.plannedCapital, revision.currency)} · {revision.revisedBy} · {formatDay(revision.revisedAt)}
              </li>
            ))}
          </ul>
        </details>
      ) : null}
      <p className="text-xs text-muted-foreground">{draft.authority}</p>
    </li>
  );
}

function ApprovedUnder({ approved }: { approved: StrategyRunApprovedDeployment }) {
  const revision = approved.revision;
  return (
    <div aria-label="Deployment this run was approved under" className="mt-2 space-y-2 rounded-md border border-border/70 bg-secondary/20 px-3 py-3 text-sm">
      <p className="text-foreground">
        Promotion <span className="font-mono">{approved.promotionId}</span> cited revision {approved.citedRevision} of draft{" "}
        <span className="font-mono">{approved.draftId}</span>.
      </p>
      {!revision ? <p role="status" className="text-muted-foreground">The cited wording can no longer be read.</p> : (
        <dl className="grid gap-2 sm:grid-cols-3">
          <Fact label="Name" value={revision.name} />
          <Fact label="Planned capital" value={amount(revision.plannedCapital, revision.currency)} />
          <Fact label="Stated loss tolerance" value={revision.lossTolerance === null ? "Not stated" : amount(revision.lossTolerance, revision.currency)} />
          <Fact label="Past the loss tolerance" value={lossToleranceActionLabel(revision)} />
          <Fact label="Market data feed" value={revision.feedReference ?? "Not stated"} />
          <Fact label="Evaluation schedule" value={revision.evaluationSchedule ?? "Not stated"} />
          <Fact label="Written by" value={`${revision.revisedBy} · ${formatDay(revision.revisedAt)}`} />
        </dl>
      )}
      {approved.revisedSinceApproval ? (
        <p className="text-xs text-muted-foreground">
          The draft is now at revision {approved.latestRevision}. The later wording was not approved and does not describe this run.
        </p>
      ) : null}
      <p className="text-xs text-muted-foreground">
        The draft was retained for the approver. This run kept its source run&apos;s parameters and fund account; the planned capital, feed and schedule are not enforced. The choice for a passed loss tolerance is.
      </p>
    </div>
  );
}

function CreateForm({ runId, target, onChanged }: { runId: string; target: string; onChanged: () => void }) {
  const [form, setForm] = useState<DeploymentDraftForm>(() => formOf(null));
  const [busy, setBusy] = useState(false);
  const [errors, setErrors] = useState<string[]>([]);

  async function submit(event: FormEvent) {
    event.preventDefault();
    const built = buildDeploymentDraft(form);
    if (!built.draft) { setErrors(built.errors); return; }
    setBusy(true); setErrors([]);
    const request: CreateStrategyDeploymentDraftRequest = { ...built.draft, sourceRunId: runId };
    try {
      await apiPostJson<unknown>(UI_API_ROUTES.DeploymentDrafts, request, { allowDevelopmentFallback: false });
      // Cleared so a second click cannot record the same draft twice.
      setForm(formOf(null));
      onChanged();
    } catch (error) {
      setErrors(draftErrorMessages(error, "The draft was not recorded."));
    } finally {
      setBusy(false);
    }
  }

  return (
    <details className="mt-2 rounded-md border border-border/60 px-3 py-2">
      <summary className="cursor-pointer text-sm font-medium text-foreground">Draft a {target} deployment from this run</summary>
      <form onSubmit={(event) => void submit(event)} className="mt-2 space-y-2 text-sm">
        <DraftFields form={form} onChange={setForm} idPrefix="Draft" />
        <p className="text-xs text-muted-foreground">Saving a draft approves nothing, starts nothing and reserves no capital.</p>
        <Button type="submit" size="sm" disabled={busy}>{busy ? "Recording…" : "Save draft"}</Button>
        <Errors messages={errors} />
      </form>
    </details>
  );
}

/**
 * The deployment drafts that concern a run: the wording its promotion cited, and the drafts
 * written from it, each read against the run now. A draft is a record for the approver; saving,
 * revising or withdrawing one approves nothing, starts nothing and sends nothing.
 */
export function StrategyRunDeploymentDraftPanel({ runId, mode, readOnly, onReview, headingLevel = 5 }: {
  runId: string; mode: "research" | "paper" | "live"; readOnly?: boolean;
  onReview?: (runId: string, warnings: string[]) => void;
  headingLevel?: 4 | 5;
}) {
  const Heading = headingLevel === 4 ? "h4" : "h5";
  const [links, setLinks] = useState<StrategyRunDeploymentDrafts | null>(null);
  const [drafts, setDrafts] = useState<StrategyDeploymentDraft[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [version, setVersion] = useState(0);
  const reload = useCallback(() => setVersion((current) => current + 1), []);

  useEffect(() => { setLinks(null); setDrafts([]); }, [runId]);

  useEffect(() => {
    setError(null);
    const controller = new AbortController();
    const options = { signal: controller.signal, allowDevelopmentFallback: false };
    void (async () => {
      try {
        const next = await apiGetJson<unknown>(workstationRunDeploymentDraftsEndpoint(runId), options);
        if (controller.signal.aborted) return;
        if (!isRunDrafts(next) || next.runId !== runId) { setError(UNAVAILABLE); return; }
        const loaded = await Promise.all(next.draftsFromThisRun.map((summary) =>
          apiGetJson<unknown>(deploymentDraftEndpoint(summary.draftId), options).catch(() => null)));
        if (controller.signal.aborted) return;
        setDrafts(loaded.flatMap((draft, index) => isDraft(draft) && draft.sourceRunId === runId &&
          draft.draftId === next.draftsFromThisRun[index].draftId ? [draft] : []));
        setLinks(next);
      } catch {
        if (!controller.signal.aborted) setError(UNAVAILABLE);
      }
    })();
    return () => controller.abort();
  }, [runId, version]);

  const unread = links ? links.draftsFromThisRun.length - drafts.length : 0;
  useEffect(() => {
    if (!onReview || (!error && !links)) return;
    const warnings = drafts.flatMap(draft => [
      ...(draft.readiness === "blocked" || draft.readiness === "gate-blocked" ? [draft.current.name + " · " + draft.readinessDetail] : []),
      ...draft.findings.filter(item => item.severity !== "information").map(item => item.summary)
    ]);
    if (error) warnings.push(error);
    if (unread) warnings.push(unread + " deployment drafts could not be read.");
    if (links?.approvalUnreadable) warnings.push("The approval for this run could not be read.");
    onReview(runId, warnings);
  }, [drafts, error, links, onReview, runId, unread]);
  return (
    <section aria-label="Deployment drafts" className="mt-4 border-t border-border/60 pt-3">
      <Heading className="text-sm font-semibold text-foreground">Deployment drafts</Heading>
      {error ? <p role="status" aria-live="polite" className="mt-2 text-sm text-muted-foreground">{error}</p>
        : !links ? <p role="status" aria-live="polite" className="mt-2 text-sm text-muted-foreground">Loading deployment drafts…</p>
        : <>
          {links.approvedUnder ? <ApprovedUnder approved={links.approvedUnder} /> : null}
          {drafts.length > 0 ? (
            <ul aria-label="Drafts from this run" className="mt-2 space-y-3">
              {drafts.map((draft) => <DraftCard key={draft.draftId} draft={draft} onChanged={reload} readOnly={readOnly} />)}
            </ul>
          ) : mode !== "live" && links.draftsFromThisRun.length === 0 ? (
            <p role="status" aria-live="polite" className="mt-2 text-sm text-muted-foreground">No deployment has been drafted from this run.</p>
          ) : null}
          {unread > 0 ? <p role="status" className="mt-2 text-sm text-muted-foreground">{unread} draft{unread === 1 ? "" : "s"} from this run could not be read.</p> : null}
          {!readOnly && mode !== "live" ? <CreateForm key={runId} runId={runId} target={mode === "research" ? "paper" : "live"} onChanged={reload} /> : null}
          {links.notes.map((note) => <p key={note} className="mt-2 text-xs text-muted-foreground">{note}</p>)}
        </>}
    </section>
  );
}
