import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { formatUtcTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { getJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

interface BalanceEvidence {
  amount: string;
  currency: string;
  date: string;
}

interface BankBalanceReview {
  accountName: string;
  reviewDate: string;
  observationStatus: "Current" | "Age unknown" | "Stale" | "Missing";
  observation: (BalanceEvidence & { source: string; snapshotId: string; recordedAt: string; providerBalanceAt?: string | null; fetchedAt?: string | null }) | null;
  statement: (BalanceEvidence & { batchId: string; revision: number | null }) | null;
  difference: string | null;
  comparisonStatus: string;
}

function getBankBalanceReview(accountId: string, options: ApiRequestOptions) {
  const path = UI_API_ROUTES.FundAccountBankBalanceReview.replace("{accountId}", encodeURIComponent(accountId));
  return getJson<BankBalanceReview | null>(path, { ...options, allowDevelopmentFallback: false });
}

export function BankBalanceReviewPanel({ accountId, expectedSnapshotId, load = getBankBalanceReview }: {
  accountId?: string;
  expectedSnapshotId?: string;
  load?: typeof getBankBalanceReview;
}) {
  return accountId ? <ScopedBalanceReview key={JSON.stringify([accountId, expectedSnapshotId])}
    accountId={accountId} expectedSnapshotId={expectedSnapshotId} load={load} /> : null;
}

type ReviewState =
  | { status: "loading" }
  | { status: "error" }
  | { status: "ready"; evidence: BankBalanceReview | null };

function ScopedBalanceReview({ accountId, expectedSnapshotId, load }: {
  accountId: string; expectedSnapshotId?: string; load: typeof getBankBalanceReview;
}) {
  const [attempt, setAttempt] = useState(0);
  const [state, setState] = useState<ReviewState>({ status: "loading" });

  useEffect(() => {
    if (attempt === 0) return;
    const controller = new AbortController();
    void load(accountId, { signal: controller.signal }).then((evidence) => {
      if (!controller.signal.aborted) setState({ status: "ready", evidence });
    }).catch(() => {
      if (!controller.signal.aborted) setState({ status: "error" });
    });
    return () => controller.abort();
  }, [accountId, attempt, load]);

  function requestReview() {
    setState({ status: "loading" });
    setAttempt((previous) => previous + 1);
  }

  if (attempt === 0) return <Button variant="outline" onClick={requestReview}>Review bank balance</Button>;
  if (expectedSnapshotId && state.status === "ready" && state.evidence?.observation?.snapshotId !== expectedSnapshotId) {
    return <p role="alert">The bank review could not match this balance read. Refresh treasury before comparing with the statement.</p>;
  }

  return (
    <section aria-label="Bank balance evidence" className="space-y-2 rounded-md border border-border/70 p-3 text-sm">
      <h2 className="font-semibold">Bank balance evidence</h2>
      {state.status === "loading" ? <p role="status">Loading bank balance evidence…</p> : null}
      {state.status === "error" ? (
        <div className="space-y-2">
          <p role="alert">Bank balance evidence could not be loaded. Check account access and try again.</p>
          <Button variant="outline" size="sm" onClick={requestReview}>Retry balance review</Button>
        </div>
      ) : null}
      {state.status === "ready" && (state.evidence
        ? <BalanceEvidenceRows evidence={state.evidence} />
        : <p role="status">Choose a bank account to review balance evidence.</p>)}
    </section>
  );
}

function BalanceEvidenceRows({ evidence }: { evidence: BankBalanceReview }) {
  const { observation, statement } = evidence;
  return (
    <>
      <p>{evidence.accountName} · Review date {evidence.reviewDate} UTC</p>
      <dl className="grid gap-3 sm:grid-cols-2">
        <div>
          <dt className="font-medium">Balance observation · {evidence.observationStatus}</dt>
          <dd>{observation ? (
            <>
              <p className="font-mono">{observation.amount} {observation.currency}</p>
              <p>{observation.date} · {observation.source}</p>
              {observation.fetchedAt ? (
                <p>
                  {observation.providerBalanceAt
                    ? `Bank updated ${formatUtcTimestamp(new Date(observation.providerBalanceAt), { precision: "second" })}`
                    : "The bank did not say when this balance was last updated"}
                  {` · Read ${formatUtcTimestamp(new Date(observation.fetchedAt), { precision: "second" })}`}
                </p>
              ) : null}
              <p className="break-all text-muted-foreground">Snapshot {observation.snapshotId} · Recorded {formatUtcTimestamp(new Date(observation.recordedAt), { precision: "second" })}</p>
            </>
          ) : VALUE_STATE_LABELS.unavailable}</dd>
        </div>
        <div>
          <dt className="font-medium">Bank statement close</dt>
          <dd>{statement ? (
            <>
              <p className="font-mono">{statement.amount} {statement.currency}</p>
              <p>{statement.date}</p>
              <p className="break-all text-muted-foreground">Batch {statement.batchId}{statement.revision == null ? "" : ` · Revision ${statement.revision}`}</p>
            </>
          ) : VALUE_STATE_LABELS.unavailable}</dd>
        </div>
        <div className="sm:col-span-2">
          <dt className="font-medium">Observation minus statement</dt>
          <dd className="font-mono">{evidence.difference == null || !statement ? VALUE_STATE_LABELS.unavailable : `${evidence.difference} ${statement.currency}`}</dd>
          <dd className="text-muted-foreground">{evidence.comparisonStatus}</dd>
        </div>
      </dl>
    </>
  );
}
