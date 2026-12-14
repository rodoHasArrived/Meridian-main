import { act, fireEvent, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { AssetMarketValuation } from "./asset-market-valuation";
import { getAssetMarketValuation, getRetainedAssetMarketValuation, listRetainedAssetMarketValuations, retainAssetMarketValuation } from "@/lib/api/asset-market-valuation.api";
import { bondValuationFixture, bondValuationQuery, retainedBondValuationFixture, marketValuationFixture, marketValuationQuery } from "@/test/asset-market-valuation-fixture";
import type { AssetPositionMarketValuation } from "@/types/asset-market-valuation";
vi.mock("@/lib/api/asset-market-valuation.api", () => ({ getAssetMarketValuation: vi.fn(), getRetainedAssetMarketValuation: vi.fn(), listRetainedAssetMarketValuations: vi.fn(), retainAssetMarketValuation: vi.fn() }));
beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getAssetMarketValuation).mockResolvedValue(marketValuationFixture);
});
const component = (query = marketValuationQuery) => (
  <AssetMarketValuation securityId="sec-aapl" query={query} currency="USD" />
);
it("shows server amounts, explicit comparison basis and source evidence", async () => {
  const { container } = render(component());
  expect(await screen.findByText("1,406.00")).toBeInTheDocument();
  expect(screen.getByText("171.50")).toBeInTheDocument();
  expect(screen.getByText(/mark-to-carrying comparison/)).toBeInTheDocument();
  await userEvent.click(screen.getByText("Valuation calculation and source evidence"));
  expect(screen.getByText("receipt-1")).toBeVisible();
  expect((await axe(container)).violations).toHaveLength(0);
});
it("keeps partial results and metric-specific blockers separate from zero", async () => {
  vi.mocked(getAssetMarketValuation).mockResolvedValue({
    ...marketValuationFixture,
    status: "Partial",
    unrealizedPnl: null,
    blockers: [
      { metric: "UnrealizedPnl", code: "CarryingBasisUnknown", reason: "The accrued-interest basis is unavailable." }
    ]
  });
  render(component());
  expect(await screen.findByText("1,406.00")).toBeInTheDocument();
  expect(screen.getByText("Unavailable")).toBeInTheDocument();
  expect(screen.getByRole("list", { name: "Valuation blockers" })).toHaveTextContent("accrued-interest basis");
});
it("clears amounts on scope changes and ignores delayed prior-state responses", async () => {
  let finish!: (value: AssetPositionMarketValuation) => void;
  vi.mocked(getAssetMarketValuation).mockReturnValueOnce(
    new Promise((resolve) => {
      finish = resolve;
    })
  );
  const result = render(component());
  vi.mocked(getAssetMarketValuation).mockResolvedValue({
    ...marketValuationFixture,
    economicStateId: "state-2",
    marketValue: "2000.00"
  });
  result.rerender(component({ ...marketValuationQuery, economicStateId: "state-2" }));
  expect(await screen.findByText("2,000.00")).toBeInTheDocument();
  await act(async () => finish(marketValuationFixture));
  expect(screen.queryByText("1,406.00")).not.toBeInTheDocument();
});
it("recovers from a failed request without showing stale amounts", async () => {
  vi.mocked(getAssetMarketValuation).mockRejectedValueOnce(new Error("offline"));
  render(component());
  expect(await screen.findByRole("alert")).toHaveTextContent("Amounts are withheld");
  await userEvent.click(screen.getByRole("button", { name: "Retry valuation" }));
  expect(await screen.findByText("1,406.00")).toBeInTheDocument();
});

it("requires explicit valuation settlement and explains the independently worked USD bond comparison", async () => {
  vi.mocked(getAssetMarketValuation).mockResolvedValue(bondValuationFixture);
  const { container } = render(<AssetMarketValuation securityId="sec-aapl" query={{ ...bondValuationQuery, settlementDate: undefined }} currency="USD" supportsBondExplanation />);
  expect(getAssetMarketValuation).not.toHaveBeenCalled();
  expect(screen.getByText(/Choose a valuation settlement date to calculate/)).toBeVisible();
  fireEvent.change(screen.getByLabelText("Valuation settlement date"), { target: { value: "2026-04-01" } });
  expect(await screen.findByText("980,000.00")).toBeVisible();
  expect(screen.getAllByText("15,000.00")).toHaveLength(2);
  for (const expected of ["995,000.00", "970,000.00", "985,000.00", "10,000.00"]) expect(screen.getByText(expected)).toBeVisible();
  expect(screen.queryByText("25,000.00")).not.toBeInTheDocument();
  expect(screen.getByText("Market-over-book difference · USD")).toBeVisible();
  expect(getAssetMarketValuation).toHaveBeenCalledWith("sec-aapl", expect.objectContaining({ settlementDate: "2026-04-01", valuationDate: "2026-04-01" }), "USD", expect.anything());
  await userEvent.click(screen.getByText("Valuation calculation and source evidence"));
  expect(screen.getByText("30E/360 · Level")).toBeVisible();
  expect(screen.getByText("Observation revision").parentElement).toHaveTextContent("Unavailable");
  expect(screen.getByRole("list", { name: "Accounting contribution evidence" })).toHaveTextContent("Bond accrued interest");
  expect((await axe(container)).violations).toHaveLength(0);
});

