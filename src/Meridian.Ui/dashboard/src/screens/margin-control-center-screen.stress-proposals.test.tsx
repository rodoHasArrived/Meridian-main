import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api";
import { MarginStressPanel } from "@/screens/margin-control-center-screen.stress";
import { cureLabel, parseProposals, proposalDraft, adjustmentDraft } from "@/screens/margin-control-center-screen.stress-proposals";
import { renderWithRouter } from "@/test/render";
import type { MarginStressAccountResult, MarginStressRun } from "@/types";

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api")>("@/lib/api");
  return { ...actual, runMarginStress: vi.fn(), listMarginStressRuns: vi.fn(), getMarginStressRun: vi.fn(), verifyMarginStressRun: vi.fn() };
});

// Synthetic leveraged account: 150,000 of XYZ on a 50,000 loan, equity 100,000, stressed -60%.
const current = (overrides: Partial<MarginStressAccountResult> = {}): MarginStressAccountResult => ({
  providerId: "ib-flex", accountId: "U1", currency: "USD", coverage: "Complete",
  baselineEquity: 100000, stressedEquity: 10000, equityChange: -90000, equityChangePercent: -90,
  baselineGrossLeverage: 1.5, stressedGrossLeverage: 6,
  baselineModeledMaintenance: 37500, stressedModeledMaintenance: 15000,
  baselineModeledHeadroom: 62500, stressedModeledHeadroom: -5000, modeledBreach: true,
  marginLoan: 50000, horizonFinancingCostAtBaseRate: null, horizonFinancingCostAtStressedRate: 5000,
  incrementalFinancingCost: null, stressedHeadroomAfterFinancing: -10000,
  reverseStressStatus: "BreachOnUniformFall", uniformPriceChangeToZeroHeadroomPercent: -55.555556,
  maximumFinancingRatePercentBeforeZeroHeadroom: null, notModeledMarketValue: 0, notModeledPositionCount: 0,
  positions: [], warnings: [],
  cure: { basis: "AfterFinancing", headroomDeficit: 10000, cashDepositToRestoreHeadroom: 9090.91, longReductionStatus: "Solved", proRataLongReductionPercent: 8.333334, longValueToSell: 12500.01 },
  ...overrides
});

const scenario = { name: "Equity -60%, 10% financing", equityPriceChangePercent: -60, stressedFinancingRatePercent: 10, horizonDays: 365, dayCountBasis: 365 as const };

const run: MarginStressRun = {
  runId: "0123456789abcdef0123456789abcdef", executedAtUtc: "2026-12-15T10:00:00Z", executedBy: "analyst",
  modelId: "meridian-linear-account-stress", modelVersion: "3", retained: false, note: null, baselines: [],
  scenarios: [{ scenario, accounts: [current()], currencyTotals: [] }],
  methodology: [], limitations: [], authorityNote: "Hypothetical results from a simplified Meridian model.",
  proposals: [{
    proposal: { name: "Deposit 10k", providerId: "ib-flex", accountId: "U1", adjustments: [{ kind: "CashDeposit", amount: 10000 }] },
    sourceFingerprint: "abcdef0123456789abcdef",
    adjustedBaseline: {
      providerId: "ib-flex", accountId: "U1", currency: "USD", asOf: "2026-12-04T21:00:00Z", evidencePath: "synthetic",
      marginRegime: "RegulationT", reportedEquity: 110000, reportedCash: -40000, providerMarginLoan: 40000,
      providerMaintenanceMargin: null, providerExcessLiquidity: null, positions: [], fingerprint: "f"
    },
    appliedAdjustments: ["Deposit 10,000.00 USD; repays 10,000.00 USD of the margin loan."],
    comparisons: [{
      scenarioName: scenario.name,
      proposed: current({ stressedEquity: 20000, stressedModeledHeadroom: 5000, modeledBreach: false, horizonFinancingCostAtStressedRate: 4000, stressedHeadroomAfterFinancing: 1000 }),
      currentModeledBreach: true, proposedModeledBreach: false, stressedEquityChange: 10000, stressedHeadroomChange: 10000,
      headroomAfterFinancingChange: 11000, stressedFinancingCostChange: -1000, uniformMoveToZeroHeadroomChangePoints: -8.888888
    }],
    warnings: ["Provider-reported maintenance and excess liquidity describe the reported account and are cleared on this hypothetical baseline."]
  }]
};

