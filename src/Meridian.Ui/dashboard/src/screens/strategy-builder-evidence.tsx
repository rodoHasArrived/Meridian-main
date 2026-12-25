// Retained research for the saved definition: the thesis behind it, research the server ran and
// kept for the saved revision, later re-runs, and a review of whether that revision has the
// evidence expected before deployment is prepared. The review approves nothing and grants no
// authority to trade.
import { LocalDateText } from "@/components/ui/local-date-text";
import { useId, useMemo, useState } from "react";
import { RotateCcw, Save } from "lucide-react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { TextArea } from "@/components/ui/text-area";
import { StatusBadge } from "@/design-system/status";
import { formatTimestamp } from "@/lib/format";
import type { StrategyBuilderEvidenceEntry, StrategyBuilderReadinessReview } from "@/types";
import type { StrategyBuilderEvidenceState } from "@/screens/strategy-builder-evidence.state";
import {
  describeApplicability,
  describeCheck,
  describeOutcome,
  describeRequirementStatus,
  describeSuperseded,
  describeThesisHistory,
  describeUnreadable,
  evidenceHeadline,
  evidenceKindLabel,
  EVIDENCE_KINDS,
  recordButtonLabel,
  SAVE_FIRST_EMPTY_STATE,
  shortRevision,
  type ThesisForm
} from "@/screens/strategy-builder-evidence.view-model";
import { StrategyBuilderHistoryPanel } from "@/screens/strategy-builder-history";
import { DatasetScope, SourceImpact, SourceScope } from "@/screens/strategy-builder-source-impact";
import { WalkForwardAnalysis } from "@/screens/strategy-builder-study-results";
import { NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";

const THESIS_FIELDS: Array<{ key: keyof ThesisForm; label: string; hint?: string; multiline: boolean }> = [
  { key: "rationale", label: "Why should this earn a return?", multiline: true },
  { key: "expectedEdge", label: "Where is the return expected to come from?", multiline: true },
  { key: "falsificationCriterion", label: "What result would mean the idea is wrong?", hint: "Write it before reading the research.", multiline: true },
  { key: "benchmark", label: "Benchmark (optional)", multiline: false },
  { key: "horizon", label: "Horizon (optional)", multiline: false }
];

export function StrategyBuilderEvidencePanel({ evidence, onRunAdded }: { evidence: StrategyBuilderEvidenceState; onRunAdded?: () => unknown }) {
  const { file } = evidence;
  return (
    <Card role="region" aria-label="Retained research" className="min-w-0" data-testid="strategy-builder-evidence">
      <CardHeader>
        <CardTitle>Retained research</CardTitle>
        <CardDescription>
          Keep the thesis and the research behind the saved definition. The server runs each study on the saved revision itself and
          keeps the result; research on a revision that trades differently does not count toward this one.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4 p-4">
        {evidence.definitionId === null ? (
          <p className="text-sm text-muted-foreground">{SAVE_FIRST_EMPTY_STATE}</p>
        ) : (
          <>
            <div aria-live="polite">
              {evidence.notice ? (
                <p role={evidence.notice.tone === "success" ? "status" : "alert"}
                  className={evidence.notice.tone === "danger" ? "text-sm text-danger" : evidence.notice.tone === "warning" ? "text-sm text-warning" : "text-sm text-muted-foreground"}>
                  {evidence.notice.text}
                </p>
              ) : null}
            </div>
            {evidence.loading ? <p className="text-sm text-muted-foreground">Loading retained research.</p> : null}
            {evidence.loadError ? <p role="alert" className="text-sm text-danger">{evidence.loadError}</p> : null}
            {file && describeUnreadable(file.unreadableRecords) ? (
              <Callout tone="warning" title="Some records could not be read">{describeUnreadable(file.unreadableRecords)}</Callout>
            ) : null}
            {file ? <ReviewSection review={file.review} /> : null}
            <ThesisSection evidence={evidence} />
            <RecordSection evidence={evidence} />
            {file ? <EvidenceTable evidence={evidence} entries={file.evidence} onRunAdded={onRunAdded} /> : null}
          </>
        )}
      </CardContent>
    </Card>
  );
}

function ReviewSection({ review }: { review: StrategyBuilderReadinessReview }) {
  const outcome = describeOutcome(review.outcome);
  const superseded = describeSuperseded(review.supersededEvidence);
  const changes = review.changesSinceSupersededRevision ?? [];
  return (
    <section aria-label="Readiness review" className="min-w-0 space-y-3" data-testid="strategy-builder-readiness">
      <div className="flex flex-wrap items-center gap-2">
        <h4 className="text-sm font-semibold text-foreground">Readiness review</h4>
        <StatusBadge status={outcome.status} label={outcome.label} />
        <span className="text-xs text-muted-foreground">Evidence older than {review.maxEvidenceAgeDays} days is reported stale.</span>
      </div>
      <Callout tone="info" title="Not an approval">{review.authority}</Callout>
      <ul className="space-y-2">
        {review.requirements.map((requirement) => {
          const status = describeRequirementStatus(requirement.status);
          return (
            <li key={requirement.id} className="min-w-0 rounded-[2px] border border-border/70 px-3 py-2" data-testid={`readiness-${requirement.id}`}>
              <div className="flex flex-wrap items-center gap-2">
                <StatusBadge status={status.status} label={status.label} />
                <span className="text-sm font-medium text-foreground">{requirement.title}</span>
                <span className="text-xs text-muted-foreground">{requirement.mandatory ? "Required" : "Advisory"}</span>
              </div>
              <p className="mt-1 text-sm leading-5 text-muted-foreground">{requirement.detail}</p>
            </li>
          );
        })}
      </ul>
      {superseded ? (
        <div className="min-w-0 space-y-1" data-testid="strategy-builder-superseded">
          <p className="text-sm text-foreground">
            {superseded}
            {review.supersededRevision ? <> Latest earlier revision: <code className="font-mono">{shortRevision(review.supersededRevision)}</code>.</> : null}
          </p>
          {changes.length > 0 ? (
            <>
              <p className="text-xs font-medium text-muted-foreground">What changed since that revision</p>
              <ul className="list-disc space-y-0.5 pl-5 text-sm leading-5 text-foreground">
                {changes.map((change, index) => (
                  <li key={`${index}-${change.area}-${change.detail}`}>
                    <span className="font-medium">{change.area}:</span> {change.detail}
                    {change.economic ? null : <> <span className="text-xs text-muted-foreground">(label only)</span></>}
                  </li>
                ))}
              </ul>
            </>
          ) : null}
        </div>
      ) : null}
    </section>
  );
}

function ThesisSection({ evidence }: { evidence: StrategyBuilderEvidenceState }) {
  const id = useId();
  const { thesisForm, thesisErrors, updateThesisForm, file } = evidence;
  const history = describeThesisHistory(file?.thesisHistory.length ?? 0);
  const recorded = file?.thesis ?? null;
  return (
    <form className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 p-3" aria-label="Thesis" noValidate
      onSubmit={(event) => {
        event.preventDefault();
        evidence.saveThesis();
      }}>
      <h4 className="text-sm font-semibold text-foreground">Thesis</h4>
      <p className="text-xs leading-5 text-muted-foreground">
        {recorded
          ? <>Version {recorded.sequence}, recorded {formatTimestamp(recorded.recordedAt)} by {recorded.recordedBy}. {history}</>
          : "No thesis is recorded yet. Saving records a new version; earlier versions are kept."}
      </p>
      {THESIS_FIELDS.map((field) => {
        const error = thesisErrors[field.key];
        const describedBy = [field.hint ? `${id}-${field.key}-hint` : null, error ? `${id}-${field.key}-error` : null].filter(Boolean).join(" ") || undefined;
        return (
          <div key={field.key} className={field.multiline ? "min-w-0" : "min-w-0 max-w-sm"}>
            <label htmlFor={`${id}-${field.key}`} className="mb-1 block text-xs font-medium text-muted-foreground">{field.label}</label>
            {field.multiline ? (
              <TextArea id={`${id}-${field.key}`} rows={2} value={thesisForm[field.key]} aria-invalid={error ? true : undefined}
                aria-describedby={describedBy} onChange={(event) => updateThesisForm({ [field.key]: event.target.value })} />
            ) : (
              <Input id={`${id}-${field.key}`} value={thesisForm[field.key]} autoComplete="off" error={Boolean(error)}
                aria-describedby={describedBy} onChange={(event) => updateThesisForm({ [field.key]: event.target.value })} />
            )}
            {field.hint ? <p id={`${id}-${field.key}-hint`} className="mt-1 text-xs leading-5 text-muted-foreground">{field.hint}</p> : null}
            {error ? <p id={`${id}-${field.key}-error`} className="mt-1 text-xs leading-5 text-danger">{error}</p> : null}
          </div>
        );
      })}
      <Button type="submit" size="sm" busy={evidence.active === "thesis"} busyLabel="Recording the thesis"
        disabled={evidence.thesisBlocker !== null} disabledReason={evidence.thesisBlocker}>
        <Save className="h-3.5 w-3.5" aria-hidden="true" />
        <span className="ml-1.5">Save thesis</span>
      </Button>
    </form>
  );
}

function RecordSection({ evidence }: { evidence: StrategyBuilderEvidenceState }) {
  const id = useId();
  return (
    <section aria-label="Record evidence" className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 p-3">
      <h4 className="text-sm font-semibold text-foreground">Record evidence for the saved revision</h4>
      <p className="text-xs leading-5 text-muted-foreground">
        Each button has the server run that research on revision <code className="font-mono">{shortRevision(evidence.revision)}</code> with
        the backtest and study settings entered above, and keeps the result. A record is never edited afterwards.
      </p>
      <p className="break-words text-sm">Source comparison · {evidence.sourcePlan.error ?? evidence.sourcePlan.sources?.join(", ") ?? "All stored sources"}
        {" · "}{evidence.sourceTolerance === null ? "Invalid tolerance" : `${evidence.sourceTolerance} bp`}. Recording runs a new study.</p>
      <div className="min-w-0 max-w-xl">
        <label htmlFor={`${id}-note`} className="mb-1 block text-xs font-medium text-muted-foreground">Note kept with the record (optional)</label>
        <Input id={`${id}-note`} value={evidence.note} autoComplete="off" error={Boolean(evidence.noteError)}
          aria-describedby={evidence.noteError ? `${id}-note-error` : undefined} onChange={(event) => evidence.setNote(event.target.value)} />
        {evidence.noteError ? <p id={`${id}-note-error`} className="mt-1 text-xs leading-5 text-danger">{evidence.noteError}</p> : null}
      </div>
      <div className="flex flex-wrap gap-2">
        {EVIDENCE_KINDS.map((kind) => {
          const reason = evidence.blockers[kind];
          return (
            <Button key={kind} type="button" size="sm" variant="secondary" busy={evidence.active === kind}
              busyLabel={`Recording the ${evidenceKindLabel(kind).toLowerCase()}`} disabled={reason !== null} disabledReason={reason}
              onClick={() => evidence.record(kind)}>
              {recordButtonLabel(kind)}
            </Button>
          );
        })}
      </div>
    </section>
  );
}

function EvidenceTable({ evidence, entries, onRunAdded }: {
  evidence: StrategyBuilderEvidenceState; entries: StrategyBuilderEvidenceEntry[]; onRunAdded?: () => unknown;
}) {
  const { reproduce, waitingReason, active } = evidence;
  const [selected, setSelected] = useState<string | null>(null);
  const entry = entries.find((row) => row.record.evidenceId === selected);
  const study = entry?.record.sourceAgreement;
  const walk = entry?.record.walkForward;
  const detailId = useId();
  const columns = useMemo<DenseDataTableColumn<StrategyBuilderEvidenceEntry>[]>(() => [
    { id: "kind", label: "Kind", rowHeader: true, render: (row) => evidenceKindLabel(row.record.kind) },
    { id: "recorded", label: "Recorded", sortValue: (row) => row.record.recordedAt, render: (row) => formatTimestamp(row.record.recordedAt) },
    { id: "recordedBy", label: "By", hideable: true, render: (row) => row.record.recordedBy },
    { id: "revision", label: "Revision", render: (row) => <code className="font-mono">{shortRevision(row.record.definitionRevision)}</code> },
    {
      id: "applicability", label: "Applies to", render: (row) => {
        const view = describeApplicability(row.applicability);
        return <StatusBadge status={view.status} label={view.label} />;
      }
    },
    { id: "headline", label: "Result", render: (row) => evidenceHeadline(row) },
    {
      id: "check", label: "Latest re-run", render: (row) => {
        const check = describeCheck(row.latestCheck);
        if (!check) return row.record.kind === "Backtest" ? "Not run again" : NOT_AVAILABLE;
        return (
          <span className="inline-flex flex-wrap items-center gap-1.5" title={check.detail}>
            <StatusBadge status={check.status} label={check.label} />
            <span className="text-xs text-muted-foreground">{formatTimestamp(check.checkedAt)}{check.figures ? ` ${check.figures}` : ""}</span>
          </span>
        );
      }
    },
    { id: "note", label: "Note", hideable: true, render: (row) => row.record.note || NOT_AVAILABLE },
    {
      id: "actions", label: "", srLabel: "Actions", align: "right",
      render: (row) => row.record.kind === "Backtest" ? (
        <span className="inline-flex flex-wrap justify-end gap-1.5">
        <Button type="button" size="sm" variant="outline" aria-expanded={selected === row.record.evidenceId} aria-controls={detailId}
          aria-label={`${selected === row.record.evidenceId ? "Hide" : "Show"} strategy history for the backtest recorded ${formatTimestamp(row.record.recordedAt)}`}
          onClick={() => setSelected(selected === row.record.evidenceId ? null : row.record.evidenceId)}>
          Strategy history
        </Button>
        <Button type="button" size="sm" variant="outline" aria-label={`Run again the backtest recorded ${formatTimestamp(row.record.recordedAt)}`}
          busy={active === `reproduce:${row.record.evidenceId}`} busyLabel="Running the backtest again"
          disabled={waitingReason !== null} disabledReason={waitingReason} onClick={() => reproduce(row.record.evidenceId)}>
          <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
          <span className="ml-1.5">Run again</span>
        </Button>
        </span>
      ) : row.record.sourceAgreement || row.record.walkForward ? (
        <Button type="button" size="sm" variant="outline" aria-expanded={selected === row.record.evidenceId}
          aria-controls={detailId} aria-label={`${selected === row.record.evidenceId ? "Hide" : "Inspect"} ${row.record.walkForward ? "windows" : "sources"} recorded ${formatTimestamp(row.record.recordedAt)}`}
          onClick={() => setSelected(selected === row.record.evidenceId ? null : row.record.evidenceId)}>
          {selected === row.record.evidenceId ? "Hide" : "Inspect"} {row.record.walkForward ? "windows" : "sources"}
        </Button>
      ) : null
    }
  ], [active, detailId, reproduce, selected, waitingReason]);

  return (
    <section aria-label="Retained evidence" className="min-w-0 space-y-2">
      <h4 className="text-sm font-semibold text-foreground">Retained evidence</h4>
      <DenseDataTable ariaLabel="Retained evidence" columns={columns} rows={entries} getRowId={(row) => row.record.evidenceId}
        emptyText="No research is retained for this definition yet." />
      <div id={detailId}>
        {entry?.record.kind === "Backtest" ? (
          <StrategyBuilderHistoryPanel key={entry.record.evidenceId} definitionId={entry.record.definitionId} evidenceId={entry.record.evidenceId}
            recordedAt={entry.record.recordedAt} waitingReason={waitingReason} version={evidence.file}
            onChecked={evidence.refresh} onAdded={onRunAdded} />
        ) : null}
        {entry && (study || walk) ? (
          <section aria-label={walk ? "Recorded walk-forward study" : "Recorded source paths"} className="min-w-0 space-y-3">
            <h5 className="text-sm font-semibold">Recorded {formatTimestamp(entry.record.recordedAt)} · Revision {shortRevision(entry.record.definitionRevision)} · {describeApplicability(entry.applicability).label}</h5>
            <p className="text-sm"><LocalDateText value={entry.record.assumptions.from} /> to <LocalDateText value={entry.record.assumptions.to} /> · Historical simulation</p>
            {walk && (
              <>
                <p className="text-sm">
                  {walk.anchoredTraining ? "Anchored" : "Rolling"} training · {walk.trainingDays} days of initial training · {walk.testDays} test days · {walk.stepDays || walk.testDays} days per step
                  {walk.embargoDays ? ` · ${walk.embargoDays} days left unused between training and test` : ""}
                </p>
                {entry.record.warnings.length > 0 && (
                  <ul aria-label="Recorded study warnings" className="list-disc space-y-1 pl-5 text-sm">
                    {entry.record.warnings.map((warning, index) => <li key={index}>{warning}</li>)}
                  </ul>
                )}
                <WalkForwardAnalysis key={entry.record.evidenceId} result={walk} />
              </>
            )}
            {study && <>
              <SourceScope stored={study.storedSources} selected={study.sources.map(source => source.source)} tolerance={study.priceToleranceBasisPoints} />
              <DatasetScope identity={study.datasetIdentity} />
              <ul aria-label="Recorded runs" className="flex flex-wrap gap-3 text-sm">
                {study.sources.map(run => <li key={run.source} className="break-all">
                  <strong>{run.source}</strong> · {run.status === "IncompleteCoverage" ? "Incomplete coverage" : run.status}
                </li>)}
              </ul>
              {study.comparisons.length === 0 && <p className="text-sm">No pair comparison was recorded. Two completed runs are needed.</p>}
              {study.comparisons.map(pair => (
                <div key={JSON.stringify([pair.first, pair.second])} className="space-y-1 text-sm">
                  <p><strong>{pair.first} against {pair.second}</strong> · {pair.sharedDays > 0
                    ? `${pair.disputedDays} of ${pair.sharedDays} shared instrument-days disputed`
                    : "No shared instrument-days"} · Only {pair.first} {pair.daysOnlyInFirst} · Only {pair.second} {pair.daysOnlyInSecond}
                    {pair.netPnlSignDiffers && " · Net P&L changes sign"}
                    {pair.ruleContributionSignDiffers && " · Rule contribution changes sign"}</p>
                  <SourceImpact pair={pair} />
                </div>
              ))}
            </>}
          </section>
        ) : null}
      </div>
    </section>
  );
}
