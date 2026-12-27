import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api";
import { MarginStressPanel, parseDrafts, type ScenarioDraft } from "@/screens/margin-control-center-screen.stress";
import { renderWithRouter } from "@/test/render";
import type { MarginStressAccountResult, MarginStressRun } from "@/types";

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api")>("@/lib/api");
  return { ...actual, runMarginStress: vi.fn(), listMarginStressRuns: vi.fn(), getMarginStressRun: vi.fn(), verifyMarginStressRun: vi.fn() };
});

// Leveraged account: 150,000 of XYZ financed by a 50,000 loan, equity 100,000.
const account = (overrides: Partial<MarginStressAccountResult>): MarginStressAccountResult => ({
  providerId: "ib-flex", accountId: "U1", currency: "USD", coverage: "Complete",
  baselineEquity: 100000, stressedEquity: 70000, equityChange: -30000, equityChangePercent: -30,
  baselineGrossLeverage: 1.5, stressedGrossLeverage: 1.7143,
  baselineModeledMaintenance: 37500, stressedModeledMaintenance: 30000,
  baselineModeledHeadroom: 62500, stressedModeledHeadroom: 40000, modeledBreach: false,
  marginLoan: 50000, horizonFinancingCostAtBaseRate: null, horizonFinancingCostAtStressedRate: null,
  incrementalFinancingCost: null, stressedHeadroomAfterFinancing: null,
  reverseStressStatus: "BreachOnUniformFall", uniformPriceChangeToZeroHeadroomPercent: -55.555556,
  maximumFinancingRatePercentBeforeZeroHeadroom: null, notModeledMarketValue: 0, notModeledPositionCount: 0,
  positions: [{ symbol: "XYZ", treatment: "Linear", baselineMarketValue: 150000, priceChangePercent: -20, stressedMarketValue: 120000, valueChange: -30000, stressedModeledMaintenance: 30000 }],
  warnings: [],
  ...overrides
});

const run: MarginStressRun = {
  runId: "0123456789abcdef0123456789abcdef",
  executedAtUtc: "2026-12-07T06:00:00Z",
  executedBy: "analyst",
  modelId: "meridian-linear-account-stress",
  modelVersion: "1",
  retained: true,
  note: null,
  baselines: [],
  scenarios: [
    {
      scenario: { name: "Equity -20%", equityPriceChangePercent: -20, horizonDays: 30, dayCountBasis: 360 },
      accounts: [account({})],
      currencyTotals: [{ currency: "USD", accountCount: 1, completeCoverageAccountCount: 1, baselineEquity: 100000, stressedEquity: 70000, equityChange: -30000, modeledBreachCount: 0, headroomUnavailableCount: 0 }]
    },
    {
      scenario: { name: "Equity -60%", shortMaintenanceRatePercent: 135.25, equityPriceChangePercent: -60, horizonDays: 30, dayCountBasis: 360 },
      accounts: [account({
        coverage: "Partial", stressedEquity: 10000, equityChange: -90000, equityChangePercent: -90,
        stressedModeledHeadroom: -5000, modeledBreach: true,
        positions: [
          { symbol: "XYZ", treatment: "Linear", baselineMarketValue: 150000, priceChangePercent: -60, stressedMarketValue: 60000, valueChange: -90000, stressedModeledMaintenance: 15000 },
          { symbol: "ZZZ", treatment: "Unvalued", baselineMarketValue: null, priceChangePercent: null, stressedMarketValue: null, valueChange: null, stressedModeledMaintenance: null }
        ],
        warnings: ["1 position(s) have no reported market value; modeled maintenance and headroom are unavailable."]
      })],
      currencyTotals: [{ currency: "USD", accountCount: 1, completeCoverageAccountCount: 0, baselineEquity: 100000, stressedEquity: 10000, equityChange: -90000, modeledBreachCount: 1, headroomUnavailableCount: 0 }]
    }
  ],
  methodology: ["Price shock: each linear position's market value is multiplied by (1 + change)."],
  limitations: ["Options are not revalued."],
  authorityNote: "Hypothetical results from a simplified Meridian model."
};

