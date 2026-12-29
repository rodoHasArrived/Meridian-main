import { fireEvent, render, screen, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getEntityOperation } from "@/lib/api/entity-operations.api";
import { unitRegisterPath, valuationToCsv, type UnitRegisterView } from "@/lib/api/fund-unit-register.api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { NavBridge, StrikeLedgerCheck } from "./accounting-screen.fund-nav-review";
import { CAPITAL_BOOK_ID, capitalScope } from "./private-capital.test-fixtures";

vi.mock("@/lib/api/entity-operations.api", () => ({ getEntityOperation: vi.fn(), postEntityOperation: vi.fn() }));

const dealing = (activityId: string, valuationDate: string) => ({
  activityId, status: "Approved", effectiveDate: valuationDate, dealing: { input: { valuationDate, dealingDate: valuationDate } }
});
const view = {
  scope: capitalScope, shareClassId: "class-a", revision: 9,
  activities: [dealing("act-1", "2026-01-02"), dealing("act-2", "2026-03-31"), dealing("act-3", "2026-06-30")]
} as unknown as UnitRegisterView;

describe("NAV review", () => {
  beforeEach(() => vi.resetAllMocks());

  it("shows a strike the ledger has moved away from", async () => {
    vi.mocked(getEntityOperation).mockResolvedValue({
      tolerance: "0.01", agrees: false, rows: [
        { valuationDate: "2026-03-31", shareClassIds: ["class-a"], activityIds: ["act-2"], struckNetAssets: "1000000", ledgerNetAssets: "1000000", variance: "0", status: "Agrees", reason: null },
        { valuationDate: "2026-06-30", shareClassIds: ["class-a"], activityIds: ["act-3"], struckNetAssets: "1320000", ledgerNetAssets: "1270000", variance: "-50000",
          status: "Differs", reason: "Struck on net assets of 1320000 USD; the ledger now states 1270000." }]
    } as never);
    render(<StrikeLedgerCheck view={view} />);

    fireEvent.click(screen.getByRole("button", { name: "Check strikes against the ledger" }));

    const table = await screen.findByRole("table", { name: "Strike to ledger comparison" });
    expect(screen.getByText("The ledger has moved since a strike was priced")).toBeInTheDocument();
    expect(within(table).getByText("Differs")).toBeInTheDocument();
    expect(within(table).getByText(/-50,?000 USD/)).toBeInTheDocument();
    expect(vi.mocked(getEntityOperation).mock.calls[0][0]).toBe(unitRegisterPath("LedgerPrivateCapitalUnitRegisterLedgerCheck", CAPITAL_BOOK_ID));
  });

  it("explains the movement between the last two strikes by default", async () => {
    vi.mocked(getEntityOperation).mockResolvedValue({
      from: "2026-03-31", to: "2026-06-30", openingNetAssets: "1200000", closingNetAssets: "1320000", capitalMovement: "0", performance: "120000",
      residual: "0", journalCount: 1, components: [{ category: "RealizedGainLoss", amount: "120000" }],
      accounts: [{ category: "RealizedGainLoss", accountName: "Realized Gain", accountType: "Revenue", financialAccountId: null, amount: "120000", symbol: null, securityId: null }]
    } as never);
    render(<NavBridge view={view} />);

    expect(screen.getByLabelText("From the close of")).toHaveValue("2026-03-31");
    expect(screen.getByLabelText("To the close of")).toHaveValue("2026-06-30");
    fireEvent.click(screen.getByRole("button", { name: "Explain the movement" }));

    const table = await screen.findByRole("table", { name: "Net asset movement by account" });
    expect(within(table).getByText("Realized gain or loss")).toBeInTheDocument();
    expect(screen.getByText(/performance 120,?000 USD/)).toBeInTheDocument();
    expect(vi.mocked(getEntityOperation).mock.calls[0][0]).toBe(
      `${UI_API_ROUTES.LedgerPrivateCapitalNavBridge}?${new URLSearchParams({ ledgerBookId: CAPITAL_BOOK_ID, from: "2026-03-31", to: "2026-06-30" })}`);

    // The answer names its dates, and goes when either input no longer matches them.
    expect(screen.getByText("From the close of 2026-03-31 to the close of 2026-06-30.")).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText("To the close of"), { target: { value: "2026-05-31" } });
    expect(screen.queryByRole("table", { name: "Net asset movement by account" })).toBeNull();
    expect(screen.queryByText(/performance 120,?000 USD/)).toBeNull();
    expect(getEntityOperation).toHaveBeenCalledTimes(1);
  });

  it("keeps the rows of two securities under one account name apart", async () => {
    const error = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const gain = (symbol: string | null, securityId: string | null, amount: string) => ({
      category: "UnrealizedGainLoss", accountName: "Unrealized Gain", accountType: "Revenue", financialAccountId: null, amount, symbol, securityId
    });
    vi.mocked(getEntityOperation).mockResolvedValue({
      from: "2026-03-31", to: "2026-06-30", openingNetAssets: "1200000", closingNetAssets: "1320000", capitalMovement: "0", performance: "120000",
      residual: "0", journalCount: 3, components: [],
      accounts: [gain("AAPL", null, "70000"), gain("MSFT", null, "40000"), gain(null, "57e691da-69dc-4b66-b61a-1b9dc03d84a4", "10000")]
    } as never);
    render(<NavBridge view={view} />);
    fireEvent.click(screen.getByRole("button", { name: "Explain the movement" }));

    const table = await screen.findByRole("table", { name: "Net asset movement by account" });
    expect(within(table).getByText("Unrealized Gain (AAPL)")).toBeInTheDocument();
    expect(within(table).getByText("Unrealized Gain (MSFT)")).toBeInTheDocument();
    expect(within(table).getByText("Unrealized Gain (57e691da-69dc-4b66-b61a-1b9dc03d84a4)")).toBeInTheDocument();
    expect(error.mock.calls.flat().join(" ")).not.toContain("same key");
    error.mockRestore();
  });

  it("writes ledger valuation lines as the dealing form's CSV without splitting a source", () => {
    expect(valuationToCsv([{ lineId: "Asset:Cash", kind: "Asset", amount: "1210000", source: "Ledger book, before dealing" },
      { lineId: "Asset:Cash (EUR)", kind: "Asset", amount: null, source: "Ledger" }]))
      .toBe("lineId,kind,amount,source\nAsset:Cash,Asset,1210000,Ledger book  before dealing\nAsset:Cash (EUR),Asset,,Ledger");
  });
});
