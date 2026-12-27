import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiGetJson } from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import { ReportingCutCashBasis } from "@/screens/reporting-cut-cash-basis";
import { ReportingPortfolioCuts } from "@/screens/reporting-portfolio-cuts";
import type { PortfolioReportingCut, TreasuryCashPosition } from "@/types";

function position(overrides: Partial<TreasuryCashPosition>): TreasuryCashPosition {
  return {
    currency: "USD",
    isReportingCurrency: true,
    reportedCash: 100,
    reportedPendingSettlement: null,
    accountCount: 1,
    accountsWithoutObservation: 0,
    accountsWithoutPendingSettlement: 1,
    oldestObservationDate: "2026-12-01",
    latestObservationDate: "2026-12-01",
    ...overrides
  };
}

function cut(overrides: Partial<PortfolioReportingCut>): PortfolioReportingCut {
  return {
    cutId: "fund:consolidated",
    label: "Consolidated fund",
    kind: "Fund",
    currency: "USD",
    grossExposure: 0,
    netExposure: 0,
    longMarketValue: 0,
    shortMarketValue: 0,
    totalCash: 100,
    pendingSettlement: 0,
    realizedPnl: 0,
    unrealizedPnl: 0,
    totalPnl: 0,
    shadowNav: 0,
    shadowNavVariance: 0,
    sourceCount: 2,
    tags: [],
    asOf: "2026-12-06T00:00:00Z",
    evidenceRoute: null,
    shadowNavNote: null,
    versionStamp: null,
    ...overrides
  };
}

vi.mock("@/lib/api", async () => ({ ...await vi.importActual("@/lib/api"), apiGetJson: vi.fn() }));

const get = vi.mocked(apiGetJson);
const published = (id: string) => cut({
  label: id, cutId: "reporting-portfolio-cut:" + id, tags: ["fund:" + id, "metric:PendingSettlement"]
});
const day = "2026-12-01";
const next = "2026-12-02";
const account = { structure: "Fund", source: "Custodian", recordedAt: day + "T19:00:00Z" };
const amount = "9007199254740993.01";
const usd = {
  currency: "USD", cashCount: 2, settlementCount: 1, cash: amount, pendingSettlement: "0",
  oldestObservationDate: day, latestObservationDate: next, oldestSettlementDate: day, latestSettlementDate: day,
  accounts: [
    { ...account, accountCode: "A1", snapshotId: "snapshot-one", asOfDate: day, cash: amount, pendingSettlement: "0" },
    { ...account, accountCode: "A2", snapshotId: "snapshot-two", recordedAt: next + "T20:00:00Z", asOfDate: next, cash: "0" },
    { accountCode: "A3", structure: "Vehicle" }
  ]
};
const evidence = { fundProfileId: "Fund 8", currencies: [usd] };

