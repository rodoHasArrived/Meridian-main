import { compareHoldingsReplaySince, deleteHoldingsReplayRecord, keepHoldingsReplay, listHoldingsReplayRecords, readHoldingsReplayRecord } from "@/lib/api/holdings-period-replay.api";
import { formatNumber } from "@/lib/format";
import { KeptStudies, comparedAmount, comparedShare, type KeptStudy } from "@/screens/portfolio-kept-studies";
import { BASIS_CHOICE_LABELS } from "@/screens/portfolio-price-basis";
import { ReplayResult } from "@/screens/portfolio-period-replay-result";
import type { HoldingsPeriodReplay, HoldingsPeriodReplayRequest, HoldingsReplayMeasure, HoldingsReplayRecord, HoldingsReplayRecordSummary, HoldingsReplaySince } from "@/types/holdings-period-replay";

/** The period and assumptions in a few words, naming only what is not the default. */
export function describeReplay(study: { assumptions: HoldingsPeriodReplayRequest; from: string | null; to: string | null }): string {
  const { assumptions } = study;
  return [
    `${study.from} to ${study.to}`,
    ...(assumptions.stretchSessions !== null ? [`costliest ${assumptions.stretchSessions} days`] : []),
    ...(assumptions.priceBasis !== "adjusted" ? [`closes ${BASIS_CHOICE_LABELS[assumptions.priceBasis].toLowerCase()}`] : []),
    ...(assumptions.barSource ? [`from ${assumptions.barSource}`] : []),
    ...(assumptions.volatilityChangePoints !== 0 ? [`volatility ${formatNumber(assumptions.volatilityChangePoints, { signed: true, maximumFractionDigits: 2 })} points`] : []),
    ...(assumptions.optionRatePercent !== 4 ? [`option rate ${formatNumber(assumptions.optionRatePercent, { maximumFractionDigits: 2 })}%`] : []),
    ...(assumptions.optionDividendYieldPercent !== 0 ? [`option dividend yield ${formatNumber(assumptions.optionDividendYieldPercent, { maximumFractionDigits: 2 })}%`] : []),
    ...assumptions.standIns.map(item => `${item.symbol} moved like ${item.movesLike}`),
    ...(assumptions.trades.length > 0 ? [`${assumptions.trades.length} ${assumptions.trades.length === 1 ? "trade" : "trades"} tried`] : [])
  ].join(", ");
}

const lowestDay = (measure: HoldingsReplayMeasure | null) => measure === null ? "Not measured" : measure.worstDate ?? "Never below the start";

const KEPT_REPLAY: KeptStudy<HoldingsPeriodReplayRequest, HoldingsReplayRecordSummary, HoldingsReplayRecord, HoldingsReplaySince> = {
  noun: "replay",
  keptWithIt: "The holdings, prices and the period's stored closes are kept with it.",
  emptyText: "None kept for this account yet. Replay a period, then keep the result to see later what changed.",
  changeLabel: "Change by the end",
  differenceTitle: "Why the change by the end differs by",
  keep: (replay, name, note, fundAccountId, options) => keepHoldingsReplay({ replay, name, note }, fundAccountId, options),
  list: listHoldingsReplayRecords,
  read: readHoldingsReplayRecord,
  compare: compareHoldingsReplaySince,
  remove: deleteHoldingsReplayRecord,
  describe: describeReplay,
  change: row => row.endChange,
  measures: since => [
    { id: "end", label: "Change by the end", then: comparedAmount(since.then?.endChange, since.currencyThen), now: comparedAmount(since.now?.endChange, since.currency) },
    ...comparedShare("end-share", "As a share of portfolio value", since.then?.endOfPortfolio, since.now?.endOfPortfolio),
    { id: "worst", label: "Lowest point against the start", then: comparedAmount(since.then?.worstChange, since.currencyThen), now: comparedAmount(since.now?.worstChange, since.currency) },
    { id: "worst-day", label: "Day of the lowest point", then: lowestDay(since.then), now: lowestDay(since.now) }
  ],
  result: record => <ReplayResult replay={record.result} />
};

/** Period replays kept for this account. */
export function PortfolioKeptReplays({ shown, latest, onReuse }: {
  shown: boolean;
  /** The replay on screen, or null when there is none to keep. */
  latest: HoldingsPeriodReplay | null;
  onReuse: (assumptions: HoldingsPeriodReplayRequest) => void;
}) {
  return <KeptStudies study={KEPT_REPLAY} shown={shown} keepable={latest?.current ? latest.assumptions : null} onReuse={row => onReuse(row.assumptions)} />;
}
