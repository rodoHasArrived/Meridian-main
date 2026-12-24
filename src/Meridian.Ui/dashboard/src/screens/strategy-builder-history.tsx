// Adds one recorded backtest to strategy history, after showing what the run rests on, what the
// record does not hold, and that the run can never be promoted.
import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { FinancialValue } from "@/components/meridian/financial-value";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { LocalDateText } from "@/components/ui/local-date-text";
import { getStrategyBuilderPublication, publishStrategyBuilderEvidence } from "@/lib/api";
import { isAbortError } from "@/lib/api-errors";
import { formatCount, formatTimestamp } from "@/lib/format";
import { workstationRouteWithQuery } from "@/lib/workspace";
import type { StrategyBuilderPublication, StrategyBuilderPublicationFacts } from "@/types";
import { describeBuilderError } from "@/screens/strategy-builder-screen.view-model";
import { formatBasisPoints } from "@/screens/strategy-builder-studies.view-model";

const REPRODUCTION: Record<StrategyBuilderPublicationFacts["reproduction"], string> = {
  NotRunAgain: "Not run again yet. Adding the backtest runs it again first.",
  Reproduced: "Run again with the same result",
  Diverged: "Run again with a different result"
};

export function describeTrials(count: number | null | undefined): string {
  return typeof count === "number" ? `${formatCount(count)} distinct, counted for this definition` : "Not known: the count could not be read";
}

const CORPORATE_ACTIONS: Record<string, string> = {
  SecurityMaster: "Applied from Security Master",
  CashEventsOnly: "Cash events entered with the run only",
  AdjustedPrices: "In the prices (back-adjusted)"
};

export function StrategyBuilderHistoryPanel({ definitionId, evidenceId, recordedAt, waitingReason, onChecked }: {
  definitionId: string;
  evidenceId: string;
  recordedAt: string;
  waitingReason: string | null;
  /** Called after a request to add the run, which also keeps a re-run beside the record. */
  onChecked: () => void;
}) {
  const [publication, setPublication] = useState<StrategyBuilderPublication | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [adding, setAdding] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const mounted = useRef(true);

  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    getStrategyBuilderPublication(definitionId, evidenceId, { signal: controller.signal })
      .then((next) => { if (!controller.signal.aborted) setPublication(next); })
      .catch((cause: unknown) => {
        if (!controller.signal.aborted && !isAbortError(cause)) {
          setError(describeBuilderError(cause, "read", "Whether this backtest is in strategy history could not be checked."));
        }
      });
    return () => controller.abort();
  }, [definitionId, evidenceId]);

  const add = useCallback(() => {
    setAdding(true);
    setError(null);
    setNotice(null);
    publishStrategyBuilderEvidence(definitionId, evidenceId)
      .then((next) => {
        if (!mounted.current) return;
        // A refusal can arrive without the facts already on screen.
        setPublication((current) => ({ ...next, facts: next.facts ?? current?.facts }));
        if (next.status === "Published") {
          setNotice(next.alreadyPublished ? "This backtest was already in strategy history." : "Added to strategy history.");
        }
      })
      .catch((cause: unknown) => {
        if (mounted.current) setError(describeBuilderError(cause, "manage", "The backtest could not be added to strategy history."));
      })
      .finally(() => {
        if (!mounted.current) return;
        setAdding(false);
        onChecked();
      });
  }, [definitionId, evidenceId, onChecked]);

  const facts = publication?.facts ?? null;
  const published = publication?.status === "Published" && publication.runId ? publication.runId : null;
  return (
    <section aria-label="Strategy history" className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 p-3">
      <h5 className="text-sm font-semibold">Strategy history · backtest recorded {formatTimestamp(recordedAt)}</h5>
      {!publication && !error ? <p className="text-sm text-muted-foreground">Checking strategy history.</p> : null}
      {error ? <p role="alert" className="text-sm text-danger">{error}</p> : null}
      {publication?.error ? <Callout tone="warning" title="This backtest cannot be added">{publication.error}</Callout> : null}
      {facts ? (
        <>
          <Callout tone="info" title="For history and comparison only">{facts.promotionNote}</Callout>
          <dl className="grid gap-x-6 gap-y-2 text-sm sm:grid-cols-2">
            <Fact label="Data">{facts.dataset}{facts.datasetIdentity ? <> · <code className="break-all font-mono text-xs">{facts.datasetIdentity.slice(0, 12)}</code></> : null}</Fact>
            <Fact label="Window"><LocalDateText value={facts.from} /> to <LocalDateText value={facts.to} /></Fact>
            <Fact label="Instruments">{facts.symbols.join(", ")}</Fact>
            <Fact label="Starting capital"><FinancialValue value={facts.initialCapital} condition="confirmed" basis="Backtest setting" /></Fact>
            <Fact label="Costs">
              {formatBasisPoints(facts.slippageBasisPoints)} slippage · <FinancialValue value={facts.commissionPerShare} condition="confirmed" basis="Backtest setting" decimals={4} /> per share,
              {" "}minimum <FinancialValue value={facts.commissionMinimum} condition="confirmed" basis="Backtest setting" /> per order
            </Fact>
            <Fact label="Corporate actions">{CORPORATE_ACTIONS[facts.corporateActions] ?? facts.corporateActions}</Fact>
            <Fact label="Variants tried">{describeTrials(facts.trialCount)}</Fact>
            <Fact label="Data sources agree">{facts.providerAgreement}</Fact>
            <Fact label="Still gives the same result">
              {REPRODUCTION[facts.reproduction]}{facts.reproductionCheckedAt ? ` · ${formatTimestamp(facts.reproductionCheckedAt)}` : ""}
            </Fact>
            <Fact label="Fills">{formatCount(facts.fillCount)}</Fact>
          </dl>
          <div>
            <p className="text-xs font-medium text-muted-foreground">Not kept with the record, so the run will not show it</p>
            <ul className="mt-1 list-disc space-y-0.5 pl-5 text-sm leading-5">
              {facts.notRetained.map((line) => <li key={line}>{line}</li>)}
            </ul>
          </div>
        </>
      ) : null}
      <div aria-live="polite">{notice ? <p role="status" className="text-sm">{notice}</p> : null}</div>
      {published ? (
        <Link className="text-sm text-primary underline" to={workstationRouteWithQuery("strategyPromotions", { runId: published })}>
          Open the run in strategy history
        </Link>
      ) : publication?.status === "Ready" ? (
        <Button type="button" size="sm" busy={adding} busyLabel="Running the backtest again, then adding it"
          disabled={waitingReason !== null} disabledReason={waitingReason} onClick={add}>
          Add to strategy history
        </Button>
      ) : null}
    </section>
  );
}

function Fact({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="min-w-0">
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className="break-words">{children}</dd>
    </div>
  );
}
