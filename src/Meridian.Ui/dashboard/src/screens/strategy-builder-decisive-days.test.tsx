import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  getStrategyBuilderCatalog,
  getStrategyBuilderDefinitions,
  getStrategyBuilderDividends,
  getStrategyBuilderExamples,
  getStrategyBuilderSavedScans,
  runStrategyBuilderDecisiveDays,
  runStrategyBuilderProviderSensitivity,
  validateStrategyBuilderDefinition
} from "@/lib/api";
import type {
  StrategyBuilderDecisiveDaysResponse,
  StrategyBuilderProviderComparison,
  StrategyBuilderProviderSensitivityResponse,
  StrategyDefinition
} from "@/types";
import { DisputedDaysResults } from "./strategy-builder-decisive-days";
import { STUDY_RUNNING_STATUS } from "./strategy-builder-screen.copy";
import { StrategyBuilderScreen } from "./strategy-builder-screen";

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/strategy-builder.api")>("@/lib/api/strategy-builder.api");
  return { ...Object.fromEntries(Object.keys(actual).map((name) => [name, vi.fn()])), searchSecurities: vi.fn() };
});

const validation = { isRunnable: true, diagnostics: [] };

const found: StrategyBuilderDecisiveDaysResponse = {
  validation, priceToleranceBasisPoints: 10, baseSource: "ALPHA", otherSource: "BETA",
  disputedDays: 3, sharedDays: 30, oneSidedDays: 0, baseNetPnl: -260, otherNetPnl: 2080, totalDifference: 2340,
  days: [
    { date: "2021-03-29", prices: [{ alias: "X", symbol: "DIP", baseClose: 96, otherClose: 94, differenceBasisPoints: 210.53 }], netPnl: 1820, effect: 2080, agreement: "DifferentTrades", netPnlSignDiffers: true },
    { date: "2021-03-15", prices: [{ alias: "X", symbol: "DIP", baseClose: 94, otherClose: 96, differenceBasisPoints: 210.53 }], netPnl: -259.996, effect: 0.004, agreement: "Identical", netPnlSignDiffers: false },
    { date: "2021-03-16", prices: [{ alias: "X", symbol: "DIP", baseClose: 95, otherClose: 96, differenceBasisPoints: 104.71 }], error: "The backtest could not run: disk" }
  ],
  allDaysEffect: 2330, allDaysAgreement: "DifferentTrades", sumOfDayEffects: 2080.004, actingTogether: 249.996, outsideDisputedDays: 10,
  warnings: ["1 of 3 single-day runs failed."]
};

const pair = (second: string): StrategyBuilderProviderComparison => ({
  first: "ALPHA", second, agreement: "DifferentTrades", sharedEntries: 0, onlyInFirst: 0, onlyInSecond: 0, exitDifferences: 1,
  netPnlDifference: 2340, totalReturnDifference: 0.0234, netPnlSignDiffers: true, entryDifferences: [],
  prices: [{ alias: "X", symbol: "DIP", sharedDays: 30, disputedDays: second === "DELTA" ? 0 : 3, onlyInFirst: 0, onlyInSecond: 0 }]
});
const comparison: StrategyBuilderProviderSensitivityResponse = {
  validation, priceToleranceBasisPoints: 10, storedSources: ["ALPHA", "BETA", "DELTA", "GAMMA"], runs: [],
  comparisons: [pair("BETA"), pair("GAMMA"), pair("DELTA")]
};

const definition: StrategyDefinition = {
  name: "Dip", description: "", version: "1", instruments: [{ alias: "X", symbol: "DIP", constants: {} }], parameters: {}, series: [],
  baseAllocations: [{ instrument: "X", weight: 0.5 }], rules: [], rebalances: [], halts: [],
  data: { maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: false }, maxOpenTrades: 1, allowShort: false
};

