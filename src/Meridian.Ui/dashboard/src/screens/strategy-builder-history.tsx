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

export function StrategyBuilderHistoryPanel({ definitionId, evidenceId, recordedAt, waitingReason, version, onChecked, onAdded }: {
  definitionId: string;
  evidenceId: string;
  recordedAt: string;
  waitingReason: string | null;
  /** The research file as last read. A new one (a re-run, a saved revision) can change the answer, so it is asked again. */
  version?: unknown;
  /** Called after a request to add the run, which also keeps a re-run beside the record. */
  onChecked: () => void;
  /** Called when the run is in strategy history. */
  onAdded?: () => unknown;
}) {
  const [publication, setPublication] = useState<StrategyBuilderPublication | null>(null);
  const [error, setError] = useState<string | null>(null);
  // Why the last request to add was refused. It outlives the read that request causes, because a
  // refusal the server does not keep (a re-run that could not be completed) would vanish unseen.
  const [refusal, setRefusal] = useState<string | null>(null);
  const keepRefusal = useRef(false);
  const [adding, setAdding] = useState(false);
  const [checking, setChecking] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const mounted = useRef(true);
  const reader = useRef<AbortController | null>(null);

  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      reader.current?.abort();
    };
  }, []);

  const read = useCallback(() => {
    reader.current?.abort();
    const controller = new AbortController();
    reader.current = controller;
    setChecking(true);
    getStrategyBuilderPublication(definitionId, evidenceId, { signal: controller.signal })
      .then((next) => {
        if (controller.signal.aborted) return;
        setPublication(next);
        setError(null);
      })
      .catch((cause: unknown) => {
        if (controller.signal.aborted || isAbortError(cause)) return;
        // An earlier answer may no longer hold, so nothing is offered from it.
        setPublication(null);
        setError(describeBuilderError(cause, "read", "Whether this backtest is in strategy history could not be checked."));
      })
      .finally(() => { if (!controller.signal.aborted) setChecking(false); });
  }, [definitionId, evidenceId]);

  useEffect(() => {
    if (!keepRefusal.current) setRefusal(null);
    keepRefusal.current = false;
    read();
  }, [read, version]);

  const add = useCallback(() => {
    reader.current?.abort();
    setChecking(false);
    setAdding(true);
    setError(null);
    setRefusal(null);
    setNotice(null);
    publishStrategyBuilderEvidence(definitionId, evidenceId)
      .then((next) => {
        if (!mounted.current) return;
        // A refusal can arrive without the facts already on screen.
        setPublication((current) => ({ ...next, facts: next.facts ?? current?.facts }));
        if (next.status === "Published") {
          setNotice(next.alreadyPublished ? "This backtest was already in strategy history." : "Added to strategy history.");
          void onAdded?.();
        } else {
          setRefusal(next.error ?? "The backtest could not be added to strategy history.");
        }
      })
      .catch((cause: unknown) => {
        if (mounted.current) setRefusal(describeBuilderError(cause, "manage", "The backtest could not be added to strategy history."));
      })
      .finally(() => {
        if (!mounted.current) return;
        setAdding(false);
        keepRefusal.current = true;
        onChecked();
      });
  }, [definitionId, evidenceId, onAdded, onChecked]);

  const checkAgain = () => {
    setRefusal(null);
    setNotice(null);
    read();
  };

  const facts = publication?.facts ?? null;
  const published = publication?.status === "Published" && publication.runId ? publication.runId : null;
  return (
    <section aria-label="Strategy history" className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 p-3">
      <h5 className="text-sm font-semibold">Strategy history · backtest recorded {formatTimestamp(recordedAt)}</h5>
      {!publication && !error ? <p className="text-sm text-muted-foreground">Checking strategy history.</p> : null}
      {error ? <p role="alert" className="text-sm text-danger">{error}</p> : null}
      {publication?.error ? (
        <Callout tone="warning" title={published ? "The record has changed" : "This backtest cannot be added"}>
          {publication.error}
          {facts?.reproduction === "Diverged" ? " If you have put the data back as it was, use Run again on its row." : null}
        </Callout>
      ) : refusal ? <Callout tone="warning" title="The last request to add it did not succeed">{refusal}</Callout> : null}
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
      ) : publication || error ? (
        <Button type="button" size="sm" variant="outline" busy={checking} busyLabel="Checking strategy history" onClick={checkAgain}>
          Check again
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