describe("MarginStressPanel proposals", () => {
  beforeEach(() => {
    vi.mocked(api.listMarginStressRuns).mockResolvedValue([]);
    vi.mocked(api.runMarginStress).mockResolvedValue(run);
  });

  it("sends a proposal for the chosen account and compares it with the current outcome", async () => {
    const user = userEvent.setup();
    const { container } = renderWithRouter(<MarginStressPanel accounts={[{ providerId: "ib-flex", accountId: "U1", currency: "USD", symbols: ["XYZ"] }]} />);
    await screen.findByText("No stress runs are retained yet.");

    await user.click(screen.getByRole("button", { name: "Add proposal" }));
    const proposal = screen.getByRole("group", { name: "Proposal 1" });
    await user.clear(within(proposal).getByLabelText("Proposal name"));
    await user.type(within(proposal).getByLabelText("Proposal name"), "Deposit 10k");
    await user.type(within(proposal).getByLabelText(/^Amount/), "10000");
    await user.click(within(proposal).getByRole("button", { name: "Add adjustment" }));
    const second = within(proposal).getByRole("group", { name: "Adjustment 2" });
    await user.selectOptions(within(second).getByLabelText("Adjustment"), "ReducePosition");
    await user.type(within(second).getByLabelText("Symbol"), "xyz");
    await user.type(within(second).getByLabelText("Reduce by %"), "25");
    await user.click(screen.getByRole("button", { name: "Run scenarios" }));

    await waitFor(() => expect(api.runMarginStress).toHaveBeenCalledTimes(1));
    expect(vi.mocked(api.runMarginStress).mock.calls[0][0].proposals).toEqual([{
      name: "Deposit 10k", providerId: "ib-flex", accountId: "U1",
      adjustments: [{ kind: "CashDeposit", amount: 10000 }, { kind: "ReducePosition", symbol: "XYZ", reducePercent: 25 }]
    }]);

    const comparison = await screen.findByRole("table", { name: "Scenario comparison for Deposit 10k" });
    const row = within(comparison).getAllByRole("row")[1];
    expect(row).toHaveTextContent("-$10,000.00 → $1,000.00");
    expect(row).toHaveTextContent("+$11,000.00");
    expect(row).toHaveTextContent("Yes → No");
    expect(row).toHaveTextContent("-$1,000.00");
    expect(row).toHaveTextContent("-8.89 pts");
    expect(screen.getByLabelText("Adjustments in Deposit 10k")).toHaveTextContent("repays 10,000.00 USD of the margin loan");
    expect(row).toHaveTextContent("After horizon financing");
    const results = screen.getByRole("table", { name: "Stress results by scenario and account" });
    expect(results).toHaveTextContent("deposit $9,090.91; or sell 8.333334% of longs ($12,500.01)");
    expect((await axe(container)).violations).toHaveLength(0);
  });

  it("blocks a run while a proposal is incomplete and never sends it", async () => {
    const user = userEvent.setup();
    renderWithRouter(<MarginStressPanel accounts={[{ providerId: "ib-flex", accountId: "U1", currency: "USD", symbols: [] }, { providerId: "ib-flex", accountId: "U2", currency: "EUR", symbols: [] }]} />);
    await user.click(await screen.findByRole("button", { name: "Add proposal" }));

    expect(screen.getByRole("button", { name: "Run scenarios" })).toBeDisabled();
    const problems = screen.getByRole("list", { name: "Scenario input problems" });
    expect(problems).toHaveTextContent("Proposal 1: choose the account it adjusts.");
    expect(problems).toHaveTextContent("Proposal 1, adjustment 1: the amount must be a number.");
    expect(api.runMarginStress).not.toHaveBeenCalled();
  });

  it("disables proposals when no account snapshot is visible", async () => {
    renderWithRouter(<MarginStressPanel />);
    expect(await screen.findByRole("button", { name: "Add proposal" })).toBeDisabled();
  });
});