describe("DisputedDaysResults", () => {
  it("lists the largest effect first, keeps the exact effect and shows a failed day as unknown", async () => {
    const { container } = render(<DisputedDaysResults result={found} stale={false} />);

    expect(screen.getByText("Starting from ALPHA: 1 of 3 disputed days changed the trades or the result. 1 day could not be tested.")).toBeVisible();
    expect(screen.getByText("This shows which prices the result depends on. It does not show which source is right.")).toBeVisible();
    const rows = within(screen.getByRole("table", { name: "Effect of each disputed day, starting from ALPHA" })).getAllByRole("row").slice(1);
    expect(rows.map((row) => within(row).getByRole("rowheader").textContent)).toEqual(["2021-03-29", "2021-03-15", "2021-03-16"]);
    expect(rows[0]).toHaveTextContent("DIP: ALPHA 96.00, BETA 94.00, 210.53 bpDifferent trades+1,820.00+2,080.00Yes");
    expect(rows[1]).toHaveTextContent("No material change-259.996+0.004No");
    expect(rows[2]).toHaveTextContent("Not tested: The backtest could not run: diskNot availableNot availableNot available");

    const parts = within(screen.getByRole("table", { name: "Where the difference between ALPHA and BETA comes from" }));
    expect(parts.getByRole("row", { name: /Not separated, includes failed days \+249\.996/ })).toBeVisible();
    expect(parts.getByRole("row", { name: /BETA less ALPHA \+2,340\.00/ })).toBeVisible();
    expect(container).not.toHaveTextContent(/decisive/i);
    expect((await axe(container)).violations).toEqual([]);
  });

  it("shows a refusal's reason and no figures", () => {
    const error = "118 days are disputed at 10 bp. At most 30 can be tested. At 42.17 bp, 30 or fewer remain.";
    render(<DisputedDaysResults stale={false} result={{ validation, priceToleranceBasisPoints: 10, disputedDays: 118, toleranceForLimit: 42.17, error }} />);
    expect(screen.getByRole("alert")).toHaveTextContent(error);
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });
});

describe("Which days mattered? in the Builder", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    vi.mocked(getStrategyBuilderCatalog).mockResolvedValue({ functions: [], fields: [], variables: [], operators: [] });
    vi.mocked(getStrategyBuilderExamples).mockResolvedValue([{ exampleId: "dip", title: "Dip", summary: "", definition }]);
    vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([]);
    vi.mocked(getStrategyBuilderDividends).mockResolvedValue([]);
    vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([]);
    vi.mocked(validateStrategyBuilderDefinition).mockResolvedValue(validation);
    vi.mocked(runStrategyBuilderProviderSensitivity).mockResolvedValue(comparison);
  });

  it("starts from the chosen source, shows the result in its own pair and marks it out of date", async () => {
    const user = userEvent.setup();
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
    await user.click(await screen.findByRole("button", { name: "Load example: Dip" }));
    const backtest = within(screen.getByTestId("strategy-builder-backtest"));
    await waitFor(() => expect(backtest.getByRole("button", { name: /Run research backtest/ })).toBeEnabled());
    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2021-03-01" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2021-04-09" } });
    await user.click(screen.getByRole("tab", { name: "Data sources" }));
    const compare = screen.getByRole("button", { name: "Compare sources" });
    await waitFor(() => expect(compare).toBeEnabled());
    await user.click(compare);

    const beta = within(await screen.findByRole("region", { name: "ALPHA against BETA" }));
    const gamma = within(screen.getByRole("region", { name: "ALPHA against GAMMA" }));
    // A pair without a disputed close has nothing to test.
    expect(within(screen.getByRole("region", { name: "ALPHA against DELTA" })).queryByText("Which days mattered?")).toBeNull();
    await user.selectOptions(beta.getByLabelText("Start from"), "BETA");
    const test = beta.getByRole("button", { name: "Test each disputed day" });
    await waitFor(() => expect(test).toBeEnabled());
    let finish!: (response: StrategyBuilderDecisiveDaysResponse) => void;
    vi.mocked(runStrategyBuilderDecisiveDays).mockReturnValue(new Promise((resolve) => { finish = resolve; }));
    await user.click(test);
    // The pair, and the chosen source, stay in view while its days run.
    expect(beta.getByRole("status")).toHaveTextContent(STUDY_RUNNING_STATUS);
    expect(gamma.queryByRole("status")).toBeNull();
    expect(beta.getByLabelText("Start from")).toHaveValue("BETA");
    finish({ ...found, baseSource: "BETA", otherSource: "ALPHA" });

    expect(await beta.findByText(/Starting from BETA: 1 of 3/)).toBeVisible();
    expect(gamma.queryByTestId("strategy-builder-disputed-days-results")).toBeNull();
    expect(vi.mocked(runStrategyBuilderDecisiveDays).mock.calls[0]![0]).toMatchObject({
      baseSource: "BETA", otherSource: "ALPHA", priceToleranceBasisPoints: 10, backtest: { from: "2021-03-01" }
    });

    fireEvent.change(screen.getByLabelText("Price tolerance (bps)"), { target: { value: "12" } });
    expect(within(beta.getByTestId("strategy-builder-disputed-days-results")).getByText("Comparison inputs have changed")).toBeVisible();
    expect(beta.getByRole("button", { name: "Test each disputed day" })).toBeDisabled();
    expect(beta.getByText("Run the source comparison again first.")).toBeVisible();

    // A new comparison may dispute other days, so the old day results go with the old comparison.
    await user.click(compare);
    await waitFor(() => expect(runStrategyBuilderProviderSensitivity).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(screen.queryByTestId("strategy-builder-disputed-days-results")).toBeNull());
  });
});
