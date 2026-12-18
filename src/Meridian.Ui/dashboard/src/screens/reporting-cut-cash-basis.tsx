import { useState } from "react";
import { Button } from "@/components/ui/button";
import { formatCurrencyAmount, formatCountOfTotal, VALUE_STATE_LABELS } from "@/lib/format";
import type { PortfolioReportingCut, PortfolioReportingLiveView } from "@/types";
import { ReportingTreasuryEvidence } from "./reporting-treasury-evidence";

const retainedPrefix = "reporting-portfolio-cut:";

export function isRetained(cut: PortfolioReportingCut | PortfolioReportingLiveView) {
  return "cutId" in cut ? cut.cutId.startsWith(retainedPrefix) : cut.viewId.startsWith("reporting-live-view:" + retainedPrefix);
}

// Retained cuts can omit a metric entirely. The scalar alone defaults to zero in that case.
export function retainedAmount(cut: PortfolioReportingCut | PortfolioReportingLiveView, metric: "Cash" | "PendingSettlement") {
  const retained = isRetained(cut);
  if (retained && !cut.tags?.includes("metric:" + metric)) return "No retained line";
  if (cut.kind === "Strategy" && metric === "PendingSettlement") return "Not applicable";
  const amount = metric === "Cash" ? cut.totalCash : cut.pendingSettlement;
  return formatCurrencyAmount(amount, cut.currency, { showCode: true });
}

function profileFor(cut: PortfolioReportingCut) {
  if (cut.kind !== "Fund" || !cut.cutId.startsWith(retainedPrefix)) return null;
  const profile = cut.cutId.slice(retainedPrefix.length);
  const tags = cut.tags?.filter(tag => tag.startsWith("fund:")) ?? [];
  return profile && profile !== "unknown-fund" && tags.length === 1 && tags[0].slice(5).trim() === profile ? profile : null;
}

export function ReportingCutCashBasis({ cut }: { cut: PortfolioReportingCut }) {
  const [open, setOpen] = useState(false);
  const profile = profileFor(cut);
  const retained = cut.cutId.startsWith(retainedPrefix);
  if (cut.kind === "Strategy") return <p className="mt-3 text-xs">Run cash · {retainedAmount(cut, "Cash")}. Account settlement is unavailable for strategy runs.</p>;

  return <div role="group" aria-label={`${cut.label} cash basis`} className="mt-3 space-y-2 border-t border-border pt-3 text-xs">
    {cut.cashPositions?.length ? <>
      <p className="font-medium">Account observations · No conversion</p>
      {cut.cashPositions.map(row => {
        const observed = row.accountCount - row.accountsWithoutObservation;
        const settled = observed - row.accountsWithoutPendingSettlement;
        const amount = (value: number | null, count: number) => row.currency === "UNSPECIFIED" ? "Total withheld"
          : count > 0 && value != null ? formatCurrencyAmount(value, row.currency, { showCode: true }) : "Not reported";
        return <div key={row.currency} className="space-y-1">
          <p className="font-medium">{row.currency} · {row.isReportingCurrency ? "Reporting currency" : "Excluded from reporting total"}</p>
          <p>Cash {amount(row.reportedCash, observed)} · {formatCountOfTotal(observed, row.accountCount, "account")}</p>
          <p>Pending {amount(row.reportedPendingSettlement, settled)} · {formatCountOfTotal(settled, row.accountCount, "account")}</p>
          <p>Balance dates · {row.oldestObservationDate ?? VALUE_STATE_LABELS.unavailable} to {row.latestObservationDate ?? VALUE_STATE_LABELS.unavailable}</p>
        </div>;
      })}
    </> : retained ? <>
      <p className="font-medium">Retained report · Reporting label {cut.currency}</p>
      <p>Cash · {retainedAmount(cut, "Cash")}</p>
      <p>Pending settlement · {retainedAmount(cut, "PendingSettlement")}</p>
    </> : <>
      <p>Account cash and settlement coverage unavailable</p>
      {cut.totalCash !== 0 && <p>Cut cash · {retainedAmount(cut, "Cash")}</p>}
      {cut.pendingSettlement !== 0 && <p>Cut settlement · {retainedAmount(cut, "PendingSettlement")}</p>}
    </>}
    {cut.cashBasisNote && !cut.cashPositions?.some(row => row.currency === "UNSPECIFIED") && <p className="text-muted-foreground">{cut.cashBasisNote}</p>}
    {profile ? <>
      <Button size="sm" variant="outline" aria-haspopup="dialog" aria-label={`Inspect current accounts for ${profile}`}
        onClick={() => setOpen(true)}>Inspect current accounts</Button>
      {open && <ReportingTreasuryEvidence key={profile} profile={profile} close={() => setOpen(false)} />}
    </> : retained && <p>Current accounts unavailable without a matching fund profile tag.</p>}
  </div>;
}
