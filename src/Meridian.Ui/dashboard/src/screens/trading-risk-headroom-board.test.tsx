import { render, screen, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { describeRoom, RiskHeadroomBoard } from "@/screens/trading-risk-headroom-board";
import { getRiskHeadroom } from "@/lib/api/live-limits.api";
import type { RiskHeadroomBoard as Board, RiskHeadroomLimit } from "@/types/risk-headroom";

vi.mock("@/lib/api/live-limits.api", () => ({ getRiskHeadroom: vi.fn() }));

const limit = (overrides: Partial<RiskHeadroomLimit>): RiskHeadroomLimit => ({
  ruleName: "GrossExposure", measure: "Gross exposure", subject: null, status: "measured", unit: "money", limitValue: 1_000_000,
  usedValue: 50_000, remainingValue: 950_000, utilizationPercent: 5, remainingMoney: null, isAtLimit: false, severity: "Critical", note: null,
  ...overrides
});
const concentration = limit({ ruleName: "SymbolConcentration", measure: "Share of portfolio value in one symbol", subject: "AAPL", unit: "percent",
  limitValue: 25, usedValue: 21, remainingValue: 4, utilizationPercent: 84, remainingMoney: 4_000, severity: "Error" });
const board = (overrides: Partial<Board> = {}): Board => ({
  asOf: "2026-12-22T15:00:00Z", currency: "USD", symbolsHidden: false, omittedSymbolRows: 0, notices: [], limits: [concentration, limit({})], ...overrides
});
const show = () => render(<RiskHeadroomBoard guardrails={null} activeGuardrails={["Position limit 100"]} />);

describe("RiskHeadroomBoard", () => {
  beforeEach(() => { vi.mocked(getRiskHeadroom).mockReset(); });

  it("lists the nearest limit first with the room left in real terms", async () => {
    vi.mocked(getRiskHeadroom).mockResolvedValue(board({ omittedSymbolRows: 4 }));
    const { container } = show();
    const table = await screen.findByRole("table", { name: /nearest first/ });
    const rows = within(table).getAllByRole("row").slice(1);
    expect(rows[0]).toHaveTextContent("AAPL: Share of portfolio value in one symbol");
    expect(rows[0]).toHaveTextContent("4 points (4,000.00 USD)");
    expect(rows[0]).toHaveTextContent("Close");
    expect(rows[1]).toHaveTextContent("950,000.00 USD");
    expect(screen.getByText(/4 more symbol readings/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("says a limit is not measured instead of showing no usage", async () => {
    vi.mocked(getRiskHeadroom).mockResolvedValue(board({ limits: [limit({ status: "unavailable", usedValue: null, remainingValue: null,
      utilizationPercent: null, note: "Portfolio exposure is incomplete, so the usage would be understated." })] }));
    show();
    const row = (await screen.findAllByRole("row"))[1];
    expect(row).toHaveTextContent("Portfolio exposure is incomplete");
    expect(row).toHaveTextContent("Not measured");
    expect(row).not.toHaveTextContent("0%");
  });

  it("separates per-order and unset limits, names rules holding orders back, and explains hidden symbols", async () => {
    vi.mocked(getRiskHeadroom).mockResolvedValue(board({
      symbolsHidden: true, currency: null,
      notices: [{ ruleName: "FatFinger", summary: "Recent orders were refused." }],
      limits: [
        limit({ ruleName: "OrderNotional", measure: "Value of one order, refused above", status: "per-order", limitValue: 100_000, usedValue: null, remainingValue: null, utilizationPercent: null }),
        limit({ ruleName: "PositionLimit", measure: "Position size", status: "not-configured", limitValue: null, usedValue: null, remainingValue: null, utilizationPercent: null })
      ]
    }));
    show();
    expect(await screen.findByRole("region", { name: "Limits checked on each order" })).toHaveTextContent("Value of one order, refused above 100,000.00");
    expect(screen.getByText("No limit is set for: position size.")).toBeInTheDocument();
    expect(screen.getByText(/Order size and price check/)).toBeInTheDocument();
    expect(screen.getByText(/symbols are not named/)).toBeInTheDocument();
    expect(screen.getByText(/does not state its currency/)).toBeInTheDocument();
  });

  it("falls back to the page's own summary when the board cannot be read", async () => {
    vi.mocked(getRiskHeadroom).mockRejectedValue(new Error("offline"));
    show();
    expect(await screen.findByText(/could not be read/)).toBeInTheDocument();
    expect(screen.getByText("Position limit 100")).toBeInTheDocument();
  });

  it("colors a broken limit's bar as broken and nothing else", async () => {
    vi.mocked(getRiskHeadroom).mockResolvedValue(board({ limits: [{ ...concentration, isAtLimit: true, utilizationPercent: 120 }] }));
    show();
    const fill = (await screen.findByRole("progressbar")).firstElementChild!;
    expect(fill).toHaveClass("bg-danger");
    expect(fill).not.toHaveClass("bg-primary");
  });

  it("words an exceeded limit as an overrun", () => {
    expect(describeRoom({ ...concentration, remainingValue: -5, remainingMoney: -5_000 }, "USD")).toBe("Over by 5 points (5,000.00 USD)");
    expect(describeRoom({ ...concentration, remainingValue: -1_234.5, remainingMoney: null }, null)).toBe("Over by 1,234.5 points");
  });
});
