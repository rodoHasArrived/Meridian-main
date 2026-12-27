import { useLocation, useSearchParams } from "react-router-dom";
import { SegmentedControl } from "@/components/ui/segmented-control";
import { PortfolioChoicesPanel } from "@/screens/portfolio-choices";
import { CHOICES_QUERY_KEYS, PORTFOLIO_CHOICES_SECTION_ID } from "@/screens/portfolio-choices.form";
import { PortfolioLossStudyPanel } from "@/screens/portfolio-loss-study";
import { LOSS_STUDY_QUERY_KEYS, PORTFOLIO_LOSS_STUDY_SECTION_ID } from "@/screens/portfolio-loss-study.form";
import { PortfolioPeriodReplayPanel } from "@/screens/portfolio-period-replay";
import { PERIOD_REPLAY_QUERY_KEYS, PORTFOLIO_PERIOD_REPLAY_SECTION_ID } from "@/screens/portfolio-period-replay.form";
import { PortfolioScenarioPanel } from "@/screens/portfolio-scenario";
import { RISK_STUDY_QUERY_KEY } from "@/screens/portfolio-risk-study-key";
import { PORTFOLIO_SCENARIO_SECTION_ID, SCENARIO_QUERY_KEYS } from "@/screens/portfolio-scenario.form";

const STUDIES = [
  { id: PORTFOLIO_LOSS_STUDY_SECTION_ID, label: "Worst single days", keys: LOSS_STUDY_QUERY_KEYS, Panel: PortfolioLossStudyPanel },
  { id: PORTFOLIO_PERIOD_REPLAY_SECTION_ID, label: "A past period", keys: PERIOD_REPLAY_QUERY_KEYS, Panel: PortfolioPeriodReplayPanel },
  { id: PORTFOLIO_SCENARIO_SECTION_ID, label: "Moves I choose", keys: SCENARIO_QUERY_KEYS, Panel: PortfolioScenarioPanel },
  { id: PORTFOLIO_CHOICES_SECTION_ID, label: "Trades side by side", keys: CHOICES_QUERY_KEYS, Panel: PortfolioChoicesPanel }
] as const;

/**
 * The studies of what the current holdings could lose, one at a time. None creates an order. A link to a
 * study's section opens it; otherwise the address says which was last on screen. The others stay
 * mounted, so switching keeps their inputs and results, but ask the host for nothing while hidden.
 */
export function PortfolioRiskStudies() {
  const { hash } = useLocation();
  const [params, setParams] = useSearchParams();
  const known = (id: string | null) => STUDIES.find(study => study.id === id)?.id;
  const active = known(hash.slice(1)) ?? known(params.get(RISK_STUDY_QUERY_KEY))
    ?? STUDIES.find(study => study.keys.some(name => params.has(name)))?.id ?? STUDIES[0].id;

  function choose(id: string) {
    const next = new URLSearchParams(params);
    next.set(RISK_STUDY_QUERY_KEY, id);
    setParams(next, { replace: true, preventScrollReset: true });
  }

  return (
    <section aria-labelledby="portfolio-risk-studies-title" className="grid min-w-0 gap-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 id="portfolio-risk-studies-title" className="text-sm font-semibold">What could these holdings lose?</h2>
        <SegmentedControl aria-label="Ways to look at losses" value={active} onChange={choose}
          options={STUDIES.map(({ id, label }) => ({ value: id, label }))} />
      </div>
      {STUDIES.map(({ id, label, Panel }) => (
        <div key={id} role="tabpanel" aria-label={label} hidden={id !== active} className="min-w-0"><Panel shown={id === active} /></div>
      ))}
    </section>
  );
}
