import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getExecutionAccountSnapshot, getExecutionBlotter } from "@/lib/api/execution-blotter.api";
import { previewWholeUnitAllocation } from "@/lib/api/whole-unit-allocation.api";
import { PortfolioWholeUnitsPanel } from "@/screens/portfolio-whole-units";
import { EMPTY_WHOLE_UNITS_FORM, parseWholeUnitsForm } from "@/screens/portfolio-whole-units.form";
import type { WholeUnitAllocationPlan, WholeUnitAllocationPreviewResult } from "@/types/whole-unit-allocation";

vi.mock("@/lib/api/whole-unit-allocation.api", () => ({ previewWholeUnitAllocation: vi.fn() }));
vi.mock("@/lib/api/execution-blotter.api", () => ({ getExecutionAccountSnapshot: vi.fn(), getExecutionBlotter: vi.fn() }));

function plan(overrides: Partial<WholeUnitAllocationPlan> = {}): WholeUnitAllocationPlan {
  return {
    method: "Optimized", purchaseCash: 990, saleCash: 0, fees: 1, spreadCost: 2, taxes: 3, endingCash: 10, targetCash: 0,
    shortMargin: 0, grossExposure: 0.99, trackingCost: 220, breaches: [],
    lines: [
      { assetId: "A", currentQuantity: 0, tradeQuantity: 3, finalQuantity: 3, targetValue: 800, finalValue: 900, targetWeight: 0.8, finalWeight: 0.9, fee: 1, spreadCost: 2, tax: 3 },
      { assetId: "B", currentQuantity: 2, tradeQuantity: -1, finalQuantity: 1, targetValue: 200, finalValue: 90, targetWeight: 0.2, finalWeight: 0.09, fee: 0, spreadCost: 0, tax: 0 }
    ],
    ...overrides
  };
}

function result(overrides: Partial<WholeUnitAllocationPreviewResult> = {}): WholeUnitAllocationPreviewResult {
  return {
    status: "Optimal", isUsable: true, currency: "USD", portfolioValue: 1000, evaluatedAt: "2026-12-22T21:00:00Z", plan: plan(),
    comparison: [plan({ method: "RoundDown", trackingCost: 440, lines: [], breaches: ["Ending cash 5 is below the required 10."] })],
    diagnostics: [], assumptions: ["This is a proposal."], modelVersion: "whole-unit-allocation-v1", solver: "HiGHS 1.16.1", ...overrides
  };
}

