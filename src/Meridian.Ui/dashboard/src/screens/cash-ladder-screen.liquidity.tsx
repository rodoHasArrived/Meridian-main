import { useRef } from "react";
import { Button } from "@/components/ui/button";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { formatTaxAmount } from "@/lib/ledger-tax-results-format";
import { fromISO } from "@/lib/local-date";
import type { PortfolioCashLadder } from "@/types/portfolio-cash-ladder.types";
import { formatCashLadderDate, formatCashLadderThreshold, selectActiveScenario } from "./cash-ladder-screen.view-model";

function dayLabel(date: string) {
  return fromISO(date) ? formatCashLadderDate(date) : VALUE_STATE_LABELS.unavailable;
}

export function CashLadderLiquidity({ ladder, selectBucket }: {
  ladder: PortfolioCashLadder;
  selectBucket: (index: number, date: string, milestone: string, origin: HTMLAnchorElement) => void;
}) {
  const latest = useRef<HTMLLIElement>(null);
  const end = useRef<HTMLSpanElement>(null);
  const { liquidity, baseCurrency } = ladder;
  if (ladder.isDecisionReady !== true) return null;
  if (!liquidity) return <p role="status">Daily minimum and funding requirement unavailable.</p>;

  const { firstBreachDate, firstRecoveryDate, minimumCashDate, minimumAtOpening } = liquidity;
  const episodes = ladder.liquidityEpisodes;
  function flowLink(date: string, milestone: string, opening = false, text = formatCashLadderDate(date)) {
    if (opening) return <>Opening · {text}</>;
    const bucket = ladder.buckets.findIndex(row => row.bucketStart <= date && row.bucketEnd >= date);
    if (bucket < 0) return <>{text} · Outside available buckets</>;
    return (
      <a href="#cash-ladder-contributing-flows"
        className="text-foreground underline underline-offset-2 focus-visible:outline"
        onClick={event => {
          event.preventDefault();
          selectBucket(bucket, date, milestone, event.currentTarget);
        }}>
        {text}{milestone !== "Overall minimum" && <span className="sr-only"> · Inspect flows · {milestone}</span>}
      </a>
    );
  }
  const generated = Number.isFinite(Date.parse(ladder.generatedAt))
    ? formatTimestamp(ladder.generatedAt, { precision: "second" }) : VALUE_STATE_LABELS.unavailable;
  const breachOnOpeningDate = firstBreachDate === ladder.asOfDate;

  // Use only engine dates. A bucket close can hide both a breach and a recovery.
  function inspectDate(date: string, label: string) {
    if (!fromISO(date)) return null;
    const bucket = ladder.buckets.findIndex(row => row.bucketStart <= date && row.bucketEnd >= date);
    if (bucket < 0 || !ladder.contributions.some(row => row.dueDate === date)) {
      return <dd className="text-xs text-muted-foreground">No matching dated flows returned.</dd>;
    }
    return (
      <dd>
        <a href="#cash-ladder-contributing-flows" className="inline-block py-1 text-xs underline underline-offset-2"
          onClick={event => { event.preventDefault(); selectBucket(bucket, date, label, event.currentTarget); }}>{label}</a>
      </dd>
    );
  }

  return (
    <section id="cash-ladder-liquidity" tabIndex={-1} aria-label="Daily liquidity"
      className="space-y-3 rounded border border-border bg-card px-4 py-3 text-sm">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h3 className="font-semibold">Projected daily liquidity · {selectActiveScenario(ladder)?.displayName ?? ladder.scenarioId}</h3>
        <p className="text-xs text-muted-foreground">
          Portfolio as of {dayLabel(ladder.asOfDate)} · Generated {generated}
        </p>
      </div>
      <p className="text-xs text-muted-foreground">
        {ladder.scenarioId} · As of {formatCashLadderDate(ladder.asOfDate)} · {ladder.horizonDays} days · Applied threshold {formatCashLadderThreshold(ladder.minimumCashThreshold, baseCurrency)} {baseCurrency}
      </p>
      <dl className="grid gap-3 md:grid-cols-2 xl:grid-cols-4">
        <div>
          <dt className="text-xs text-muted-foreground">Lowest daily cash</dt>
          <dd className="font-semibold tabular-nums">{formatTaxAmount(liquidity.minimumCash, baseCurrency)}</dd>
          <dd className="text-xs text-muted-foreground">
            {minimumAtOpening ? "At opening · " : ""}{dayLabel(minimumCashDate)}
          </dd>
          {minimumAtOpening === false ? inspectDate(minimumCashDate, "Inspect flows on the minimum date") : null}
        </div>
        <div>
          <dt className="text-xs text-muted-foreground">Additional funding required</dt>
          <dd className={firstBreachDate ? "font-semibold tabular-nums text-warning" : "font-semibold tabular-nums"}>
            {formatTaxAmount(liquidity.additionalFundingRequired, baseCurrency)}
          </dd>
          <dd className="text-xs text-muted-foreground">Applied threshold · {formatCashLadderThreshold(ladder.minimumCashThreshold, baseCurrency)}</dd>
        </div>
        <div>
          <dt className="text-xs text-muted-foreground">First threshold breach</dt>
          <dd className="font-semibold">{firstBreachDate === null ? "No breach"
            : firstBreachDate ? dayLabel(firstBreachDate) : VALUE_STATE_LABELS.unavailable}</dd>
          {firstBreachDate && !(minimumAtOpening && breachOnOpeningDate)
            ? inspectDate(firstBreachDate, "Inspect flows on the first breach date") : null}
        </div>
        <div>
          <dt className="text-xs text-muted-foreground">First recovery</dt>
          <dd className="font-semibold">{firstBreachDate === null ? "Not applicable"
            : firstRecoveryDate === null && firstBreachDate ? "No recovery within horizon"
            : firstRecoveryDate && firstBreachDate ? dayLabel(firstRecoveryDate) : VALUE_STATE_LABELS.unavailable}</dd>
          {firstRecoveryDate && firstBreachDate ? inspectDate(firstRecoveryDate, "Inspect flows on the first recovery date") : null}
        </div>
      </dl>
      <div className="space-y-1 text-xs leading-5 text-muted-foreground">
        <p>
          Funding covers the largest shortfall at opening or after a day’s net settlements. A bucket can close above the threshold after a breach.
          {breachOnOpeningDate ? " An opening-day breach can precede that day’s flows." : ""}
          {firstRecoveryDate ? " A later breach remains possible after the first recovery." : ""}
        </p>
        <p>Check cash available to withdraw, collateral restrictions and bank cutoffs separately. This projection does not verify them.</p>
      </div>
      {!episodes ? <p className="text-xs">Shortfall detail unavailable for this projection.</p> :
        episodes.length === 0 ? <p>No projected shortfalls.</p> : (
          <div className="space-y-2 border-t border-border pt-3">
            <h3 className="font-semibold">Projected shortfalls ({episodes.length})</h3>
            <p className="text-xs text-muted-foreground">
              Each shortfall ends when cash returns to or above the threshold. Do not add peak gaps together.
              Select a date to inspect net settlement inputs. Opening precedes settlements.
            </p>
            {episodes.length > 4 && (
              <div className="flex flex-wrap gap-2">
                <Button size="sm" variant="outline" onClick={() => latest.current?.focus()}>Jump to last shortfall</Button>
                <Button size="sm" variant="outline" onClick={() => end.current?.focus()}>Skip shortfalls</Button>
              </div>
            )}
            <ol className="max-h-80 divide-y divide-border overflow-y-auto">
              {episodes.map((episode, index) => {
                const name = `Shortfall ${index + 1}`;
                return (
                  <li key={episode.startDate} tabIndex={-1} ref={index === episodes.length - 1 ? latest : null}
                    className="py-2 focus-visible:outline -outline-offset-2">
                    <dl className="grid grid-cols-1 gap-2 tabular-nums sm:grid-cols-2 xl:grid-cols-5 xl:gap-x-6">
                      <div>
                        <dt className="text-xs text-muted-foreground">{name} · Start</dt>
                        <dd>{flowLink(episode.startDate, name + " start", episode.startsAtOpening)}</dd>
                      </div>
                      <div>
                        <dt className="text-xs text-muted-foreground">Lowest cash date</dt>
                        <dd>{flowLink(episode.minimumCashDate, name + " minimum", episode.minimumAtOpening)}</dd>
                      </div>
                      <div className="wrap-anywhere xl:text-right">
                        <dt className="text-xs text-muted-foreground">Lowest cash</dt>
                        <dd>{formatTaxAmount(episode.minimumCash, baseCurrency)}</dd>
                      </div>
                      <div className="wrap-anywhere xl:text-right">
                        <dt className="text-xs text-muted-foreground">Peak gap</dt>
                        <dd className="font-semibold">{formatTaxAmount(episode.additionalFundingRequired, baseCurrency)}</dd>
                      </div>
                      <div>
                        <dt className="text-xs text-muted-foreground">Recovery</dt>
                        <dd>{episode.recoveryDate ? flowLink(episode.recoveryDate, name + " recovery")
                          : "Below threshold at horizon end"}</dd>
                      </div>
                    </dl>
                  </li>
                );
              })}
            </ol>
            {episodes.length > 4 && <span ref={end} tabIndex={-1} className="sr-only focus:not-sr-only">End of shortfalls</span>}
          </div>
        )}
    </section>
  );
}
