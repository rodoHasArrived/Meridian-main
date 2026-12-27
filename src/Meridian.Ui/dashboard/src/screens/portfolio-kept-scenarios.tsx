import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { compareHoldingsScenarioSince, deleteHoldingsScenarioRecord, keepHoldingsScenario, listHoldingsScenarioRecords, readHoldingsScenarioRecord } from "@/lib/api/holdings-scenario.api";
import { formatNumber, formatPercent } from "@/lib/format";
import { choicesHrefForRecord } from "@/screens/portfolio-choices.form";
import { KeptStudies, comparedAmount, comparedShare, type KeptStudy } from "@/screens/portfolio-kept-studies";
import { ScenarioResult } from "@/screens/portfolio-scenario-result";
import type { HoldingsScenario, HoldingsScenarioBreach, HoldingsScenarioRecord, HoldingsScenarioRecordSummary, HoldingsScenarioRequest, HoldingsScenarioSince } from "@/types/holdings-scenario";

/** The assumptions in a few words, naming only what changes. */
export function describeAssumptions(request: HoldingsScenarioRequest): string {
  const signed = (value: number) => formatNumber(value, { signed: value !== 0, maximumFractionDigits: 2 });
  return [
    `Prices ${signed(request.priceChangePercent)}%`,
    ...request.symbolMoves.map(move => `${move.symbol} ${signed(move.priceChangePercent)}%`),
    ...(request.volatilityChangePoints !== 0 ? [`volatility ${signed(request.volatilityChangePoints)} points`] : []),
    ...(request.rateChangeBasisPoints !== 0 ? [`rates ${signed(request.rateChangeBasisPoints)} bp`] : []),
    ...(request.daysLater > 0 ? [`${request.daysLater} days later`] : []),
    ...(request.trades.length > 0 ? [`${request.trades.length} ${request.trades.length === 1 ? "trade" : "trades"} tried`] : [])
  ].join(", ");
}

function fall(breach: HoldingsScenarioBreach | null): string {
  if (!breach) return "Not measured";
  if (breach.status === "already-reached") return "Reached before prices move";
  return breach.status === "not-reached" ? "Not reached" : formatPercent(breach.priceChangePercent ?? 0, { maximumFractionDigits: 2, signed: true });
}

const KEPT_SCENARIO: KeptStudy<HoldingsScenarioRequest, HoldingsScenarioRecordSummary, HoldingsScenarioRecord, HoldingsScenarioSince> = {
  noun: "scenario",
  keptWithIt: "The holdings and prices used are kept with it.",
  emptyText: "None kept for this account yet. Reprice holdings, then keep the result to see later what changed.",
  changeLabel: "Change in value",
  differenceTitle: "Why it changed by",
  keep: (scenario, name, note, fundAccountId, options) => keepHoldingsScenario({ scenario, name, note }, fundAccountId, options),
  list: listHoldingsScenarioRecords,
  read: readHoldingsScenarioRecord,
  compare: compareHoldingsScenarioSince,
  remove: deleteHoldingsScenarioRecord,
  describe: study => describeAssumptions(study.assumptions),
  change: row => row.change,
  measures: since => [
    { id: "change", label: "Change in value", then: comparedAmount(since.then?.change, since.currencyThen), now: comparedAmount(since.now?.change, since.currency) },
    ...comparedShare("share", "As a share of portfolio value", since.then?.ofPortfolio, since.now?.ofPortfolio),
    ...(since.lossPercent !== null ? [{ id: "fall", label: `Fall that loses ${formatPercent(since.lossPercent, { maximumFractionDigits: 2 })}`, then: fall(since.fallThen), now: fall(since.fallNow) }] : [])
  ],
  result: record => <ScenarioResult scenario={record.result} />,
  actions: (row, fundAccountId) => (
    <Button asChild size="sm" variant="ghost"><Link to={choicesHrefForRecord(row, fundAccountId)} aria-label={`Try trades on ${row.name}`}>Try trades</Link></Button>
  )
};

/** Scenarios kept for this account. One can also be the start of a comparison of trades. */
export function PortfolioKeptScenarios({ shown, latest, onReuse }: {
  shown: boolean;
  /** The scenario on screen, or null when there is none to keep. */
  latest: HoldingsScenario | null;
  onReuse: (assumptions: HoldingsScenarioRequest) => void;
}) {
  return <KeptStudies study={KEPT_SCENARIO} shown={shown} keepable={latest?.current ? latest.assumptions : null} onReuse={row => onReuse(row.assumptions)} />;
}