const fill = (label: RegExp, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

function submitValid() {
  fill(/Settled cash to use/, "1,000");
  fill(/Asset table/, "asset, weight, price\nA, 80%, 300\nB, 20%, 90");
  fill(/Prices observed at/, "2026-12-22T15:00");
  fireEvent.click(screen.getByRole("button", { name: "Find quantities" }));
}

beforeEach(() => {
  vi.resetAllMocks();
});

describe("PortfolioWholeUnitsPanel", () => {
  it("posts the table as typed and shows trades beside the simpler methods", async () => {
    vi.mocked(previewWholeUnitAllocation).mockResolvedValue(result());
    const { container } = render(<PortfolioWholeUnitsPanel />);
    submitValid();

    const section = await screen.findByRole("region", { name: "Whole quantities" });
    expect(vi.mocked(previewWholeUnitAllocation).mock.calls[0][0]).toMatchObject({
      currency: "USD", availableCash: 1000, minimumCash: 0, assetTable: "asset, weight, price\nA, 80%, 300\nB, 20%, 90",
      maximumPriceAgeHours: 24, acceptUncheckedPrices: false, allowSales: false, pricesAsOf: "2026-12-22T15:00:00Z"
    });
    const trades = within(section).getByRole("table", { name: "Proposed quantities by asset" });
    expect(within(trades).getByText("Buy 3")).toBeInTheDocument();
    expect(within(trades).getByText("Sell 1")).toBeInTheDocument();
    expect(within(trades).getByText("6.00")).toBeInTheDocument();
    const methods = within(section).getByRole("table", { name: "Methods compared" });
    expect(within(methods).getByText("440.00")).toBeInTheDocument();
    expect(within(methods).getByText("Ending cash 5 is below the required 10.")).toBeInTheDocument();
    expect(within(section).queryByRole("button", { name: /order|submit|trade/i })).not.toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("explains a refusal and proposes nothing", async () => {
    vi.mocked(previewWholeUnitAllocation).mockResolvedValue(result({
      status: "InvalidProblem", isUsable: false, plan: null, comparison: [], diagnostics: ["The price of 'A' is stale."]
    }));
    render(<PortfolioWholeUnitsPanel />);
    submitValid();

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Fix the inputs");
    expect(alert).toHaveTextContent("No quantities are proposed.");
    expect(alert).toHaveTextContent("The price of 'A' is stale.");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("clears the last answer when an input changes", async () => {
    vi.mocked(previewWholeUnitAllocation).mockResolvedValue(result());
    render(<PortfolioWholeUnitsPanel />);
    submitValid();
    await screen.findByRole("region", { name: "Whole quantities" });
    fill(/Cash to keep/, "50");
    expect(screen.queryByRole("region", { name: "Whole quantities" })).not.toBeInTheDocument();
  });

  it("starts from the account without choosing weights", async () => {
    vi.mocked(getExecutionAccountSnapshot).mockResolvedValue({ cash: 2500 } as Awaited<ReturnType<typeof getExecutionAccountSnapshot>>);
    vi.mocked(getExecutionBlotter).mockResolvedValue({
      positions: [
        { symbol: "aapl", assetClass: "Equity", quantity: 5, marketPrice: 200 },
        { symbol: "OPT", assetClass: "Option", quantity: 1, marketPrice: 3 }
      ], isBrokerBacked: false, source: "Paper account"
    } as unknown as Awaited<ReturnType<typeof getExecutionBlotter>>);
    render(<PortfolioWholeUnitsPanel />);
    fireEvent.click(screen.getByRole("button", { name: "Start from the execution account" }));

    await waitFor(() => expect(screen.getByLabelText(/Asset table/)).toHaveValue("asset, weight, price, held\nAAPL, , 200, 5"));
    expect(screen.getByLabelText(/Settled cash to use/)).toHaveValue("2500");
    expect(screen.getByRole("status")).toHaveTextContent("1 other position was left out");
  });
});

describe("parseWholeUnitsForm", () => {
  const valid = { ...EMPTY_WHOLE_UNITS_FORM, availableCash: "1000", assetTable: "asset, weight, price\nA, 1, 10" };

  it("lists every field to fix", () => {
    const parsed = parseWholeUnitsForm({ ...valid, currency: "US", availableCash: "lots", assetTable: " ", maximumPriceAgeHours: "" });
    expect(parsed).toEqual({ ok: false, problems: [
      "Currency must be a three-letter code such as USD.", "Add the asset table: a header line, then one line per asset.",
      "Settled cash must be a number of zero or more.", "Oldest price accepted must be a number of zero or more."
    ] });
  });

  it("refuses a decimal comma instead of reading it as thousands", () => {
    expect(parseWholeUnitsForm({ ...valid, availableCash: "1000,50" })).toMatchObject({ ok: false });
    expect(parseWholeUnitsForm({ ...valid, availableCash: "1,000.50" })).toMatchObject({ ok: true, request: { availableCash: 1000.5 } });
  });

  it("sends short limits as fractions, and nothing about sales unless sales are allowed", () => {
    const shorts = { ...valid, saleProceedsFundPurchases: true, allowShortPositions: true, shortMarginPercent: "150%", grossExposurePercent: "130" };
    expect(parseWholeUnitsForm({ ...shorts, allowSales: true })).toMatchObject({
      ok: true, request: { saleProceedsFundPurchases: true, allowShortPositions: true, shortMarginRate: 1.5, maximumGrossExposure: 1.3 }
    });
    expect(parseWholeUnitsForm(shorts)).toMatchObject({
      ok: true, request: { saleProceedsFundPurchases: false, allowShortPositions: false, shortMarginRate: null, maximumGrossExposure: null }
    });
  });
});
