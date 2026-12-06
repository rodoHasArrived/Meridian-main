import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import {
  deleteStrategyBuilderDividends,
  getStrategyBuilderCatalog,
  getStrategyBuilderDefinitions,
  getStrategyBuilderDividendHistory,
  getStrategyBuilderDividends,
  getStrategyBuilderRuns,
  getStrategyBuilderSavedScans,
  getStrategyBuilderExamples,
  importStrategyBuilderDividends,
  validateStrategyBuilderDefinition
} from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import type { StrategyBuilderDividendHistory, StrategyBuilderDividendSummary, StrategyDefinition } from "@/types";
import { buildInstrumentDividendCoverage, isValidDividendSymbol, normaliseDividendSymbol } from "./strategy-builder-dividends.state";
import { DIVIDEND_SYMBOL_RULE } from "./strategy-builder-screen.copy";
import { StrategyBuilderScreen } from "./strategy-builder-screen";

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/strategy-builder.api")>("@/lib/api/strategy-builder.api");
  return {
    deleteStrategyBuilderDefinition: vi.fn(),
    deleteStrategyBuilderDividends: vi.fn(),
    getStrategyBuilderCatalog: vi.fn(),
    getStrategyBuilderDefinition: vi.fn(),
    getStrategyBuilderDefinitions: vi.fn(),
    getStrategyBuilderDividendHistory: vi.fn(),
    getStrategyBuilderDividends: vi.fn(),
    deleteStrategyBuilderRun: vi.fn(),
    deleteStrategyBuilderSavedScan: vi.fn(),
    getStrategyBuilderRun: vi.fn(),
    getStrategyBuilderRuns: vi.fn(),
    getStrategyBuilderSavedScans: vi.fn(),
    getStrategyBuilderScanSymbols: vi.fn(),
    runStrategyBuilderPairStatistics: vi.fn(),
    runStrategyBuilderSavedScan: vi.fn(),
    runStrategyBuilderSignalScan: vi.fn(),
    runStrategyBuilderUniverseScan: vi.fn(),
    saveStrategyBuilderRun: vi.fn(),
    saveStrategyBuilderScan: vi.fn(),
    getStrategyBuilderExamples: vi.fn(),
    importStrategyBuilderDividends: vi.fn(),
    readStrategyBuilderSaveConflict: actual.readStrategyBuilderSaveConflict,
    runStrategyBuilderBacktest: vi.fn(),
    runStrategyBuilderCostSensitivity: vi.fn(),
    runStrategyBuilderSweep: vi.fn(),
    runStrategyBuilderWalkForward: vi.fn(),
    saveStrategyBuilderDefinition: vi.fn(),
    searchSecurities: vi.fn(),
    validateStrategyBuilderDefinition: vi.fn()
  };
});

const definition: StrategyDefinition = {
  name: "Preferred pair",
  description: "",
  version: "1",
  instruments: [{ alias: "A", symbol: "PCG-PA", constants: {} }, { alias: "B", symbol: "pcg-pb", constants: {} }],
  parameters: {},
  series: [],
  baseAllocations: [{ instrument: "A", weight: 0.5 }],
  rules: [],
  rebalances: [],
  halts: [],
  data: { maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: false },
  maxOpenTrades: 1,
  allowShort: false
};

const pcgPa: StrategyBuilderDividendSummary = {
  symbol: "PCG-PA", count: 2, first: "2024-03-15", last: "2024-06-14", updatedAt: "2026-11-30T15:04:00Z", updatedBy: "operator"
};
const other: StrategyBuilderDividendSummary = {
  symbol: "XYZ", count: 1, first: "2023-01-10", last: "2023-01-10", updatedAt: "2026-10-01T09:00:00Z", updatedBy: "analyst"
};

const pcgPaHistory: StrategyBuilderDividendHistory = {
  symbol: "PCG-PA", updatedAt: "2026-11-30T15:04:00Z", updatedBy: "operator",
  dividends: [{ exDate: "2024-03-15", amountPerShare: 0.4375 }, { exDate: "2024-06-14", amountPerShare: 0.375 }]
};

const CSV = "Date,Dividend\n2024-03-15,0.4375\n2024-06-14,0.4375\n2024-09-13,0.4375";