describe("reporting cut treasury investigation", () => {
  beforeEach(() => { get.mockReset(); });

  it("keeps the two coverage denominators independent and withholds unspecified totals", () => {
    render(<ReportingCutCashBasis cut={cut({ cashPositions: [
      position({ accountCount: 3, accountsWithoutObservation: 1, reportedPendingSettlement: 0, latestObservationDate: next }),
      position({ currency: "EUR", isReportingCurrency: false, reportedCash: 50 }),
      position({ currency: "GBP", isReportingCurrency: false, reportedCash: null, accountsWithoutObservation: 1, accountsWithoutPendingSettlement: 0 }),
      position({ currency: "UNSPECIFIED", isReportingCurrency: false })
    ], cashBasisNote: "300 UNSPECIFIED" })} />);
    expect(screen.getByText(/Cash 100.00 USD · 2 of 3 accounts/)).toBeVisible();
    expect(screen.getByText(/Pending 0.00 USD · 1 of 3 accounts/)).toBeVisible();
    expect(screen.getByText(/2026-12-01 to 2026-12-02/)).toBeVisible();
    expect(screen.getByText(/Cash 50.00 EUR/)).toBeVisible();
    expect(screen.getByText(/Cash Not reported/)).toBeVisible();
    expect(screen.getAllByText(/Total withheld/)).toHaveLength(2);
    expect(screen.queryByText("300 UNSPECIFIED")).toBeNull();
  });

  it("distinguishes retained zero, missing lines, legacy payloads and run cash without guessing a fund", () => {
    const { rerender } = render(<ReportingCutCashBasis cut={cut({})} />);
    expect(screen.getByText(/coverage unavailable/)).toBeVisible();
    rerender(<ReportingCutCashBasis cut={cut({ kind: "Strategy" })} />);
    expect(screen.getByText(/settlement is unavailable/)).toBeVisible();
    rerender(<ReportingCutCashBasis cut={{ ...published("A"), tags: ["fund:A", "fund:B", "metric:PendingSettlement"] }} />);
    expect(screen.getByText(/Cash · No retained line/)).toBeVisible();
    expect(screen.getByText(/Pending settlement · 0.00 USD/)).toBeVisible();
    expect(screen.queryByRole("button")).toBeNull();
    expect(get).not.toHaveBeenCalled();
  });

  it("reaches the eighth cut, inspects exact figures, filters gaps and returns by keyboard", async () => {
    const user = userEvent.setup();
    get.mockResolvedValue(evidence);
    render(<ReportingPortfolioCuts cuts={Array.from({ length: 8 }, (_, i) => published("Fund " + (i + 1)))} />);
    expect(screen.queryByText("Fund 8")).toBeNull();
    await user.click(screen.getByRole("button", { name: "Next cuts" }));
    expect(screen.getByRole("button", { name: "Next cuts" })).toHaveFocus();
    await user.keyboard("{Enter}");
    const open = screen.getByRole("button", { name: "Inspect current accounts for Fund 8" });
    open.focus();
    await user.keyboard("{Enter}");
    const dialog = await screen.findByRole("dialog");
    const inspect = await within(dialog).findByRole("button", { name: "Inspect accounts for USD" });
    expect(get).toHaveBeenCalledWith("/api/fund-accounts/treasury-evidence?fundProfileId=Fund+8",
      expect.objectContaining({ allowDevelopmentFallback: false, signal: expect.any(AbortSignal) }));
    expect(screen.getByText("9,007,199,254,740,993.01")).toBeVisible();
    expect(screen.getByText("2 of 3 accounts · Incomplete")).toBeVisible();
    expect(screen.getByText("1 of 3 accounts · Incomplete")).toBeVisible();
    inspect.focus();
    await user.keyboard("{Enter}");
    expect(screen.getByText("USD account evidence")).toHaveFocus();
    expect(screen.getByText("Snapshot snapshot-one")).toBeVisible();
    expect(screen.getByText(/Custodian · As of 2026-12-02 · Recorded/)).toBeVisible();
    expect((await axe(dialog)).violations).toEqual([]);
    await user.click(screen.getByRole("checkbox"));
    expect(screen.queryByText("A1")).toBeNull();
    expect(screen.getByText("No balance observation")).toBeVisible();
    await user.type(within(dialog).getByRole("searchbox"), "custodian");
    expect(screen.getByText("A2")).toBeVisible();
    expect(screen.queryByText("A3")).toBeNull();
    expect(screen.getByText("9,007,199,254,740,993.01")).toBeVisible();
    await user.click(screen.getByText("Back to currencies"));
    expect(inspect).toHaveFocus();
    await user.keyboard("{Escape}");
    await waitFor(() => expect(open).toHaveFocus());
    await user.type(screen.getByRole("searchbox"), "fund 1");
    expect(screen.getByText("Fund 1")).toBeVisible();
    expect(screen.queryByText("Fund 8")).toBeNull();
  });

  it("lists an account the totals leave out, says why and counts only the others", async () => {
    const user = userEvent.setup();
    const note = "1 paper or test account(s) are left out of the totals: PAPER.";
    const paper = { ...account, accountCode: "PAPER", snapshotId: "snapshot-paper", asOfDate: day, cash: "100000", pendingSettlement: null,
      leftOutReason: "Paper or test balance, kept apart from real money." };
    const bank = { ...account, accountCode: "BANK", snapshotId: "snapshot-bank", asOfDate: next, cash: "40000", pendingSettlement: null };
    get.mockResolvedValue({ fundProfileId: "Fund 8", notes: [note], currencies: [{
      currency: "USD", cash: "40000", cashCount: 1, settlementCount: 0,
      oldestObservationDate: next, latestObservationDate: next, accounts: [bank, paper]
    }] });
    render(<ReportingCutCashBasis cut={published("Fund 8")} />);
    await user.click(screen.getByRole("button"));

    expect(await screen.findByText(note)).toBeVisible();
    expect(screen.getByText("40,000.00")).toBeVisible();
    expect(screen.getByText("1 of 1 account · 1 left out")).toBeVisible();
    await user.click(screen.getByRole("button", { name: "Inspect accounts for USD" }));
    expect(screen.getByText("100,000.00")).toBeVisible();
    expect(screen.getByText("Not in the totals. Paper or test balance, kept apart from real money.")).toBeVisible();
    expect((await axe(screen.getByRole("dialog"))).violations).toEqual([]);
  });

  it("refuses evidence that adds or silently drops an account it marks as left out", async () => {
    const user = userEvent.setup();
    const [first, second, third] = usd.accounts;
    const marked = { ...usd, accounts: [first, { ...second, leftOutReason: "Paper" }, third] };
    get.mockResolvedValueOnce({ ...evidence, notes: ["1 left out"], currencies: [marked] })
      .mockResolvedValueOnce({ ...evidence, currencies: [{ ...marked, cashCount: 1, latestObservationDate: day }] });
    render(<ReportingCutCashBasis cut={published("Fund 8")} />);
    await user.click(screen.getByRole("button"));
    expect(await screen.findByRole("alert")).toHaveTextContent("Could not verify");
    await user.click(screen.getByText("Retry"));
    await waitFor(() => expect(get).toHaveBeenCalledTimes(2));
    expect(await screen.findByRole("alert")).toHaveTextContent("Could not verify");
  });

  it.each([403, 422])("fails closed on %i, retries and distinguishes an empty population", async status => {
    const user = userEvent.setup();
    get.mockRejectedValueOnce(new ApiError({ path: "/", status }))
      .mockResolvedValueOnce({ ...evidence, currencies: [] });
    render(<ReportingCutCashBasis cut={published("Fund 8")} />);
    await user.click(screen.getByRole("button"));
    expect(await screen.findByRole("alert")).toHaveTextContent(status === 403 ? "Access" : "500");
    await user.click(screen.getByText("Retry"));
    expect(await screen.findByText(/No active accounts/)).toBeVisible();
    expect(screen.getByRole("button", { name: "Refresh balances" })).toHaveFocus();
  });

  it.each([{ ...evidence, fundProfileId: "other" }, { ...evidence, currencies: [{ ...usd, settlementCount: 2 }] }])(
    "clears the last result when a refresh returns mismatched evidence", async invalid => {
      const user = userEvent.setup();
      get.mockResolvedValueOnce(evidence).mockResolvedValueOnce(invalid);
      render(<ReportingCutCashBasis cut={published("Fund 8")} />);
      await user.click(screen.getByRole("button"));
      await user.click(await screen.findByText("Refresh balances"));
      expect(await screen.findByRole("alert")).toHaveTextContent("Could not verify");
      expect(screen.getByRole("button", { name: "Retry" })).toHaveFocus();
      expect(screen.queryByText("USD")).toBeNull();
    });

  it("aborts an unfinished read when the cut is replaced", async () => {
    const user = userEvent.setup();
    get.mockReturnValue(new Promise(() => {}));
    const { rerender } = render(<ReportingPortfolioCuts cuts={[published("Fund 8")]} />);
    await user.click(screen.getByRole("button"));
    expect(screen.getByText(/Loading account evidence/)).toBeVisible();
    rerender(<ReportingPortfolioCuts cuts={[published("Fund 9")]} />);
    expect(get.mock.calls[0][1]?.signal?.aborted).toBe(true);
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(get).toHaveBeenCalledTimes(1);
  });
});
