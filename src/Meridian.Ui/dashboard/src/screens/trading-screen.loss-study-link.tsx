import { Link } from "react-router-dom";
import { lossStudyHref, lossStudyHrefForOrder } from "@/screens/portfolio-loss-study.form";
import { scenarioHrefForOrder } from "@/screens/portfolio-scenario.form";

/**
 * Opens the draft order as a trade to try in the portfolio's loss study and what-if scenario. They
 * use a new tab because leaving this page discards the draft. Only the scenario can price an option.
 */
export function OrderLossStudyLink({ symbol, side, quantity, fundAccountId }: { symbol: string; side: string; quantity: string; fundAccountId?: string | null }) {
  const order = { symbol, side, quantity, fundAccountId };
  const links = [
    { href: lossStudyHrefForOrder(order), text: "See how this order would change losses on past market days" },
    { href: scenarioHrefForOrder(order), text: "See how this order would change a market fall" }
  ];
  return links.map(({ href, text }) => href ? (
    <p key={text} className="text-xs">
      <Link className="font-medium underline underline-offset-4" to={href} target="_blank" rel="noopener noreferrer">
        {text}<span className="sr-only"> (opens a new tab)</span>
      </Link>
    </p>
  ) : null);
}

/** Stands where a one-day risk figure would: the figure needs its evidence, so this opens the study. */
export function LossStudyStat({ fundAccountId }: { fundAccountId?: string | null }) {
  return (
    <div className="workspace-header-card p-4">
      <div className="text-xs font-medium uppercase tracking-[0.12em] text-muted-foreground">Losses on past days</div>
      <Link className="mt-2 inline-block text-sm font-medium underline underline-offset-4" to={lossStudyHref(fundAccountId)}>Study these holdings</Link>
    </div>
  );
}
