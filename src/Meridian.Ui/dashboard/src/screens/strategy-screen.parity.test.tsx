import { screen } from "@testing-library/react";
import { afterEach } from "vitest";
import * as api from "@/lib/api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { renderWithRouter } from "@/test/render";
import { StrategyRunParityPanel } from "./strategy-screen.parity";

const report = {
  runId: "paper", baselineRunId: "backtest", inputMode: "bars", status: "not-comparable",
  baselineNetPnlValue: { exactValue: "9007199254740993.125", basis: "NetPnl", availability: "Complete" },
  observedNetPnl: 5000, checks: [], journalRoute: "/trading/orders"
};

afterEach(() => vi.restoreAllMocks());

it("shows only exact monetary evidence without assuming dollars or using a numeric default", async () => {
  vi.spyOn(api, "apiGetJson").mockResolvedValue(report);
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  expect(await screen.findByText(`9,007,199,254,740,993.125 · Currency unavailable / ${VALUE_STATE_LABELS.unavailable}`)).toBeVisible();
  expect(screen.queryByText(/5,000/)).toBeNull();
});

it("withholds comparison evidence and journal links returned for another run", async () => {
  vi.spyOn(api, "apiGetJson").mockResolvedValue({ ...report, runId: "different" });
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  expect(await screen.findByText(/comparison evidence is unavailable/)).toBeVisible();
  expect(screen.queryByRole("link")).toBeNull();
});

it("sets the research slippage assumption beside the cost observed against decision prices", async () => {
  // 50 bp observed on 1 of 2 filled orders against a 20 bp assumption: 30 bp above.
  vi.spyOn(api, "apiGetJson").mockResolvedValue({
    ...report,
    cost: {
      assumptionRunId: "backtest", assumptionSource: "parent-run", assumedSlippageBasisPoints: 20, assumedMarketImpactCoefficient: 0.1,
      filledOrders: 2, measuredOrders: 2, dispatchToFillBasisPoints: 29.94,
      decisionMeasuredOrders: 1, fromDecisionBasisPoints: 50, fromDecisionLessAssumedBasisPoints: 30, status: "above-assumption", explicitSlippageIncluded: true
    }
  });
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  const cost = await screen.findByTestId("parity-cost");
  expect(cost).toHaveTextContent("Observed cost is above the assumption.");
  expect(cost).toHaveTextContent("Assumed slippage (parent run)20.00 bp");
  expect(cost).toHaveTextContent("Observed against decision prices50.00 bp · 1 of 2 filled orders");
  expect(cost).toHaveTextContent("Observed less assumed+30.00 bp");
  expect(cost).toHaveTextContent("Against dispatch quotes only (not compared)29.94 bp · 2 of 2 filled orders");
  expect(cost).toHaveTextContent("size-dependent impact");
  expect(cost).toHaveTextContent("Price cost plus slippage charged as separate cash. Commissions and fees are excluded.");
  expect(cost).toHaveTextContent("This changes no assumption, limit or approval.");
});

it("compares the observed cost with the parent backtest's own cost from its decision prices when retained", async () => {
  // The backtest's next-bar fills cost 120 bp from its decision prices; paper cost 150 bp: 30 bp above the backtest.
  vi.spyOn(api, "apiGetJson").mockResolvedValue({
    ...report,
    cost: {
      assumptionRunId: "backtest", assumptionSource: "parent-run", assumedSlippageBasisPoints: 5, assumedMarketImpactCoefficient: 0.1,
      filledOrders: 2, measuredOrders: 2, dispatchToFillBasisPoints: 10,
      decisionMeasuredOrders: 2, fromDecisionBasisPoints: 150, fromDecisionLessAssumedBasisPoints: 30, status: "above-assumption",
      explicitSlippageIncluded: true, benchmark: "backtest-decision-cost", backtestFromDecisionBasisPoints: 120, backtestMeasuredFills: 2
    }
  });
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  const cost = await screen.findByTestId("parity-cost");
  expect(cost).toHaveTextContent("Observed cost is above the backtest's own cost from its decision prices.");
  expect(cost).toHaveTextContent("Backtest against decision prices120.00 bp · 2 fills");
  expect(cost).toHaveTextContent("Observed less backtest+30.00 bp");
  expect(cost).not.toHaveTextContent("size-dependent impact");
});

