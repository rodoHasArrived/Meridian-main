import { Link } from "react-router-dom";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";

export type CashForecastKind = "portfolio" | "account" | "run" | "fund";

const FORECASTS: Record<CashForecastKind, { answers: string; link: string; route: string }> = {
  portfolio: {
    answers: "This view answers: will the portfolio, or the account you selected, run short of cash on a coming day?",
    link: "Portfolio cash ladder", route: WORKSTATION_ROUTE_CATALOG.portfolioCashLadder
  },
  account: {
    answers: "This view answers: does one account's cash add up, from what it held to what was received and what is still expected?",
    link: "Account cash forecast", route: `${WORKSTATION_ROUTE_CATALOG.accountingReconciliation}?oversight=forecast#account-oversight`
  },
  run: {
    answers: "This view answers: how much cash did one strategy run take in and pay out? It uses that run's own records, not a live account.",
    link: "Strategy run cash flow", route: WORKSTATION_ROUTE_CATALOG.portfolioAttribution
  },
  fund: {
    answers: "This view answers: can the fund pay redemptions and distributions from its settled cash and capital calls?",
    link: "Fund liquidity", route: `${WORKSTATION_ROUTE_CATALOG.accountingCapitalAccounts}#capital-liquidity`
  }
};

/** Four screens forecast cash for different purposes. Each says which question it answers and links to the others. */
export function CashForecastGuide({ current }: { current: CashForecastKind }) {
  const others = (Object.keys(FORECASTS) as CashForecastKind[]).filter(kind => kind !== current);
  return <p className="text-sm text-muted-foreground" data-cash-forecast={current}>
    {FORECASTS[current].answers} For other questions, see{" "}
    {others.map((kind, index) => <span key={kind}>
      {index === 0 ? "" : index === others.length - 1 ? " or " : ", "}
      <Link className="underline underline-offset-2" to={FORECASTS[kind].route}>{FORECASTS[kind].link}</Link>
    </span>)}.
  </p>;
}
