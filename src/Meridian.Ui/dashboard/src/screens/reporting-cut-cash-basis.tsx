import { formatCurrency, VALUE_STATE_LABELS } from "@/lib/format";
import type { PortfolioReportingCut, TreasuryCashPosition } from "@/types";

export interface ReportingCutCashBasisRow {
  currency: string;
  cash: string;
  pendingSettlement: string;
  coverage: string;
}

/**
 * Rows for the cash a cut total does not include: other currencies, and any currency where an
 * account has no balance observation. A cut whose cash is complete in its own currency has none.
 */
export function buildReportingCutCashBasisRows(cut: PortfolioReportingCut): ReportingCutCashBasisRow[] {
  return (cut.cashPositions ?? [])
    .filter((position) => !position.isReportingCurrency || position.accountsWithoutObservation > 0)
    .map((position) => ({
      currency: position.currency,
      cash: formatPositionAmount(position.reportedCash, position.currency),
      pendingSettlement: formatPositionAmount(position.reportedPendingSettlement, position.currency),
      coverage: describeCoverage(position)
    }));
}

// A null amount was not reported by any account; showing 0.00 would claim a balance nobody observed.
function formatPositionAmount(value: number | null, currency: string): string {
  return value === null ? VALUE_STATE_LABELS.unavailable : formatCurrency(value, { currency });
}

function describeCoverage(position: TreasuryCashPosition): string {
  const observed = position.accountCount - position.accountsWithoutObservation;
  const base = `${observed} of ${position.accountCount} account${position.accountCount === 1 ? "" : "s"} observed`;
  return position.latestObservationDate ? `${base}, latest ${position.latestObservationDate}` : base;
}

export function ReportingCutCashBasis({ cut }: { cut: PortfolioReportingCut }) {
  const rows = buildReportingCutCashBasisRows(cut);
  if (rows.length === 0 && !cut.cashBasisNote) {
    return null;
  }

  return (
    <div role="group" aria-label={`${cut.label} cash basis`} className="mt-3 border-t border-border/60 pt-2 text-xs">
      <p className="font-medium text-foreground">Cash not in the {cut.currency} total</p>
      {rows.length > 0 ? (
        <ul className="mt-1 space-y-1">
          {rows.map((row) => (
            <li key={row.currency} className="flex flex-wrap justify-between gap-x-3 text-muted-foreground">
              <span className="font-mono text-foreground">
                {row.currency} {row.cash}
              </span>
              <span>
                Settlement {row.pendingSettlement} · {row.coverage}
              </span>
            </li>
          ))}
        </ul>
      ) : null}
      {cut.cashBasisNote ? <p className="mt-1 leading-5 text-muted-foreground">{cut.cashBasisNote}</p> : null}
    </div>
  );
}
