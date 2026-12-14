import { formatCurrency, VALUE_STATE_LABELS } from "@/lib/format";
import type { PortfolioReportingCut, TreasuryCashPosition } from "@/types";

export interface ReportingCutCashBasisRow {
  currency: string;
  cash: string;
  pendingSettlement: string;
  coverage: string;
}

/**
 * Rows for cash reported in a currency other than the cut's. These amounts are not in the cut total.
 */
export function buildReportingCutCashBasisRows(cut: PortfolioReportingCut): ReportingCutCashBasisRow[] {
  return (cut.cashPositions ?? [])
    .filter((position) => !position.isReportingCurrency)
    .map((position) => ({
      currency: position.currency,
      cash: formatPositionAmount(position.reportedCash, position.currency),
      pendingSettlement: formatPositionAmount(position.reportedPendingSettlement, position.currency),
      coverage: describeCoverage(position)
    }));
}

/**
 * Coverage of the cut total itself when some of its own-currency accounts have no balance
 * observation. It carries no amount: the observed cash is already in the total.
 */
export function describeReportingCutTotalCoverage(cut: PortfolioReportingCut): string | null {
  const position = (cut.cashPositions ?? []).find((candidate) => candidate.isReportingCurrency);
  if (!position || position.accountsWithoutObservation === 0) {
    return null;
  }
  return `The ${position.currency} total covers ${describeCoverage(position)}.`;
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
  const totalCoverage = describeReportingCutTotalCoverage(cut);
  if (rows.length === 0 && !totalCoverage && !cut.cashBasisNote) {
    return null;
  }

  return (
    <div role="group" aria-label={`${cut.label} cash basis`} className="mt-3 border-t border-border/60 pt-2 text-xs">
      {totalCoverage ? <p className="font-medium text-foreground">{totalCoverage}</p> : null}
      {rows.length > 0 ? (
        <>
          <p className="mt-1 font-medium text-foreground">Cash not in the {cut.currency} total</p>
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
        </>
      ) : null}
      {cut.cashBasisNote ? <p className="mt-1 leading-5 text-muted-foreground">{cut.cashBasisNote}</p> : null}
    </div>
  );
}