function panel() {
  return within(screen.getByTestId("strategy-builder-dividends"));
}

async function openPanel(user: ReturnType<typeof userEvent.setup>) {
  render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
  await user.click(await screen.findByRole("button", { name: "Load example: Preferred pair" }));
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getStrategyBuilderCatalog).mockResolvedValue({ functions: [], fields: [], variables: [], operators: [] });
  vi.mocked(getStrategyBuilderExamples).mockResolvedValue([{ exampleId: "pair", title: "Preferred pair", summary: "", definition }]);
  vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderDividends).mockResolvedValue([pcgPa, other]);
  vi.mocked(getStrategyBuilderRuns).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([]);
  vi.mocked(validateStrategyBuilderDefinition).mockResolvedValue({ isRunnable: true, diagnostics: [] });
  vi.spyOn(window, "confirm").mockReturnValue(true);
});

describe("dividend symbols and coverage", () => {
  it("keys histories the way the service does", () => {
    expect(normaliseDividendSymbol("  pcg-pa ")).toBe("PCG-PA");
    expect(isValidDividendSymbol("PCG-PA")).toBe(true);
    expect(isValidDividendSymbol("BRK.B")).toBe(true);
    for (const bad of ["", "1ABC", "pcg", "AB CD", "A..B", "A/B", `A${"B".repeat(32)}`]) {
      expect(isValidDividendSymbol(bad)).toBe(false);
    }
  });

  it("matches each distinct instrument symbol to its recorded history", () => {
    const coverage = buildInstrumentDividendCoverage(
      { instruments: [...definition.instruments, { alias: "C", symbol: " PCG-PA ", constants: {} }, { alias: "D", symbol: "", constants: {} }] },
      [pcgPa, other]
    );
    expect(coverage).toEqual([
      { symbol: "PCG-PA", aliases: ["A", "C"], history: pcgPa },
      { symbol: "PCG-PB", aliases: ["B"], history: null }
    ]);
    expect(buildInstrumentDividendCoverage(definition, null).every((entry) => entry.history === null)).toBe(true);
  });
});