it("compares the observed cost with the average slippage the backtest charged when no decision cost is retained", async () => {
  // 5 bp stated, 10 bp charged on 2% bars; paper cost 8 bp: 2 bp below what was charged.
  vi.spyOn(api, "apiGetJson").mockResolvedValue({
    ...report,
    cost: {
      assumptionRunId: "backtest", assumptionSource: "parent-run", assumedSlippageBasisPoints: 5, assumedMarketImpactCoefficient: 0,
      filledOrders: 1, measuredOrders: 1, dispatchToFillBasisPoints: 3,
      decisionMeasuredOrders: 1, fromDecisionBasisPoints: 8, fromDecisionLessAssumedBasisPoints: -2, status: "within-assumption",
      benchmark: "effective-slippage", effectiveSlippageBasisPoints: 10
    }
  });
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  const cost = await screen.findByTestId("parity-cost");
  expect(cost).toHaveTextContent("Observed cost is at or below the average slippage charged.");
  expect(cost).toHaveTextContent("Assumed slippage (parent run)5.00 bp");
  expect(cost).toHaveTextContent("Average slippage charged10.00 bp");
  expect(cost).toHaveTextContent("Observed less average charged");
});

it("keeps an unmeasured observed cost apart from zero and shows no block without an assumption", async () => {
  vi.spyOn(api, "apiGetJson").mockResolvedValue({
    ...report,
    cost: {
      assumptionRunId: "paper", assumptionSource: "run", assumedSlippageBasisPoints: 5, assumedMarketImpactCoefficient: 0,
      filledOrders: 1, measuredOrders: 1, dispatchToFillBasisPoints: 29.94,
      decisionMeasuredOrders: 0, fromDecisionBasisPoints: null, fromDecisionLessAssumedBasisPoints: null, status: "no-observed-cost"
    }
  });
  const first = renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  const cost = await screen.findByTestId("parity-cost");
  expect(cost).toHaveTextContent("No order is measured from a decision price, so nothing is compared.");
  expect(cost).toHaveTextContent(`Observed less assumed${VALUE_STATE_LABELS.unavailable}`);
  expect(cost).toHaveTextContent("Assumed slippage (this run)5.00 bp");
  expect(cost).not.toHaveTextContent("size-dependent impact");
  first.unmount();

  vi.spyOn(api, "apiGetJson").mockResolvedValue(report);
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  expect(await screen.findByText(/not-comparable/)).toBeVisible();
  expect(screen.queryByTestId("parity-cost")).toBeNull();
});

it("shows how fills differ from the parent backtest in timing, price and coverage", async () => {
  vi.spyOn(api, "apiGetJson").mockResolvedValue({
    ...report,
    fills: {
      status: "differences", detail: "", from: "2026-08-03", to: "2026-08-07", matched: 9, backtestOnly: 2, observedOnly: 0, quantityDifferences: 1,
      medianDelaySeconds: 95, largestDelaySeconds: 10_800, priceEffectBasisPoints: 4.2, commissionDifference: 3.5,
      symbols: [{ symbol: "SPY", matched: 9, backtestOnly: 2, observedOnly: 0 }]
    }
  });
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  const fills = await screen.findByTestId("parity-fills");
  expect(fills).toHaveTextContent("Filled orders differ from the parent backtest, 2026-08-03 to 2026-08-07.");
  expect(fills).toHaveTextContent("Orders in both runs9 · 1 with different quantities");
  expect(fills).toHaveTextContent("Only in the backtest / only in this run2 / 0");
  expect(fills).toHaveTextContent("Median fill time against the backtest95 s later");
  expect(fills).toHaveTextContent("Largest time difference3.0 h later");
  expect(fills).toHaveTextContent("Price cost against the backtest+4.20 bp");
  expect(fills).toHaveTextContent("SPY without a counterpart2 backtest / 0 this run");
});
