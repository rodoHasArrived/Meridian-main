import { screen, within } from "@testing-library/react";
import { afterEach } from "vitest";
import * as api from "@/lib/api";
import { renderWithRouter } from "@/test/render";
import { StrategyRunParityPanel } from "./strategy-screen.parity";
import { buildParityCostWaterfall, type ParityGapAttribution } from "./strategy-screen.parity-waterfall.view-model";

const report = {
  runId: "paper", baselineRunId: "backtest", inputMode: "bars", status: "not-comparable",
  checks: [], journalRoute: "/trading/orders"
};
const bands = { absoluteGapTolerance: 0.01, relativeGapToleranceBasisPoints: 0, timingToleranceSeconds: 60, maxUnmatchedFills: 0, maxQuantityDifferences: 0 };
// Timing 5.00, charges 1.50, the 2 more bought 201.00, a missed QQQ buy -1,001.00, an extra IWM sale -150.00.
const gap: ParityGapAttribution = {
  status: "attributed", detail: "From 2026-05-01 to 2026-05-31 …", observedSource: "execution-journal",
  from: "2026-05-01", to: "2026-05-31", backtestNetCash: -2002, observedNetCash: -1058.5, totalGap: -943.5,
  components: { price: 0, timing: 5, slippage: null, commissionAndFees: 1.5, quantity: 201, missedFills: -1001, extraFills: -150 },
  observedExplicitSlippage: 2, matched: 1, missed: 1, extra: 1, quantityDifferences: 1, delayed: 1,
  symbols: [{ symbol: "QQQ", gap: -1001, matched: 0, missed: 1, extra: 0, quantityDifferences: 0 }],
  buckets: [
    { bucket: "on-time", orders: 0, gap: 0 },
    { bucket: "quantity-difference", orders: 1, gap: 207.5,
      components: { price: 0, timing: 5, slippage: null, commissionAndFees: 1.5, quantity: 201, missedFills: 0, extraFills: 0 } },
    { bucket: "missed", orders: 1, gap: -1001 }
  ],
  unknownComponents: [],
  positionDifferences: ["IWM", "QQQ", "SPY"]
};

afterEach(() => vi.restoreAllMocks());

it("bridges from no gap through price, slippage, charges, timing and missed fills to the server's total", () => {
  const waterfall = buildParityCostWaterfall(gap)!;

  expect(waterfall.steps.map((step) => step.key)).toEqual(
    ["price", "slippage", "commissionAndFees", "timing", "missedFills", "extraFills", "quantity", "total"]);
  expect(waterfall.steps.find((step) => step.key === "slippage")).toMatchObject({ amount: null, kind: "in-price" });
  expect(waterfall.steps.find((step) => step.key === "timing")).toMatchObject({ start: 1.5, end: 6.5, kind: "cost" });
  expect(waterfall.steps.find((step) => step.key === "missedFills")).toMatchObject({ kind: "saving" });
  expect(waterfall.steps.at(-1)).toMatchObject({ amount: -943.5, start: 0, end: -943.5, kind: "total" });
  expect(waterfall.low).toBe(-1144.5);
  expect(waterfall.high).toBe(6.5);
});

it("draws nothing for an unassessed or missing attribution", () => {
  expect(buildParityCostWaterfall(null)).toBeNull();
  expect(buildParityCostWaterfall({ ...gap, status: "unassessed", components: null, totalGap: null })).toBeNull();
});

it("renders the cost waterfall with exact signed amounts, the banded verdict and slippage inside price", async () => {
  vi.spyOn(api, "apiGetJson").mockResolvedValue({
    ...report, gap,
    banded: { status: "outside-tolerance", detail: "Outside tolerance: the gap of -943.50 is beyond the 0.01 allowed.", bands, totalGap: -943.5, allowedGap: 0.01 }
  });
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);

  const panel = await screen.findByTestId("parity-gap");
  expect(within(panel).getByTestId("parity-banded")).toHaveTextContent("Outside the configured tolerance bands: Outside tolerance: the gap of -943.50");
  expect(within(panel).getByTestId("parity-gap-step-timing")).toHaveTextContent("Timing+5.00");
  expect(within(panel).getByTestId("parity-gap-step-missedFills")).toHaveTextContent("Missed fills-1,001.00");
  expect(within(panel).getByTestId("parity-gap-step-slippage")).toHaveTextContent("SlippageIn price");
  expect(within(panel).getByTestId("parity-gap-step-slippage")).toHaveAttribute("title", expect.stringContaining("keeps its modelled slippage in its fill prices"));
  expect(within(panel).getByTestId("parity-gap-step-total")).toHaveTextContent("Gap to the backtest-943.50");
  expect(panel).toHaveTextContent("Slippage this run paid as cash (inside the price comparison)2.00");
  expect(panel).toHaveTextContent("Read from execution journal fill reports.");
  expect(panel).toHaveTextContent("This changes no assumption, limit or approval.");
  // Each group of orders carries its own split; a group from an older host without one reads as unavailable.
  const buckets = within(panel).getByTestId("parity-gap-buckets");
  expect(within(buckets).queryByRole("row", { name: "Paired, on time" })).toBeNull();
  expect(within(buckets).getByRole("row", { name: "Paired, different quantity" })).toHaveTextContent("Paired, different quantity1+5.00+1.50+207.50");
  expect(within(buckets).getByRole("row", { name: "Only in the backtest" })).toHaveTextContent("Only in the backtest1");
  expect(within(panel).getByTestId("parity-gap-positions")).toHaveTextContent("different quantities of IWM, QQQ, SPY");
  expect(within(panel).queryByTestId("parity-gap-excluded")).toBeNull();
});

it("names symbols left out because they settle variation margin", async () => {
  vi.spyOn(api, "apiGetJson").mockResolvedValue({
    ...report, gap: { ...gap, status: "partial", positionDifferences: [], excludedSymbols: ["ES"], unknownComponents: ["observed cash"] }
  });
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  const panel = await screen.findByTestId("parity-gap");
  expect(within(panel).getByTestId("parity-gap-excluded")).toHaveTextContent("Left out of every figure: ES, settled by variation margin");
  expect(within(panel).queryByTestId("parity-gap-positions")).toBeNull();
});

it("names charges that are not retained and shows only the detail when nothing is attributed", async () => {
  vi.spyOn(api, "apiGetJson").mockResolvedValue({
    ...report,
    gap: { ...gap, status: "partial", observedSource: "run-fill", unknownComponents: ["observed fees", "observed slippage"] }
  });
  const view = renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  const partial = await screen.findByTestId("parity-gap");
  expect(partial).toHaveTextContent("Some charges are not retained");
  expect(within(partial).getByTestId("parity-gap-unknown")).toHaveTextContent("Not retained, so left out: observed fees, observed slippage.");
  view.unmount();

  vi.spyOn(api, "apiGetJson").mockResolvedValue({
    ...report, gap: { status: "unassessed", detail: "Neither run filled an order on the dates both cover." }
  });
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  const unassessed = await screen.findByTestId("parity-gap");
  expect(within(unassessed).getByRole("status")).toHaveTextContent("Neither run filled an order");
  expect(within(unassessed).queryByTestId("parity-gap-step-total")).toBeNull();
});

it("leaves the panel unchanged when the host does not return an attribution", async () => {
  vi.spyOn(api, "apiGetJson").mockResolvedValue(report);
  renderWithRouter(<StrategyRunParityPanel runId="paper" accountId="a" />);
  expect(await screen.findByText(/not-comparable/)).toBeVisible();
  expect(screen.queryByTestId("parity-gap")).toBeNull();
});
