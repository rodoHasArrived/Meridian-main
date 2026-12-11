import { useEffect, useRef, useState } from "react";
import { BondScreeningPanel, type BondResearchShortlist } from "@/components/meridian/bond-screening-panel";
import { BondSavedComparison } from "@/components/meridian/bond-saved-comparison";
import { BondWorkflowPanel } from "@/components/meridian/bond-workflow-panel";

export function BondOpportunityResearch({ savedFiltersScope }: { savedFiltersScope?: string }) {
  const [asOf] = useState(() => new Date().toISOString().slice(0, 10));
  const [comparison, setComparison] = useState<{ shortlist: BondResearchShortlist; version: number } | null>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (comparison) heading.current?.focus();
  }, [comparison]);

  return <section aria-label="Bond opportunity research" className="space-y-4">
    <BondScreeningPanel asOf={asOf} savedFiltersScope={savedFiltersScope}
      onShortlist={(shortlist) => setComparison((current) => ({ shortlist, version: (current?.version ?? 0) + 1 }))} />
    {comparison ? <div className="space-y-2">
      <h3 ref={heading} tabIndex={-1} className="text-sm font-semibold">Selected bond research population</h3>
      <p className="text-xs text-muted-foreground">
        {comparison.shortlist.securityIds.length} selected bonds. Later screens leave this comparison's membership and criteria intact.
      </p>
      <BondWorkflowPanel key={comparison.version} securityId={comparison.shortlist.securityIds[0]} shortlist={comparison.shortlist} />
    </div> : <BondSavedComparison requests={[]} />}
  </section>;
}