describe("ProposalResults basis", () => {
  it("falls back to before-financing headroom on both sides and says so when financing was not computed", async () => {
    const noFinancing = { stressedHeadroomAfterFinancing: null, horizonFinancingCostAtStressedRate: null };
    const base = run.proposals![0];
    vi.mocked(api.listMarginStressRuns).mockResolvedValue([]);
    vi.mocked(api.runMarginStress).mockResolvedValue({
      ...run,
      scenarios: [{ ...run.scenarios[0], accounts: [current(noFinancing)] }],
      proposals: [{ ...base, comparisons: [{ ...base.comparisons[0], proposed: current({ ...noFinancing, stressedModeledHeadroom: 5000 }), headroomAfterFinancingChange: null }] }]
    });
    const user = userEvent.setup();
    renderWithRouter(<MarginStressPanel />);
    await user.click(await screen.findByRole("button", { name: "Run scenarios" }));

    const row = within(await screen.findByRole("table", { name: "Scenario comparison for Deposit 10k" })).getAllByRole("row")[1];
    expect(row).toHaveTextContent("-$5,000.00 → $5,000.00");
    expect(row).toHaveTextContent("+$10,000.00");
    expect(row).toHaveTextContent("Before financing (financing not computed)");
  });
});

describe("parseProposals", () => {
  it("rejects zero additions, out-of-range reductions and duplicate names without coercing blanks to zero", () => {
    const account = "ib-flex\u001fU1";
    const { errors } = parseProposals([
      proposalDraft({ name: "A", account, adjustments: [adjustmentDraft({ kind: "AddPosition", symbol: "ABC", amount: "0" })] }),
      proposalDraft({ name: "a", account, adjustments: [adjustmentDraft({ kind: "ReducePosition", symbol: "XYZ", percent: "150" }), adjustmentDraft({ kind: "CashWithdrawal", amount: "" })] })
    ]);
    expect(errors).toEqual(expect.arrayContaining([
      "A, adjustment 1: the market value must not be zero.",
      "a, adjustment 1: the reduction must be above 0% and at most 100%.",
      "a, adjustment 2: the amount must be a number.",
      'Proposal name "a" is used twice.'
    ]));
  });
});

describe("cureLabel", () => {
  it("separates no deficit, unavailable, legacy and unsolvable cures", () => {
    expect(cureLabel(current({ cure: null }))).toBe("Not computed (model before v3)");
    expect(cureLabel(current({ cure: { basis: "Unavailable", headroomDeficit: null, cashDepositToRestoreHeadroom: null, longReductionStatus: "Unavailable", proRataLongReductionPercent: null, longValueToSell: null } }))).not.toContain("$0");
    expect(cureLabel(current({ cure: { basis: "BeforeFinancing", headroomDeficit: 0, cashDepositToRestoreHeadroom: 0, longReductionStatus: "NoDeficit", proRataLongReductionPercent: 0, longValueToSell: 0 } }))).toBe("None needed");
    expect(cureLabel(current({ cure: { basis: "BeforeFinancing", headroomDeficit: 69750, cashDepositToRestoreHeadroom: 69750, longReductionStatus: "ExceedsLongHoldings", proRataLongReductionPercent: null, longValueToSell: null } })))
      .toBe("deposit $69,750.00; selling every long is not enough (before financing)");
    expect(cureLabel(current({ cure: { basis: "AfterFinancing", headroomDeficit: 3750, cashDepositToRestoreHeadroom: 3125, longReductionStatus: "PrecisionUnrepresentable", proRataLongReductionPercent: null, longValueToSell: null } })))
      .toBe("deposit $3,125.00; no sale percentage at six decimals cures exactly");
  });
});