it("keeps missing principal carrying unavailable while measured accrued carrying zero remains visible", async () => {
  vi.mocked(getAssetMarketValuation).mockResolvedValue({ ...bondValuationFixture, status: "Partial", carryingAmount: null, unrealizedPnl: null,
    bondExplanation: { ...bondValuationFixture.bondExplanation!, principalCarryingAmount: null, accruedInterestCarryingAmount: "0.00", comparableCarryingValue: null, marketOverBookDifference: null },
    blockers: [{ code: "PrincipalBalanceMissing", reason: "Retain compatible posted principal evidence for this account and book.", metric: "UnrealizedPnl" }] });
  render(<AssetMarketValuation securityId="sec-aapl" query={bondValuationQuery} currency="USD" supportsBondExplanation />);
  expect(await screen.findByText("0.00")).toBeVisible();
  expect(screen.getAllByText("Unavailable").length).toBeGreaterThanOrEqual(3);
  expect(screen.getByRole("list", { name: "Valuation blockers" })).toHaveTextContent("Retain compatible posted principal evidence");
  expect(screen.queryByText("10,000.00")).not.toBeInTheDocument();
});

it("retains and reopens the original calculation after a later price correction", async () => {
  vi.mocked(getAssetMarketValuation).mockResolvedValue(bondValuationFixture);
  vi.mocked(retainAssetMarketValuation).mockResolvedValue(retainedBondValuationFixture);
  vi.mocked(getRetainedAssetMarketValuation).mockResolvedValue(retainedBondValuationFixture);
  render(<AssetMarketValuation securityId="sec-aapl" query={bondValuationQuery} currency="USD" supportsBondExplanation />);
  expect(await screen.findByText("10,000.00")).toBeVisible();
  await userEvent.click(screen.getByRole("button", { name: "Retain calculation" }));
  expect(await screen.findByText(/Retained calculation saved/)).toBeVisible();
  expect(retainAssetMarketValuation).toHaveBeenCalledWith("sec-aapl", { ...bondValuationQuery, selectionReceiptId: "receipt-1" }, "a".repeat(64), expect.anything());
  vi.mocked(getAssetMarketValuation).mockResolvedValue({ ...bondValuationFixture, price: "99.00", marketValue: "1005000.00", unrealizedPnl: "20000.00", calculationId: "c".repeat(64), selectionReceiptId: "receipt-2", observedAsOf: "2026-04-01T17:00:00Z", knowledgeAsOf: "2026-04-01T19:00:00Z",
    bondExplanation: { ...bondValuationFixture.bondExplanation!, cleanMarketValue: "990000.00", dirtyMarketValue: "1005000.00", marketOverBookDifference: "20000.00" } });
  await userEvent.click(screen.getByRole("button", { name: "Recalculate from current inputs" }));
  expect(await screen.findByText("20,000.00")).toBeVisible();
  expect(screen.queryByText(/Retained calculation saved/)).not.toBeInTheDocument();
  await userEvent.click(screen.getByRole("button", { name: `Reopen valuation ${"a".repeat(64)}` }));
  expect(await screen.findByText("10,000.00")).toBeVisible();
  expect(screen.queryByText("20,000.00")).not.toBeInTheDocument();
  expect(screen.getByText(/Showing the original retained result/)).toBeVisible();
  expect(getRetainedAssetMarketValuation).toHaveBeenCalledWith("sec-aapl", bondValuationQuery, "a".repeat(64), expect.anything());
  await userEvent.click(screen.getByRole("button", { name: "Recalculate from current inputs" }));
  expect(await screen.findByText("20,000.00")).toBeVisible();
  expect(screen.queryByText(/Showing the original retained result/)).not.toBeInTheDocument();
});

it("labels each retained currency without creating a nominal combined total", async () => {
  vi.mocked(getAssetMarketValuation).mockResolvedValue(bondValuationFixture);
  vi.mocked(listRetainedAssetMarketValuations).mockResolvedValue([retainedBondValuationFixture,
    { ...retainedBondValuationFixture, calculationId: "c".repeat(64), result: { ...bondValuationFixture, currency: "EUR", calculationId: "c".repeat(64) } }]);
  render(<AssetMarketValuation securityId="sec-aapl" query={bondValuationQuery} currency="USD" supportsBondExplanation />);
  await userEvent.click(screen.getByRole("button", { name: "Load retained valuations" }));
  const history = await screen.findByRole("list", { name: "Retained valuations" });
  expect(history).toHaveTextContent("USD"); expect(history).toHaveTextContent("EUR");
  expect(within(history).queryByText(/total/i)).not.toBeInTheDocument();
  expect(screen.queryByText("1,990,000.00")).not.toBeInTheDocument();
});
