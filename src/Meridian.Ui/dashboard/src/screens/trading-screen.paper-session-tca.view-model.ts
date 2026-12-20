import { formatCount, formatCountOfTotal, formatDecimal, formatNumber, formatQuantity, formatTimestamp, pluralizeCount } from "@/lib/format";

/**
 * Wire shape of `SessionTcaReport` (src/Meridian.Execution/Services/SessionTcaReporter.cs), served by
 * GET /api/execution/sessions/{sessionId}/tca. Amounts are in the paper account's own currency; the
 * report does not name it, so the panel never prints a currency symbol.
 */
export interface SessionCommissionCoverage {
  reportedFills: number;
  reportedNotional: number;
  reportedCommission: number;
  /** Null when no fill reported a commission amount: no evidence, not a zero cost. */
  reportedRateBps: number | null;
}

export interface SessionTcaReport {
  sessionId: string;
  strategyId: string;
  generatedAtUtc: string;
  costSummary: {
    totalCommissions: number;
    totalBuyNotional: number;
    totalSellNotional: number;
    totalNotional: number;
    commissionRateBps: number;
    totalFills: number;
    buyFills: number;
    sellFills: number;
    commissionCoverage: SessionCommissionCoverage;
  };
  symbolSummaries: {
    symbol: string;
    totalBuyNotional: number;
    totalSellNotional: number;
    avgBuyPrice: number;
    avgSellPrice: number;
    totalCommission: number;
    commissionRateBps: number;
    totalFills: number;
    commissionCoverage: SessionCommissionCoverage;
  }[];
  outliers: {
    orderId: string;
    symbol: string;
    notional: number;
    commission: number;
    commissionRateBps: number;
    filledAt: string;
  }[];
  executionQuality: {
    ordersWithLimitPrice: number;
    avgLimitPriceImprovementBps: number;
    medianTimeToFillSeconds: number;
    timedFillCount: number;
    benchmarkedFillCount: number;
  };
}

export interface TcaValueRow {
  label: string;
  value: string;
  detail?: string;
}

export interface TcaSymbolRow {
  symbol: string;
  fills: string;
  buyNotional: string;
  sellNotional: string;
  avgBuyPrice: string;
  avgSellPrice: string;
  commission: string;
  rate: string;
}

export interface TcaOutlierRow {
  key: string;
  orderId: string;
  symbol: string;
  notional: string;
  commission: string;
  rate: string;
  /** Already formatted with formatTimestamp. */
  filledAtLabel: string;
}

export interface PaperSessionTcaView {
  sessionId: string;
  isEmpty: boolean;
  emptyText: string;
  coverageTone: "success" | "warning";
  coverageTitle: string;
  coverageDetail: string;
  costRows: TcaValueRow[];
  qualityRows: TcaValueRow[];
  symbolRows: TcaSymbolRow[];
  outlierRows: TcaOutlierRow[];
  outlierText: string;
  provenanceText: string;
  scopeText: string;
}

const NO_COMMISSION_EVIDENCE = "No commission reported";