describe("Strategy Builder dividend history", () => {
  it("lists recorded histories and says which of the definition's instruments have one", async () => {
    const user = userEvent.setup();
    await openPanel(user);

    const covered = within(await panel().findByTestId("dividend-coverage-PCG-PA"));
    expect(covered.getByText("A · PCG-PA")).toBeInTheDocument();
    expect(await covered.findByText("History recorded")).toBeInTheDocument();
    expect(covered.getByText(/2 payments/)).toHaveTextContent("2 payments, 2024-03-15 to 2024-06-14");
    const missing = within(panel().getByTestId("dividend-coverage-PCG-PB"));
    expect(missing.getByText("B · PCG-PB")).toBeInTheDocument();
    expect(missing.getByText("No history recorded")).toBeInTheDocument();

    const rows = within(panel().getByRole("table", { name: "Recorded dividend histories" })).getAllByRole("row").slice(1);
    expect(rows.map((row) => within(row).getByRole("rowheader").textContent)).toEqual(["PCG-PA", "XYZ"]);
    expect(rows[1]).toHaveTextContent("2023-01-10");
    expect((await axe(screen.getByTestId("strategy-builder-dividends"))).violations).toEqual([]);
  });

  it("imports pasted CSV for an instrument, sends it as csv, and refreshes the list", async () => {
    const user = userEvent.setup();
    const recorded: StrategyBuilderDividendHistory = {
      symbol: "PCG-PB", updatedAt: "2026-12-01T10:00:00Z", updatedBy: "operator",
      dividends: [{ exDate: "2024-03-15", amountPerShare: 0.4375 }, { exDate: "2024-06-14", amountPerShare: 0.4375 }, { exDate: "2024-09-13", amountPerShare: 0.4375 }]
    };
    vi.mocked(importStrategyBuilderDividends).mockResolvedValue({ history: recorded, errors: [] });
    await openPanel(user);
    await panel().findByText("No history recorded");

    await user.click(panel().getByRole("button", { name: "Import a dividend history for PCG-PB" }));
    expect(panel().getByLabelText("Symbol")).toHaveValue("PCG-PB");
    expect(panel().getByLabelText("Symbol")).toHaveFocus();
    await user.click(panel().getByLabelText("CSV text"));
    await user.paste(CSV);

    vi.mocked(getStrategyBuilderDividends).mockResolvedValue([
      pcgPa, other, { symbol: "PCG-PB", count: 3, first: "2024-03-15", last: "2024-09-13", updatedAt: recorded.updatedAt, updatedBy: "operator" }
    ]);
    await user.click(panel().getByRole("button", { name: "Import dividend history" }));

    await waitFor(() => expect(importStrategyBuilderDividends).toHaveBeenCalledTimes(1));
    const [symbol, body] = vi.mocked(importStrategyBuilderDividends).mock.calls[0];
    expect(symbol).toBe("PCG-PB");
    expect(body).toEqual({ csv: CSV });

    expect(await panel().findByText("Recorded 3 dividends for PCG-PB. It replaces any history the symbol had.")).toHaveAttribute("role", "status");
    await waitFor(() => expect(within(panel().getByTestId("dividend-coverage-PCG-PB")).getByText("History recorded")).toBeInTheDocument());
    expect(panel().getByLabelText("Symbol")).toHaveValue("");
    expect(panel().getByLabelText("CSV text")).toHaveValue("");
    expect(within(panel().getByRole("table", { name: "Recorded dividend histories" })).getAllByRole("row")).toHaveLength(4);
  });

  it("reads a chosen .csv file in the browser and lists every problem when the service refuses it", async () => {
    const user = userEvent.setup();
    const problems = ["Line 3: 'soon' is not a date.", "Line 4: '-0.10' is not a positive amount per share."];
    vi.mocked(importStrategyBuilderDividends).mockResolvedValue({ history: null, errors: problems });
    await openPanel(user);
    await panel().findByText("No history recorded");

    const text = "Date,Dividend\n2024-03-15,0.4375\nsoon,0.40\n2024-09-13,-0.10";
    await user.upload(panel().getByLabelText("Dividend CSV file to import"), new File([text], "pcg-pb.csv", { type: "text/csv" }));
    await waitFor(() => expect(panel().getByLabelText("CSV text")).toHaveValue(text));
    expect(importStrategyBuilderDividends).not.toHaveBeenCalled();

    // The symbol is upper-cased the way histories are keyed.
    await user.type(panel().getByLabelText("Symbol"), " pcg-pb ");
    await user.click(panel().getByRole("button", { name: "Import dividend history" }));
    await waitFor(() => expect(importStrategyBuilderDividends).toHaveBeenCalledTimes(1));
    expect(vi.mocked(importStrategyBuilderDividends).mock.calls[0].slice(0, 2)).toEqual(["PCG-PB", { csv: text }]);

    const refusal = within(await panel().findByTestId("strategy-builder-dividend-errors"));
    expect(refusal.getByText("The import was refused and nothing was changed: 2 problems")).toBeInTheDocument();
    expect(refusal.getAllByRole("listitem").map((item) => item.textContent)).toEqual(problems);
    // What was entered stays, so it can be corrected, and the list was not reloaded.
    expect(panel().getByLabelText("CSV text")).toHaveValue(text);
    expect(getStrategyBuilderDividends).toHaveBeenCalledTimes(1);

    await user.type(panel().getByLabelText("CSV text"), "\n");
    expect(panel().queryByTestId("strategy-builder-dividend-errors")).not.toBeInTheDocument();
  });

  it("checks the symbol and the CSV before sending anything", async () => {
    const user = userEvent.setup();
    await openPanel(user);
    await user.click(panel().getByRole("button", { name: "Import dividend history" }));
    expect(panel().getByText(DIVIDEND_SYMBOL_RULE)).toBeInTheDocument();
    expect(panel().getByText("Paste the CSV text or choose a .csv file.")).toBeInTheDocument();

    await user.type(panel().getByLabelText("Symbol"), "9BAD");
    await user.click(panel().getByLabelText("CSV text"));
    await user.paste(CSV);
    await user.click(panel().getByRole("button", { name: "Import dividend history" }));
    expect(panel().getByText(DIVIDEND_SYMBOL_RULE)).toBeInTheDocument();
    expect(importStrategyBuilderDividends).not.toHaveBeenCalled();
  });

  it("shows a symbol's rows, and deletes a history only after confirmation", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderDividendHistory).mockResolvedValue(pcgPaHistory);
    vi.mocked(deleteStrategyBuilderDividends).mockResolvedValue(undefined);
    await openPanel(user);

    await user.click(await panel().findByRole("button", { name: "View dividends for PCG-PA" }));
    expect(vi.mocked(getStrategyBuilderDividendHistory).mock.calls[0][0]).toBe("PCG-PA");
    const rows = within(await panel().findByRole("table", { name: "Dividends recorded for PCG-PA" })).getAllByRole("row").slice(1);
    expect(rows.map((row) => row.textContent)).toEqual(["2024-03-150.4375", "2024-06-140.375"]);
    expect(panel().getByTestId("strategy-builder-dividend-rows")).toHaveTextContent("2 payments, last replaced");

    vi.mocked(window.confirm).mockReturnValueOnce(false);
    await user.click(panel().getByRole("button", { name: "Delete dividend history for PCG-PA" }));
    expect(window.confirm).toHaveBeenCalledWith(expect.stringContaining("Delete the dividend history recorded for PCG-PA?"));
    expect(deleteStrategyBuilderDividends).not.toHaveBeenCalled();

    vi.mocked(getStrategyBuilderDividends).mockResolvedValue([other]);
    await user.click(panel().getByRole("button", { name: "Delete dividend history for PCG-PA" }));
    await waitFor(() => expect(deleteStrategyBuilderDividends).toHaveBeenCalledTimes(1));
    expect(vi.mocked(deleteStrategyBuilderDividends).mock.calls[0][0]).toBe("PCG-PA");
    expect(await panel().findByText("Deleted the dividend history for PCG-PA.")).toBeInTheDocument();
    await waitFor(() => expect(within(panel().getByTestId("dividend-coverage-PCG-PA")).getByText("No history recorded")).toBeInTheDocument());
    expect(panel().queryByTestId("strategy-builder-dividend-rows")).not.toBeInTheDocument();
    expect(within(panel().getByRole("table", { name: "Recorded dividend histories" })).getAllByRole("row")).toHaveLength(2);
  });

  it("reports a role that can view histories but cannot import or delete them", async () => {
    const user = userEvent.setup();
    const forbidden = () => new ApiError({ path: "/x", status: 403 });
    vi.mocked(importStrategyBuilderDividends).mockRejectedValue(forbidden());
    vi.mocked(deleteStrategyBuilderDividends).mockRejectedValue(forbidden());
    await openPanel(user);
    await panel().findByText("History recorded");

    await user.type(panel().getByLabelText("Symbol"), "PCG-PB");
    await user.click(panel().getByLabelText("CSV text"));
    await user.paste(CSV);
    await user.click(panel().getByRole("button", { name: "Import dividend history" }));
    expect(await panel().findByRole("alert")).toHaveTextContent(/Ask an administrator for permission to manage strategies/);
    expect(panel().getByLabelText("CSV text")).toHaveValue(CSV);

    await user.click(panel().getByRole("button", { name: "Delete dividend history for XYZ" }));
    await waitFor(() => expect(deleteStrategyBuilderDividends).toHaveBeenCalledTimes(1));
    expect(await panel().findByRole("alert")).toHaveTextContent(/Ask an administrator for permission to manage strategies/);
    expect(within(panel().getByRole("table", { name: "Recorded dividend histories" })).getAllByRole("row")).toHaveLength(3);
  });

  it("says so when the list cannot be read, without claiming an instrument has no history", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderDividends).mockRejectedValue(new ApiError({ path: "/x", status: 403 }));
    await openPanel(user);

    expect(await panel().findByText("Your role does not include permission to view strategies.")).toHaveAttribute("role", "alert");
    expect(within(panel().getByTestId("dividend-coverage-PCG-PA")).getByText("Not known")).toBeInTheDocument();
    expect(panel().queryByText("No history recorded")).not.toBeInTheDocument();
    expect(panel().queryByRole("table", { name: "Recorded dividend histories" })).not.toBeInTheDocument();
  });
});