describe("MarginStressPanel", () => {
  beforeEach(() => {
    vi.mocked(api.listMarginStressRuns).mockResolvedValue([]);
    vi.mocked(api.runMarginStress).mockResolvedValue(run);
  });

  it("sends the edited scenarios with blank optional fields left out, and shows the modeled comparison", async () => {
    const user = userEvent.setup();
    const { container } = renderWithRouter(<MarginStressPanel />);
    expect(await screen.findByText("No stress runs are retained yet.")).toBeInTheDocument();

    await user.type(screen.getAllByLabelText("Short maintenance %")[0], "150");
    await user.click(screen.getByLabelText("Retain this run"));
    await user.click(screen.getByRole("button", { name: "Run scenarios" }));

    await waitFor(() => expect(api.runMarginStress).toHaveBeenCalledTimes(1));
    const request = vi.mocked(api.runMarginStress).mock.calls[0][0];
    expect(request.retain).toBe(true);
    expect(request.scenarios[0]).toMatchObject({ name: "Equity -20%", equityPriceChangePercent: -20, baseFinancingRatePercent: null, stressedFinancingRatePercent: null, longMaintenanceRatePercent: null, shortMaintenanceRatePercent: 150 });
    expect(request.scenarios[1]).toMatchObject({ baseFinancingRatePercent: 5, stressedFinancingRatePercent: 7.5, horizonDays: 30, dayCountBasis: 360 });

    const table = await screen.findByRole("table", { name: "Stress results by scenario and account" });
    const rows = within(table).getAllByRole("row");
    const mild = rows.find((row) => row.textContent?.includes("Equity -20%"));
    expect(mild).toHaveTextContent("$70,000.00");
    expect(mild).toHaveTextContent("-55.56%");
    const severe = rows.find((row) => row.textContent?.includes("Equity -60%"));
    expect(severe).toHaveTextContent("Below modeled maintenance");
    expect(severe).toHaveTextContent("Partial");
    expect(screen.getByText(/Hypothetical results from a simplified Meridian model/)).toBeInTheDocument();
    expect(screen.getByLabelText("Currency totals for Equity -60%")).toHaveTextContent("1 modeled breach(es), 1 with partial coverage");
    expect((await axe(container)).violations).toHaveLength(0);
  });

  it("drills into positions and keeps an unvalued position unknown rather than zero", async () => {
    const user = userEvent.setup();
    renderWithRouter(<MarginStressPanel />);
    await user.click(await screen.findByRole("button", { name: "Run scenarios" }));
    const table = await screen.findByRole("table", { name: "Stress results by scenario and account" });
    const severe = within(table).getAllByRole("row").find((row) => row.textContent?.includes("Equity -60%"))!;

    await user.click(within(severe).getByRole("button", { name: /ib-flex · U1/ }));

    const positions = screen.getByRole("table", { name: "Position-level stress effects" });
    const zzz = within(positions).getAllByRole("row").find((row) => row.textContent?.includes("ZZZ"));
    expect(zzz).toHaveTextContent("No reported value");
    expect(zzz).toHaveTextContent("Not revalued");
    expect(zzz).not.toHaveTextContent("$0.00");
    expect(screen.getByLabelText("Stress warnings")).toHaveTextContent("no reported market value");
  });

  it("warns when a v1 option uses foreign currency and shows the native mark", async () => {
    const user = userEvent.setup();
    const symbol = "SPY250620P00500000";
    const legacy: MarginStressRun = {
      ...run, modelVersion: "1",
      baselines: [{
        providerId: "ib-flex", accountId: "U1", currency: "USD", asOf: run.executedAtUtc,
        evidencePath: "synthetic", marginRegime: "RegulationT", reportedEquity: 40000, reportedCash: 30000,
        providerMarginLoan: null, providerMaintenanceMargin: null, providerExcessLiquidity: null, fingerprint: "synthetic",
        positions: [{ symbol, quantity: -1, marketValue: -2000, currency: "EUR", treatment: "OptionNotModeled" }]
      }],
      scenarios: [{ ...run.scenarios[0], accounts: [account({ positions: [{
        symbol, treatment: "OptionNotModeled", baselineMarketValue: -2000, priceChangePercent: null,
        stressedMarketValue: null, valueChange: null, stressedModeledMaintenance: 2600
      }] })] }]
    };
    vi.mocked(api.getMarginStressRun).mockResolvedValue(legacy);
    vi.mocked(api.listMarginStressRuns).mockResolvedValue([{
      runId: legacy.runId, executedAtUtc: legacy.executedAtUtc, executedBy: null, modelVersion: "1",
      note: null, scenarioNames: ["Equity -20%"], accountCount: 1, modeledBreachCount: 0
    }]);
    renderWithRouter(<MarginStressPanel />);

    await user.click(await screen.findByRole("button", { name: "Open" }));
    expect(await screen.findByText(/This retained model v1 result includes a foreign-currency option/)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: /ib-flex · U1/ }));
    const positions = screen.getByRole("table", { name: "Position-level stress effects" });
    expect(positions).toHaveTextContent("EUR");
    expect(positions).toHaveTextContent("€2,000.00");
  });

  it("blocks a run whose inputs are not numbers or would take prices below zero", async () => {
    const user = userEvent.setup();
    renderWithRouter(<MarginStressPanel />);
    const scenario = await screen.findByRole("group", { name: "Scenario 1" });

    await user.clear(within(scenario).getByLabelText("Price change %"));
    await user.type(within(scenario).getByLabelText("Price change %"), "-120");
    await user.type(within(scenario).getByLabelText("Symbol overrides"), "XYZ");

    expect(screen.getByRole("button", { name: "Run scenarios" })).toBeDisabled();
    const problems = screen.getByRole("list", { name: "Scenario input problems" });
    expect(problems).toHaveTextContent("cannot fall 100% or more");
    expect(problems).toHaveTextContent('symbol override "XYZ"');
    expect(api.runMarginStress).not.toHaveBeenCalled();
  });

  it("opens and verifies a retained run, showing drift in the evidence", async () => {
    const user = userEvent.setup();
    vi.mocked(api.listMarginStressRuns).mockResolvedValue([
      { runId: run.runId, executedAtUtc: run.executedAtUtc, executedBy: "analyst", modelVersion: "1", note: "Quarter-end check", scenarioNames: ["Equity -20%", "Equity -60%"], accountCount: 1, modeledBreachCount: 1 }
    ]);
    vi.mocked(api.getMarginStressRun).mockResolvedValue(run);
    vi.mocked(api.verifyMarginStressRun).mockResolvedValue({
      runId: run.runId, retainedModelVersion: "1", currentModelVersion: "1", reproductionStatus: "Reproduced", differences: [],
      baselineDrift: [{ providerId: "ib-flex", accountId: "U1", status: "Changed", retainedFingerprint: "a", currentFingerprint: "b", retainedAsOf: "2026-12-04T21:00:00Z", currentAsOf: "2026-12-05T21:00:00Z" }]
    });
    renderWithRouter(<MarginStressPanel />);

    await user.click(await screen.findByRole("button", { name: "Open" }));
    expect(await screen.findByRole("table", { name: "Stress results by scenario and account" })).toBeInTheDocument();
    expect(api.getMarginStressRun).toHaveBeenCalledWith(run.runId, expect.objectContaining({ signal: expect.any(AbortSignal) }));
    await user.click(screen.getByText("Scenario assumptions used in this run"));
    expect(screen.getByLabelText("Assumptions for Equity -60%")).toHaveTextContent("Short maintenance 135.25%");
    expect(screen.getByLabelText("Assumptions for Equity -20%")).toHaveTextContent("Short maintenance uses account regime default, if available");

    await user.click(screen.getByRole("button", { name: "Verify" }));
    const verification = await screen.findByLabelText("Stress run verification");
    expect(verification).toHaveTextContent("Reproduced");
    expect(verification).toHaveTextContent("evidence has changed since the run");
  });
});

