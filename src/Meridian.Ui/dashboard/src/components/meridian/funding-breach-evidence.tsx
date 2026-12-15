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
  const payments = result.liabilities.filter(f => f.currency === currency &&
    (f.paymentDate === breach || (breach === result.analysisStart && f.paymentDate < breach)));
  const assets = result.assets.filter(a => a.currency === currency);
  const through = episode?.status === "Recovered" && episode.recoveryDate && episode.recoveryDate < period.end
    ? episode.recoveryDate : period.end;
  const receipts = assets.flatMap(a => a.cashFlows ?? [])
    .filter(f => f.currency === currency && f.paymentDate > result.analysisStart &&
      f.paymentDate >= breach && f.paymentDate <= through)
    .sort((a, b) => a.paymentDate.localeCompare(b.paymentDate));

  return <details className="space-y-2 rounded border border-border p-2 text-xs">
    <summary className="cursor-pointer font-medium">Investigate {currency} shortfall on {breach}</summary>
    <p>Base ladder without reinvestment. Same-day flows are netted at day end. Later payments are omitted from this detail.</p>
    {episode
      ? <p>Worst known shortfall {bondDecimalText(episode.worstShortfall)} {currency} on {episode.worstShortfallDate}. {episodeOutcome(episode)}</p>
      : <p>Daily episodes unavailable for this run. {closingEvidence(ladder, breach)}</p>}
    {!ladder.isComplete && <p className="text-warning">Incomplete ladder. Observed amounts cannot establish full coverage.</p>}
    {ladder.liabilityFlowsBeyondHorizon > 0 && <p>Payments beyond this horizon excluded: {ladder.liabilityFlowsBeyondHorizon}</p>}
    <p className="font-medium">Payments charged on the breach date ({currency})</p>
    {payments.length ? <ul>{payments.map(f => <li key={f.flowId} className="break-all">
      {f.flowId} · {f.basis} · {bondDecimalText(f.amount, "Amount unavailable")}
      {f.paymentDate < breach && ` · overdue from ${f.paymentDate}`}
    </li>)}</ul> : <p>No payment listed for this date. Check opening liquidity and prior balances.</p>}
    <p className="font-medium">Signed asset flows from breach through {through} ({currency})</p>
    {assets.some(a => a.hasEmbeddedOptionality) && <p className="text-warning">Schedules assume final maturity. Exercise can change timing and amounts.</p>}
    {assets.some(a => a.cashFlowsUnavailable || !a.cashFlows) && <p className="text-warning">Some asset schedules are unavailable.</p>}
    {receipts.length ? <ul>{receipts.map((f, i) => <li key={i} className="break-all">
      {f.paymentDate} · {f.paymentDate === breach ? "Same day" : "After breach"} · {f.securityId} · {f.isForecast ? "Forecast" : "Contractual"} · interest {bondDecimalText(f.interest)} · principal {bondDecimalText(f.principal)}
    </li>)}</ul> : <p>No asset flows listed for this interval.</p>}
  </details>;
}
