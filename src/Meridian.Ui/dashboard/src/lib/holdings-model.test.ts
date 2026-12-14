// @vitest-environment node
import { describe, expect, it } from "vitest";
import { buildHoldingsModel, holdingsTotalLine, totalExposureAmount } from "@/lib/holdings-model";
import { applyKpiScope } from "@/lib/kpi-registry";
import type { PortfolioWorkspaceResponse, TradingPosition, WorkstationFinancialValueDto } from "@/types";

const position = (overrides: Partial<TradingPosition> = {}): TradingPosition => ({
  symbol: "AAPL", side: "Long", quantity: "38", averagePrice: "142.20", markPrice: "188.40",
  dayPnl: "+$190", unrealizedPnl: "+$1,756", exposure: "$7,159", ...overrides
});
const portfolio = (positions: TradingPosition[], financialValue?: WorkstationFinancialValueDto) => ({
  positions,
  metrics: financialValue ? [{
    id: "portfolio-total-exposure", label: "Total exposure", value: "$37.7K", delta: "", tone: "default", financialValue
  }] : []
}) as PortfolioWorkspaceResponse;
const seeded = [
  position({ currency: "USD", marketValue: "7159.20", exposureExact: "7159.20", weight: "19.0%", weightBasis: "Gross exposure" }),
  position({ symbol: "VTI", quantity: "120", averagePrice: "205.00", markPrice: "254.50", unrealizedPnl: "+$5,940",
    exposure: "$30,540", currency: "USD", marketValue: "30540.00", exposureExact: "30540.00", weight: "81.0%", weightBasis: "Gross exposure" })
];
const gross: WorkstationFinancialValueDto = {
  exactValue: "37699.20", currency: "USD", basis: "GrossExposure", availability: "Complete", coveredCount: 2, totalCount: 2
};

describe("shared holdings model", () => {
  it("restates the authoritative headline without rounding the rows or recomputing the weights", () => {
    const model = buildHoldingsModel(portfolio(seeded, gross));
    expect(model.totalExposure.value).toBe("$37,699.20");
    expect(totalExposureAmount(model.totalExposure)).toBe("37699.20");
    expect(holdingsTotalLine(model)).toMatchObject({ exposure: "$37,699.20", exposureAmount: "37699.20", currency: "USD" });
    expect(model.rows.map((row) => row.exposureAmount)).toEqual(["7159.20", "30540.00"]);
    expect(model.rows.map((row) => row.weight.display)).toEqual(["19.0%", "81.0%"]);
    expect(model.rows[0].weight.reason).toBe("Gross exposure");
    expect(totalExposureAmount(applyKpiScope(model.totalExposure, { account: "unrelated" }))).toBeNull();
  });

  it("keeps partial coverage visible on the total line and unpriced rows unavailable", () => {
    const model = buildHoldingsModel(portfolio([...seeded, position({ symbol: "NVDA", markPrice: "—" })],
      { ...gross, availability: "Partial", totalCount: 3 }));
    expect(holdingsTotalLine(model).exposure).toContain("2 of 3");
    expect(JSON.parse(model.totalExposure.canonicalValue)).toMatchObject({
      value: "37699.20", currency: "USD", coveredCount: 2, totalCount: 3
    });
    expect(model.rows[2].marketValue.display).toBe("—");
    expect(model.rows[2].exposureAmount).toBeNull();
  });

  it("keeps both coverage and the last observation on a stale partial valuation", () => {
    const model = buildHoldingsModel(portfolio([...seeded, position({ symbol: "NVDA", markPrice: "—" })], {
      ...gross, basis: "GrossMarketValue", availability: "Stale", totalCount: 3, observedAtUtc: "2026-05-07T21:00:00Z"
    }));
    expect(holdingsTotalLine(model)).toMatchObject({
      exposure: "$37,699.20 · 2 of 3 holdings valued · Stale · observed 2026-05-07T21:00:00Z", exposureAmount: "37699.20"
    });
  });

  it("distinguishes an unknown mark, review, stale observation and eligible mark without inferring freshness", () => {
    const assessment = { symbol: "AAPL", valuationDate: "2026-11-15", observedOn: "2026-05-07", ageDays: 192, policyVersion: "v1" };
    const [undated, review, dated, current] = buildHoldingsModel(portfolio([
      seeded[0],
      { ...seeded[0], markFreshness: { ...assessment, status: "ReviewRequired", blockReason: "Insufficient confidence" } },
      { ...seeded[0], markFreshness: { ...assessment, status: "Stale" } },
      { ...seeded[0], markFreshness: { ...assessment, observedOn: "2026-11-14", ageDays: 1, status: "Current" } }
    ])).rows;
    expect(undated.marketValue).toMatchObject({ display: "$7,159.20", stale: false, staleLabel: "Freshness unknown" });
    expect(review.marketValue).toMatchObject({ stale: false, reason: "Insufficient confidence", staleLabel: "Review required · observed 2026-05-07" });
    expect(dated.marketValue).toMatchObject({ display: "$7,159.20", stale: true, staleLabel: "Stale · priced 2026-05-07" });
    expect(current.marketValue).toMatchObject({ display: "$7,159.20", stale: false, staleLabel: null });
  });

  it("keeps exact signed market values and supported weights independently of the displayed quantity and mark", () => {
    const [short, precise, zero] = buildHoldingsModel(portfolio([
      position({ side: "Short", quantity: "2", markPrice: "4.25", marketValue: "-850.00", currency: "USD",
        weight: "3.1%", weightBasis: "Net asset value", exposureExact: "850.00" }),
      position({ marketValue: "9007199254740993.123456789", currency: "EUR", weight: "2.1%" }),
      position({ marketValue: "0.00", currency: "USD", exposureExact: "0.00", weightBasis: "Gross exposure" })
    ])).rows;
    expect(short.marketValue.display).toBe("-$850.00");
    expect(short.exposureAmount).toBe("850.00");
    expect(short.weight).toMatchObject({ display: "3.1%", reason: "Net asset value" });
    expect(precise.marketValue.display).toBe("9,007,199,254,740,993.123456789 EUR");
    expect(precise.weight.display).toBe("—");
    expect(zero.marketValue.display).toBe("$0.00");
    expect(zero.exposureAmount).toBe("0.00");
    expect(zero.weight.display).toBe("—");
  });

  it("never recovers a missing financial value or currency from display labels", () => {
    const model = buildHoldingsModel(portfolio([
      position(),
      position({ exposure: "€40", marketValue: "40.00" }),
      position({ currency: "USD", marketValue: "7,159.20", exposureExact: "$7.16K" })
    ]));
    const [first, second, invalid] = model.rows;
    expect(first.currency).toMatchObject({ display: "—", reason: "The source did not supply a currency for this holding." });
    expect(first.marketValue.display).toBe("—");
    expect(first.marketValue.reason).toContain("exact market value");
    expect(second.currencyCode).toBeNull();
    expect(second.marketValue.display).toBe("40.00 · Currency unavailable");
    expect(second.weight.reason).toContain("calculation basis");
    expect(invalid.marketValue.display).toBe("—");
    expect(invalid.exposureAmount).toBeNull();
    expect(model.totalExposure.status).toBe("unavailable");
    expect(buildHoldingsModel(portfolio(seeded)).totalExposure.status).toBe("unavailable");
  });
});
