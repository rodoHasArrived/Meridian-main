import { useEffect, useRef, useState } from "react";
import { BondOpportunityPricing } from "@/components/meridian/bond-opportunity-pricing";
import { BondOpportunityStudies } from "@/components/meridian/bond-opportunity-studies";
import { BondScreeningPanel, type BondResearchShortlist } from "@/components/meridian/bond-screening-panel";
import { BondSavedComparison } from "@/components/meridian/bond-saved-comparison";
import { BondWorkflowPanel } from "@/components/meridian/bond-workflow-panel";
import type { BondScreeningQuery } from "@/types/bond-workflow.types";

export function BondOpportunityResearch({ savedFiltersScope }: { savedFiltersScope?: string }) {
  const [asOf] = useState(() => new Date().toISOString().slice(0, 10));
  const [comparison, setComparison] = useState<{ shortlist: BondResearchShortlist; version: number } | null>(null);
  const [terms, setTerms] = useState<BondScreeningQuery | null>(null);
  const [savedVersion, setSavedVersion] = useState(0);
  const open = (shortlist: BondResearchShortlist) =>
    setComparison((current) => ({ shortlist, version: (current?.version ?? 0) + 1 }));
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (comparison) heading.current?.focus();
  }, [comparison]);

  return <section aria-label="Bond opportunity research" className="space-y-4">
    <BondScreeningPanel asOf={asOf} savedFiltersScope={savedFiltersScope} onShortlist={open} onScreened={setTerms} />
    {terms ? <BondOpportunityPricing key={JSON.stringify(terms)} terms={terms} onShortlist={open}
      onSaved={() => setSavedVersion((version) => version + 1)} /> : null}
    <BondOpportunityStudies savedVersion={savedVersion} onShortlist={open} />
    {comparison ? <div className="space-y-2">
      <h3 ref={heading} tabIndex={-1} className="text-sm font-semibold">Selected bond research population</h3>
      <p className="text-xs text-muted-foreground">
        {comparison.shortlist.securityIds.length} selected bonds. Later screens leave this comparison's membership and criteria intact.
      </p>
      <BondWorkflowPanel key={comparison.version} securityId={comparison.shortlist.securityIds[0]} shortlist={comparison.shortlist} />
    </div> : <BondSavedComparison requests={[]} />}
  </section>;
}