describe("parseDrafts", () => {
  const base: ScenarioDraft = { key: 1, name: "S", priceChange: "-10", symbolShocks: "", longMaintenance: "", shortMaintenance: "", baseRate: "", stressedRate: "", horizonDays: "30", basis: "360" };

  it("parses overrides and keeps blank rates null", () => {
    const { scenarios, errors } = parseDrafts([{ ...base, symbolShocks: "xyz=-35, ABC = -10", longMaintenance: "30", basis: "365" }]);
    expect(errors).toEqual([]);
    expect(scenarios[0]).toMatchObject({
      symbolShocks: [{ symbol: "XYZ", priceChangePercent: -35 }, { symbol: "ABC", priceChangePercent: -10 }],
      longMaintenanceRatePercent: 30, baseFinancingRatePercent: null, dayCountBasis: 365
    });
  });

  it.each([["", null], ["0", 0], ["500", 500]])("preserves short override %s", (text, expected) => {
    const { errors, scenarios } = parseDrafts([{ ...base, shortMaintenance: String(text) }]);
    expect(errors).toEqual([]);
    expect(scenarios[0].shortMaintenanceRatePercent).toBe(expected);
  });

  it.each(["-0.01", "500.01"])("rejects a short maintenance rate outside the model bounds (%s)", (rate) => {
    expect(parseDrafts([{ ...base, shortMaintenance: rate }]).errors).toContain("S: short maintenance must be between 0% and 500%.");
  });

  it("requires a name, a price change and a whole-day horizon", () => {
    const { errors } = parseDrafts([{ ...base, name: " ", priceChange: "", horizonDays: "2.5" }]);
    expect(errors).toEqual(expect.arrayContaining([
      "Scenario 1 needs a name.",
      "Scenario 1: price change is required.",
      "Scenario 1: horizon days must be a whole number of at least 1."
    ]));
  });
});
