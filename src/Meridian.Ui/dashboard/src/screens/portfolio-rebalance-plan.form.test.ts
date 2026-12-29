import { describe, expect, it } from "vitest";
import {
  EMPTY_REBALANCE_PLAN_FORM,
  holdingsFromBlotter,
  parseRebalancePlanForm,
  type RebalancePlanForm
} from "@/screens/portfolio-rebalance-plan.form";
import type { ExecutionBlotterPosition, ExecutionBlotterSnapshot } from "@/types/execution-blotter.types";

const filled: RebalancePlanForm = {
  ...EMPTY_REBALANCE_PLAN_FORM,
  account: " paper-1 ",
  currency: "usd",
  settledCash: "25,000",
  sleeves: "momentum, 100000, aapl 50%, MSFT 30\n# a comment\nvalue, 50000, AAPL 40%, XOM 20%",
  holdings: "AAPL, 300, 200\nMSFT, 100, 400\nXOM, 0, 100",
  workingOrders: "ord-1, aapl, BUY, 20, 190"
};

function problemsOf(form: RebalancePlanForm): string[] {
  const parsed = parseRebalancePlanForm(form);
  return parsed.ok === false ? parsed.problems : [];
}

describe("parseRebalancePlanForm", () => {
  it("turns the editor text into the host's request", () => {
    const parsed = parseRebalancePlanForm(filled);

    expect(parsed).toEqual({
      ok: true,
      request: {
        parentScopeId: "paper-1",
        currency: "USD",
        settledCash: 25000,
        buyingPower: null,
        sleeves: [
          { sleeveId: "momentum", capital: 100000, targets: [{ symbol: "AAPL", weight: 0.5 }, { symbol: "MSFT", weight: 0.3 }] },
          { sleeveId: "value", capital: 50000, targets: [{ symbol: "AAPL", weight: 0.4 }, { symbol: "XOM", weight: 0.2 }] }
        ],
        holdings: [{ symbol: "AAPL", quantity: 300 }, { symbol: "MSFT", quantity: 100 }],
        prices: [{ symbol: "AAPL", price: 200 }, { symbol: "MSFT", price: 400 }, { symbol: "XOM", price: 100 }],
        workingOrders: [{ orderId: "ord-1", symbol: "AAPL", side: "Buy", remainingQuantity: 20, limitPrice: 190 }],
        policy: {
          maximumSymbolWeight: null, minimumTradeNotional: null, costBasisPoints: null, turnoverBudget: null,
          allowShort: false, countSaleProceeds: false, untargetedHoldings: "Leave"
        }
      }
    });
  });

  it("sends unknown cash as null, never as zero", () => {
    const parsed = parseRebalancePlanForm({ ...filled, settledCash: "  " });

    expect(parsed.ok && parsed.request.settledCash).toBeNull();
  });

  it("keeps a typed zero as zero", () => {
    const parsed = parseRebalancePlanForm({ ...filled, settledCash: "0" });

    expect(parsed.ok && parsed.request.settledCash).toBe(0);
  });

  it("leaves a price out when none is typed", () => {
    const parsed = parseRebalancePlanForm({ ...filled, holdings: "AAPL, 300," });

    expect(parsed.ok && parsed.request.prices).toEqual([]);
    expect(parsed.ok && parsed.request.holdings).toEqual([{ symbol: "AAPL", quantity: 300 }]);
  });

  it("converts percentage limits to fractions and carries the policy switches", () => {
    const parsed = parseRebalancePlanForm({
      ...filled, maximumSymbolWeight: "40%", turnoverBudget: "15", minimumTrade: "500", costBasisPoints: "10",
      allowShort: true, countSaleProceeds: true, sellUntargeted: true
    });

    expect(parsed.ok && parsed.request.policy).toEqual({
      maximumSymbolWeight: 0.4, minimumTradeNotional: 500, costBasisPoints: 10, turnoverBudget: 0.15,
      allowShort: true, countSaleProceeds: true, untargetedHoldings: "Sell"
    });
  });

  it("names the line that cannot be read instead of guessing", () => {
    expect(problemsOf({ ...filled, sleeves: "momentum, lots, AAPL 50%" })[0]).toContain("Sleeves line 1");
    expect(problemsOf({ ...filled, sleeves: "momentum, 1000, AAPL fifty" })[0]).toContain('"AAPL fifty"');
    expect(problemsOf({ ...filled, holdings: "AAPL, 300, 200\nMSFT, many, 400" })[0]).toContain("Holdings line 2");
    expect(problemsOf({ ...filled, holdings: "AAPL, 300, 0" })[0]).toContain("above zero");
    expect(problemsOf({ ...filled, workingOrders: "ord-1, AAPL, hold, 20" })[0]).toContain("Working orders line 1");
    expect(problemsOf({ ...filled, settledCash: "1e5" })[0]).toContain("Settled cash");
    expect(problemsOf({ ...filled, maximumSymbolWeight: "140" })[0]).toContain("at most 100");
  });

  it("asks for an account and at least one sleeve", () => {
    expect(problemsOf({ ...EMPTY_REBALANCE_PLAN_FORM, account: "paper-1" })).toEqual(["Add at least one sleeve with its capital and targets."]);
    expect(problemsOf({ ...filled, account: "" })).toContain("Name the account or portfolio the sleeves share.");
  });
});

describe("holdingsFromBlotter", () => {
  const position = (overrides: Partial<ExecutionBlotterPosition>): ExecutionBlotterPosition => ({
    positionKey: "k", symbol: "aapl", underlyingSymbol: "AAPL", productDescription: "", quantity: 300, averageCostBasis: 150,
    marketPrice: 200, marketValue: 60000, unrealisedPnl: 0, realisedPnl: 0, assetClass: "equity", side: "long", ...overrides
  });
  const blotter = (positions: ExecutionBlotterPosition[]): ExecutionBlotterSnapshot => ({
    positions, isBrokerBacked: false, isLive: false, source: "paper", statusMessage: "", asOf: "2026-12-14T15:00:00Z"
  });

  it("takes outright equity rows and counts the rest as left out", () => {
    const loaded = holdingsFromBlotter(blotter([
      position({}),
      position({ symbol: "AAPL261218C00200000", assetClass: "option", quantity: 2, marketPrice: 5 }),
      position({ symbol: "MSFT", quantity: -10, marketPrice: 400 })
    ]));

    expect(loaded).toEqual({ text: "AAPL, 300, 200\nMSFT, -10, 400", taken: 2, skipped: 1 });
  });

  it("leaves the price empty when the blotter has no mark, so the symbol is reported as unpriced", () => {
    const loaded = holdingsFromBlotter(blotter([position({ marketPrice: 0 })]));

    expect(loaded.text).toBe("AAPL, 300,");
    const parsed = parseRebalancePlanForm({ ...EMPTY_REBALANCE_PLAN_FORM, account: "a", sleeves: "s, 1000, AAPL 10%", holdings: loaded.text });
    expect(parsed.ok && parsed.request.prices).toEqual([]);
  });
});
