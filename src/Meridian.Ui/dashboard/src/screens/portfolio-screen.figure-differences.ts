import { equalExactDecimals } from "@/lib/exact-financial-value";
import { isFinancialValue } from "@/lib/financial-value";
import { formatFinancialValue } from "@/lib/financial-value-format";
import { resolveKpi } from "@/lib/kpi-registry";
import { isTaxDecimalText } from "@/lib/ledger-tax-results-format";
import { describeMetricProvenance, type FigureDifferenceNote } from "@/lib/metric-trust";
import type { FinancialRecordExplorerDto, MetricProvenance, MetricSnapshot, TradingPosition } from "@/types";

/**
 * The retained explorer transports monetary figures as display text only. Preserve the
 * stated bases, but compare only the two unambiguous, whole position counts.
 */
export function buildPortfolioFigureDifferenceNote({
  headerMetrics,
  headerProvenance,
  explorer,
  retainedRunLabel
}: {
  headerMetrics: readonly MetricSnapshot[];
  headerProvenance: MetricProvenance;
  explorer: FinancialRecordExplorerDto | null;
  retainedRunLabel?: string;
}): FigureDifferenceNote | null {
  if (!explorer || explorer.isBlocked) return null;

  const counts = headerMetrics.filter(metric => metric.id === "portfolio-open-positions");
  const retained = resolveKpi("portfolio.retained-records", { portfolioExplorer: explorer });
  if (counts.length !== 1 || retained.status !== "available") return null;
  const [live] = counts;
  const count = live.financialValue;
  if (count != null && (!isFinancialValue(count) || count.availability !== "Complete" ||
      count.basis !== "PositionCount" || count.exactValue !== live.value)) return null;
  const wholeCount = /^(?:0|[1-9]\d*)$/;
  if (!wholeCount.test(live.value) || !wholeCount.test(retained.value) || live.value === retained.value) return null;

  const scopeValue = (label: string) =>
    explorer.scopeItems.find(item => item.label.trim().toLowerCase() === label)?.value.trim() || null;
  const retainedProvenance = {
    source: /^demo\b/i.test(scopeValue("source") ?? "")
      ? "Retained run records (demo portfolio data)"
      : "Retained run records",
    asOf: scopeValue("as of"),
    scope: retainedRunLabel ?? scopeValue("run") ?? scopeValue("run id")
  };
  const basis = explorer.summaryItems.find(item => /^(net exposure|market value)$/i.test(item.label.trim()));
  const exposure = headerMetrics.find(metric => metric.id === "portfolio-total-exposure")?.financialValue;
  const basisNote = basis && isFinancialValue(exposure) && exposure.exactValue != null &&
      (exposure.basis === "GrossExposure" || exposure.basis === "GrossMarketValue")
    ? ` Live holdings report gross exposure. Retained run records report ${basis.label.trim().toLowerCase()}.`
    : "";

  return {
    title: "Why these differ",
    summary: `Live holdings and Retained run records read different records, so their figures are not expected to match.${basisNote}`,
    unexplained: false,
    rows: [{ key: "positions", label: live.label, first: live.value, second: retained.value }],
    sources: [
      { name: "Live holdings", text: describeMetricProvenance(headerProvenance) ?? "Source not stated" },
      { name: "Retained run records", text: describeMetricProvenance(retainedProvenance) ?? retainedProvenance.source }
    ]
  };
}

type ComparablePosition = Pick<TradingPosition, "symbol" | "positionKey" | "quantityValue" | "averagePriceExact" | "currency" | "contractMultiplierValue">;

// One symbol can represent several accounts or contracts. No arbitrary first/last row wins.
function uniquePositions(rows: readonly ComparablePosition[]) {
  const bySymbol = new Map<string, ComparablePosition | null>();
  for (const row of rows) {
    const key = row.symbol.trim().toUpperCase();
    if (key) bySymbol.set(key, bySymbol.has(key) ? null : row);
  }
  return bySymbol;
}

function completeValue(value: TradingPosition["quantityValue"], basis: string) {
  return isFinancialValue(value) && value.availability === "Complete" && value.basis === basis ? value.exactValue : null;
}

export function buildPositionSourceDifferences({
  holdings,
  session,
  sessionLabel
}: {
  holdings: readonly ComparablePosition[] | null | undefined;
  session: readonly ComparablePosition[] | null | undefined;
  sessionLabel: string;
}): string[] {
  if (!holdings?.length || !session?.length) return [];
  const bySymbol = uniquePositions(session);
  const differences: string[] = [];
  for (const [symbol, live] of uniquePositions(holdings)) {
    const selected = bySymbol.get(symbol);
    if (!live || !selected || (live.positionKey && selected.positionKey && live.positionKey !== selected.positionKey)) continue;
    if (live.contractMultiplierValue || selected.contractMultiplierValue) {
      const multiplier = (row: ComparablePosition) => completeValue(row.contractMultiplierValue, "ContractMultiplier");
      if (!equalExactDecimals(multiplier(live), multiplier(selected))) continue;
    }

    const quantity = completeValue(live.quantityValue, "SignedQuantity");
    const sessionQuantity = completeValue(selected.quantityValue, "SignedQuantity");
    const show = (measure: string, first: string, second: string) =>
      differences.push(`${symbol} ${measure} · Live holdings ${first} · ${sessionLabel} ${second}`);
    if (quantity && sessionQuantity && !equalExactDecimals(quantity, sessionQuantity)) {
      show("signed quantity", formatFinancialValue(live.quantityValue, "quantity"), formatFinancialValue(selected.quantityValue, "quantity"));
    }
    const price = live.averagePriceExact;
    const sessionPrice = selected.averagePriceExact;
    const currency = live.currency;
    if (currency && /^[A-Z]{3}$/.test(currency) && currency === selected.currency &&
        isTaxDecimalText(price) && isTaxDecimalText(sessionPrice) && !equalExactDecimals(price, sessionPrice)) {
      const money = (exactValue: string) => formatFinancialValue({ availability: "Complete", currency, exactValue }, "money");
      show("average price", money(price), money(sessionPrice));
    }
  }
  return differences;
}
