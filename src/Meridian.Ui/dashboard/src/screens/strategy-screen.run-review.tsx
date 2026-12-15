import { useCallback, useEffect, useId, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { formatTimestamp } from "@/lib/format";
import { workstationRunReviewsEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { RecordStrategyRunReviewRequest, StrategyRunReview, StrategyRunReviewConclusion, StrategyRunReviewHistory, StrategyRunReviewResult, StrategyRunReviewStanding } from "@/types";
import { behaviourReading, formatBehaviourValue } from "./strategy-screen.research-comparison.format";

export const RUN_REVIEW_CONCLUSIONS: Record<StrategyRunReviewConclusion, { label: string; severity: "ready" | "review" | "info" | "blocked" }> = {
  "supports-next-stage": { label: "Consistent with research", severity: "ready" },
  "continue-observing": { label: "Keep observing", severity: "info" },
  "reassess-research": { label: "Research again", severity: "review" },
  "do-not-proceed": { label: "Do not put forward", severity: "blocked" }
};

const STANDINGS: Record<StrategyRunReviewStanding, { label: string; severity: "ready" | "review" | "info" }> = {
  none: { label: "Not reviewed", severity: "info" },
  current: { label: "Review is current", severity: "ready" },
  superseded: { label: "Figures changed since review", severity: "review" },
  stale: { label: "Review is old", severity: "review" }
};

function failureText(failure: unknown, fallback: string): string {
  return failure instanceof Error && failure.message.trim() ? failure.message.trim() : fallback;
}

/** Why the form cannot be submitted yet; null when it can. */
export function runReviewBlocker(
  history: Pick<StrategyRunReviewHistory, "canSupportNextStage" | "supportBlockers" | "measuresToAcknowledge">,
  conclusion: StrategyRunReviewConclusion | "",
  rationale: string,
  acknowledged: readonly string[]
): string | null {
  if (!conclusion) return "Choose a conclusion.";
  if (!rationale.trim()) return "Write the reason for the conclusion.";
  if (conclusion !== "supports-next-stage") return null;
  if (!history.canSupportNextStage) return history.supportBlockers[0] ?? "This run cannot be recorded as consistent with research.";
  return history.measuresToAcknowledge.every((code) => acknowledged.includes(code))
    ? null
    : "Acknowledge each measure that is outside its range, unread or unavailable.";
}

function ReviewItem({ review }: { review: StrategyRunReview }) {
  const conclusion = RUN_REVIEW_CONCLUSIONS[review.conclusion] ?? { label: review.conclusion, severity: "info" as const };
  return (
    <li className="space-y-1 rounded border border-border p-2">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <span className="font-medium">Review {review.sequence}, {formatTimestamp(review.reviewedAt)} by {review.reviewedBy}</span>
        <StatusBadge status={conclusion.severity} label={conclusion.label} />
      </div>
      <p>{review.rationale}</p>
      <p className="text-muted-foreground">Read at the time: {review.comparisonSummary}</p>
      {review.acknowledgedMeasures.length > 0
        ? <p className="text-muted-foreground">Acknowledged: {review.acknowledgedMeasures.map((code) => review.measures.find((measure) => measure.code === code)?.label ?? code).join(", ")}.</p>
        : null}
    </li>
  );
}

/**
 * A person's retained review of a paper or live run beside its research. Recording one promotes,
 * starts and stops nothing; the server reads the figures itself and refuses a review made on
 * figures that have since changed.
 */
export function StrategyRunReviewPanel({ runId }: { runId: string }) {
  const id = useId();
  const [history, setHistory] = useState<StrategyRunReviewHistory | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [conclusion, setConclusion] = useState<StrategyRunReviewConclusion | "">("");
  const [rationale, setRationale] = useState("");
  const [acknowledged, setAcknowledged] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const [outcome, setOutcome] = useState<string | null>(null);

  const load = useCallback((signal?: AbortSignal) =>
    apiGetJson<StrategyRunReviewHistory>(workstationRunReviewsEndpoint(runId), { signal, allowDevelopmentFallback: false })
      .then((next) => { if (!signal?.aborted) { setHistory(next); setLoadError(null); } })
      .catch((failure: unknown) => {
        if (!signal?.aborted) setLoadError(`The reviews of this run could not be loaded: ${failureText(failure, "the service gave no reason").replace(/[.\s]+$/, "")}.`);
      }), [runId]);

  useEffect(() => {
    setHistory(null); setLoadError(null); setConclusion(""); setRationale(""); setAcknowledged([]); setOutcome(null);
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [load]);

  const blocker = history ? runReviewBlocker(history, conclusion, rationale, acknowledged) : "Loading the reviews of this run.";

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!history || !conclusion || blocker) return;
    setBusy(true); setOutcome(null);
    const request: RecordStrategyRunReviewRequest = {
      conclusion, rationale: rationale.trim(), researchRunId: history.currentComparison.researchRunId,
      acknowledgedMeasures: conclusion === "supports-next-stage" ? acknowledged : [],
      expectedFingerprint: history.currentFingerprint
    };
    try {
      const result = await apiPostJson<StrategyRunReviewResult>(workstationRunReviewsEndpoint(runId), request);
      setOutcome(result.message);
      setConclusion(""); setRationale("");
    } catch (failure) {
      setOutcome(failureText(failure, "The review was not recorded."));
    } finally {
      // Read again in every case: after a conflict the figures on screen are the ones that changed.
      // An acknowledgement was given for a reading; it does not carry over to the figures read next.
      setAcknowledged([]);
      await load();
      setBusy(false);
    }
  }

  const standing = history ? STANDINGS[history.standing] ?? STANDINGS.none : null;
  const toAcknowledge = history?.currentComparison.measures.filter((measure) => history.measuresToAcknowledge.includes(measure.code)) ?? [];
  return (
    <section className="my-4 space-y-2 rounded border border-border p-3 text-xs" aria-label="Review of this run">
      <h4 className="font-semibold">Review of this run</h4>
      {loadError && !history ? <p role="status">{loadError}</p> : !history || !standing ? <p role="status">Loading the reviews of this run…</p> : <>
        <div className="flex flex-wrap items-center gap-2">
          <StatusBadge status={standing.severity} label={standing.label} />
          <span>{history.standingDetail}</span>
        </div>
        {history.changedSinceReview.length > 0
          ? <ul aria-label="Changed since the latest review" className="list-disc space-y-1 pl-5">{history.changedSinceReview.map((change) => <li key={change}>{change}</li>)}</ul>
          : null}
        {history.holdsLivePromotion
          ? <p role="status">A live promotion of this run is held. {history.livePromotionHoldReason}</p>
          : null}
        {history.promotionEvidenceReference
          ? <p>To cite this review in a live promotion, enter this evidence reference: <code className="break-all font-mono">{history.promotionEvidenceReference}</code></p>
          : null}

        <form className="space-y-2 border-t border-border/60 pt-2" onSubmit={(event) => void submit(event)} aria-label="Record a review">
          {/* The figures the fingerprint sent with this review covers. They are read with the
              fingerprint, so what the reviewer sees here is what the review is recorded on, even
              when the comparison panel above was loaded earlier. */}
          <div className="space-y-1">
            <p className="font-medium text-muted-foreground">Figures this review will be recorded on</p>
            <p>{history.currentComparison.summary}</p>
            {history.currentComparison.measures.length > 0 ? (
              <ul aria-label="Figures this review will be recorded on" className="space-y-0.5">
                {history.currentComparison.measures.map((measure) => (
                  <li key={measure.code} className="tabular-nums">
                    {measure.label}: backtest {formatBehaviourValue(measure.research, measure.unit)}, this run {formatBehaviourValue(measure.observed, measure.unit)} ({behaviourReading(measure.reading).label})
                  </li>
                ))}
              </ul>
            ) : <p>No measures could be read for this run.</p>}
          </div>
          <div className="max-w-sm">
            <label htmlFor={`${id}-conclusion`} className="mb-1 block font-medium text-muted-foreground">Conclusion</label>
            <Select id={`${id}-conclusion`} value={conclusion} placeholder="Choose a conclusion"
              onChange={(event) => setConclusion(event.target.value as StrategyRunReviewConclusion)}>
              {(Object.keys(RUN_REVIEW_CONCLUSIONS) as StrategyRunReviewConclusion[]).map((value) =>
                <option key={value} value={value}>{RUN_REVIEW_CONCLUSIONS[value].label}</option>)}
            </Select>
          </div>
          {conclusion === "supports-next-stage" && toAcknowledge.length > 0 ? (
            <fieldset className="space-y-1">
              <legend className="font-medium text-muted-foreground">Acknowledge each measure that is not within range</legend>
              {toAcknowledge.map((measure) => (
                <Checkbox key={measure.code} checked={acknowledged.includes(measure.code)}
                  label={`${measure.label}: ${behaviourReading(measure.reading).label}`}
                  onCheckedChange={(checked) => setAcknowledged((current) => checked
                    ? [...current.filter((code) => code !== measure.code), measure.code]
                    : current.filter((code) => code !== measure.code))} />
              ))}
            </fieldset>
          ) : null}
          <div>
            <label htmlFor={`${id}-rationale`} className="mb-1 block font-medium text-muted-foreground">Reason</label>
            <TextArea id={`${id}-rationale`} rows={2} maxLength={4000} value={rationale} onChange={(event) => setRationale(event.target.value)} />
          </div>
          <Button type="submit" size="sm" busy={busy} busyLabel="Recording the review" disabled={blocker !== null} disabledReason={blocker}>
            Record review
          </Button>
          {outcome ? <p role="status" aria-live="polite">{outcome}</p> : null}
          {loadError ? <p role="status">{loadError}</p> : null}
        </form>

        {history.reviews.length > 0
          ? <ul aria-label="Reviews of this run, newest first" className="space-y-2">{history.reviews.map((review) => <ReviewItem key={review.reviewId} review={review} />)}</ul>
          : null}
        <p className="text-muted-foreground">{history.authorityStatement}</p>
      </>}
    </section>
  );
}