function amount(value: number): string {
  return formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

function bps(value: number | null): string {
  return value === null ? NO_COMMISSION_EVIDENCE : `${formatDecimal(value, 2)} bps`;
}

function price(value: number, quantityFills: boolean): string {
  // The reporter writes 0 when a symbol has no fills on that side; that is absence, not a price.
  return quantityFills && value > 0 ? formatQuantity(value, { maxDecimals: 4, minDecimals: 2 }) : "No fills";
}

/**
 * Builds the transaction-cost view for one paper session. Commission evidence is kept separate from
 * notional: a fill without a commission amount lowers coverage and is never shown as a free fill, and
 * the headline rate is the rate over fills that reported a commission. The all-fill rate is shown
 * beside it only when the two differ in meaning.
 */
export function buildPaperSessionTcaView(report: SessionTcaReport): PaperSessionTcaView {
  const { costSummary: costs, executionQuality: quality } = report;
  const coverage = costs.commissionCoverage;
  const totalFills = costs.totalFills;
  const uncovered = Math.max(0, totalFills - coverage.reportedFills);
  const isEmpty = totalFills === 0;

  let coverageTone: PaperSessionTcaView["coverageTone"] = "success";
  let coverageTitle = "Every fill reported a commission";
  let coverageDetail = `${formatCountOfTotal(coverage.reportedFills, totalFills, "fill")} carried a commission amount, including zero.`;
  if (coverage.reportedFills === 0) {
    coverageTone = "warning";
    coverageTitle = "No commission evidence";
    coverageDetail = `None of the ${pluralizeCount(totalFills, "fill")} carried a commission amount. Costs are unknown, not zero.`;
  } else if (uncovered > 0) {
    coverageTone = "warning";
    coverageTitle = "Commission coverage is partial";
    coverageDetail = `${pluralizeCount(uncovered, "fill")} of ${formatCount(totalFills)} carried no commission amount. `
      + `The rate over all fills (${formatDecimal(costs.commissionRateBps, 2)} bps) understates cost; use the rate over reported fills.`;
  }

  const costRows: TcaValueRow[] = [
    {
      label: "Commission rate (reported fills)",
      value: bps(coverage.reportedRateBps),
      detail: coverage.reportedFills > 0 ? `Over ${amount(coverage.reportedNotional)} of notional` : undefined
    },
    { label: "Total commissions", value: amount(costs.totalCommissions) },
    {
      label: "Total notional",
      value: amount(costs.totalNotional),
      detail: `Buy ${amount(costs.totalBuyNotional)} · Sell ${amount(costs.totalSellNotional)}`
    },
    {
      label: "Fills",
      value: formatCount(totalFills),
      detail: `${formatCount(costs.buyFills)} buy · ${formatCount(costs.sellFills)} sell`
    }
  ];

  const qualityRows: TcaValueRow[] = [
    {
      label: "Limit-price improvement",
      value: quality.benchmarkedFillCount > 0 ? `${formatDecimal(quality.avgLimitPriceImprovementBps, 2, { signed: true })} bps` : "No limit-priced fills",
      detail: quality.benchmarkedFillCount > 0
        ? `Notional-weighted over ${formatCountOfTotal(quality.benchmarkedFillCount, totalFills, "fill")} from ${pluralizeCount(quality.ordersWithLimitPrice, "limit order")}; positive is better than the limit`
        : "Market orders have no limit to compare against"
    },
    {
      label: "Median time to fill",
      value: quality.timedFillCount > 0 ? `${formatNumber(quality.medianTimeToFillSeconds, { maximumFractionDigits: 3 })} s` : "No order timing retained",
      detail: quality.timedFillCount > 0
        ? `From order creation, over ${formatCountOfTotal(quality.timedFillCount, totalFills, "fill")}`
        : undefined
    }
  ];

  const symbolRows: TcaSymbolRow[] = report.symbolSummaries.map((row) => ({
    symbol: row.symbol,
    fills: formatCount(row.totalFills),
    buyNotional: amount(row.totalBuyNotional),
    sellNotional: amount(row.totalSellNotional),
    avgBuyPrice: price(row.avgBuyPrice, row.totalBuyNotional > 0),
    avgSellPrice: price(row.avgSellPrice, row.totalSellNotional > 0),
    commission: row.commissionCoverage.reportedFills > 0 ? amount(row.totalCommission) : NO_COMMISSION_EVIDENCE,
    rate: row.commissionCoverage.reportedFills < row.totalFills && row.commissionCoverage.reportedFills > 0
      ? `${bps(row.commissionCoverage.reportedRateBps)} (${formatCountOfTotal(row.commissionCoverage.reportedFills, row.totalFills, "fill")})`
      : bps(row.commissionCoverage.reportedRateBps)
  }));

  const outlierRows: TcaOutlierRow[] = report.outliers.map((row, index) => ({
    key: `${row.orderId}-${index}`,
    orderId: row.orderId,
    symbol: row.symbol,
    notional: amount(row.notional),
    commission: amount(row.commission),
    rate: bps(row.commissionRateBps),
    filledAtLabel: formatTimestamp(row.filledAt)
  }));

  return {
    sessionId: report.sessionId,
    isEmpty,
    emptyText: "This session has no usable fills yet, so there are no transaction costs to analyse.",
    coverageTone,
    coverageTitle,
    coverageDetail,
    costRows,
    qualityRows,
    symbolRows,
    outlierRows,
    outlierText: outlierRows.length > 0
      ? `${pluralizeCount(outlierRows.length, "fill")} charged more than three times the session's median commission rate.`
      : "No fill charged more than three times the session's median commission rate.",
    provenanceText: `Computed ${formatTimestamp(report.generatedAtUtc)} from the session's retained fill and order history for strategy ${report.strategyId}.`,
    scopeText: "Amounts are in the paper account's currency, which the report does not name. Notional is quantity × price × contract multiplier (clean principal for percentage-of-par quotes). "
      + "This analysis covers commissions and limit prices only; it has no arrival-price, VWAP or market-impact benchmark. Paper fills are simulated."
  };
}
