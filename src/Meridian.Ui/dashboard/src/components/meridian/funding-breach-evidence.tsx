import { bondDecimalText } from "@/lib/bond-decimal-format";
import type { AlmCurrencyLadder, AlmReserveBreachEpisode, AssetLiabilityAnalysisResult } from "@/types/asset-liability.types";

type Props = { result: AssetLiabilityAnalysisResult; ladder: AlmCurrencyLadder };

// Use the engine's unrounded reserve comparison. Reported money is rounded and the
// original minimum reserve cannot be reconstructed from the current form.
function closingEvidence(ladder: AlmCurrencyLadder, breach: string) {
  for (const bucket of ladder.buckets) {
    if (bucket.end < breach) continue;
    if (bucket.closingLiquidity == null) return "Return to reserve unknown. Closing liquidity is unavailable.";
    if (bucket.belowMinimum === false) {
      return `First reported close at or above reserve after breach: ${bucket.end} (${bondDecimalText(bucket.closingLiquidity)} ${ladder.currency}). This does not establish the exact recovery date or continued coverage.`;
    }
  }
  return "No reported close at or above reserve after breach within this horizon.";
}

export function FundingBreachEvidence({ result, ladder }: Props) {
  if (ladder.reserveBreachEpisodes?.length) {
    return <>{ladder.reserveBreachEpisodes.map(episode =>
      <BreachDetail key={episode.breachDate} result={result} ladder={ladder} breach={episode.breachDate} episode={episode} />
    )}</>;
  }
  const breach = ladder.firstShortfallDate;
  if (!breach) {
    if (ladder.firstShortfallBucketEnd) return <p className="text-xs">This run lacks a dated breach. Daily attribution is unavailable.</p>;
    return ladder.isComplete ? null : <p className="text-xs text-warning">Incomplete ladder. Funding cannot be confirmed.</p>;
  }

  return <BreachDetail result={result} ladder={ladder} breach={breach} />;
}

function episodeOutcome(episode: AlmReserveBreachEpisode) {
  if (episode.status === "Open") return "Open at the end of the horizon.";
  if (episode.status === "Indeterminate") return "Recovery indeterminate because liquidity evidence is unavailable.";
  return episode.recoveryDate ? `Recovered to or above reserve on ${episode.recoveryDate}.` : "Recovery date unavailable.";
}

function BreachDetail({ result, ladder, breach, episode }: Props & { breach: string; episode?: AlmReserveBreachEpisode }) {
  const { currency } = ladder;
  const period = ladder.buckets.find(b => b.start <= breach && breach <= b.end);
  if (!period) return <p className="text-xs text-warning">Breach falls outside the reported buckets.</p>;

  // Match AssetLiabilityEngine.Ladder: overdue payments roll to start, but
  // settlement-day asset flows are already reflected in opening liquidity.
  const effective = (date: string) => date < result.analysisStart ? result.analysisStart : date;
  const payments = result.liabilities.filter(f => f.currency === currency &&
    effective(f.paymentDate) >= breach && f.paymentDate <= result.horizonEnd)
    .sort((a, b) => a.paymentDate.localeCompare(b.paymentDate));
  const assets = result.assets.filter(a => a.currency === currency);

  // The first unknown payment stops the engine's cumulative balance. Its date
  // is evidence of missing information, never evidence of recovery.
  const unknown = payments.find(f => f.amount == null);
  let through = period.end;
  if (episode) {
    const end = episode.status === "Open" ? result.horizonEnd
      : episode.status === "Recovered" ? episode.recoveryDate
      : unknown && effective(unknown.paymentDate);
    through = end && end >= breach && end <= result.horizonEnd ? end : episode.worstShortfallDate;
  }

  const movements = [
    ...payments.filter(f => effective(f.paymentDate) <= (episode ? through : breach)).map(f => ({
      date: effective(f.paymentDate),
      detail: <>Payment · {f.flowId} · {f.basis} · {bondDecimalText(f.amount, "Amount unavailable")}
        {f.paymentDate < breach && ` · overdue from ${f.paymentDate}`}</>
    })),
    ...assets.flatMap(a => a.cashFlows ?? [])
      .filter(f => f.currency === currency && f.paymentDate > result.analysisStart &&
        f.paymentDate >= breach && f.paymentDate <= through)
      .map(f => ({
        date: f.paymentDate,
        detail: <>Asset · {f.paymentDate === breach ? "Same day" : "After breach"} · {f.securityId} · {f.isForecast ? "Forecast" : "Contractual"} · interest {bondDecimalText(f.interest)} · principal {bondDecimalText(f.principal)}</>
      }))
  ].sort((a, b) => a.date.localeCompare(b.date));
  return <details className="space-y-2 rounded border border-border p-2 text-xs">
    <summary className="cursor-pointer font-medium">Investigate {currency} shortfall on {breach}</summary>
    <p>Base ladder without reinvestment. Same-day flows are netted at day end.</p>
    {episode
      ? <p>Worst known shortfall {bondDecimalText(episode.worstShortfall)} {currency} on {episode.worstShortfallDate}. {episodeOutcome(episode)}</p>
      : <p>Daily episodes unavailable for this run. {closingEvidence(ladder, breach)}</p>}
    {!ladder.isComplete && <p className="text-warning">Incomplete ladder. Observed amounts cannot establish full coverage.</p>}
    {ladder.liabilityFlowsBeyondHorizon > 0 && <p>Payments beyond this horizon excluded: {ladder.liabilityFlowsBeyondHorizon}</p>}
    <p className="font-medium">{episode ? "Payments and signed asset flows" : "Breach-day payments and signed asset flows"} through {through} ({currency})</p>
    {!episode && <p>Only breach-day payments and asset flows through the first reporting period are shown.</p>}
    {episode?.status === "Indeterminate" && <p>Detail stops at the first unknown payment or, if absent, the worst known date.</p>}
    {assets.some(a => a.hasEmbeddedOptionality) && <p className="text-warning">Schedules assume final maturity. Exercise can change timing and amounts.</p>}
    {assets.some(a => a.cashFlowsUnavailable || !a.cashFlows) && <p className="text-warning">Some asset schedules are unavailable.</p>}
    {movements.length ? <ol>{movements.map(({ date, detail }, i) => <li key={i} className="break-all">
      {date} · {detail}
    </li>)}</ol> : <p>No movements listed for this interval. Check opening liquidity and prior balances.</p>}
  </details>;
}
