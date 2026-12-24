import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import * as api from "@/lib/api/posted-price-changes.api";
import type { PostedPriceChange, PostedPriceChangeReport, ResearchUsingPrice } from "@/lib/api/posted-price-changes.api";
import { reproduceStrategyBuilderEvidence } from "@/lib/api/strategy-builder.api";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import { BOOK_ID, ledgerBook } from "@/screens/accounting-trial-balance-file.fixtures";
import { PostedPriceChangesScreen } from "@/screens/posted-price-changes-screen";
import { renderWithRouter } from "@/test/render";

vi.mock("@/lib/api/posted-price-changes.api", () => ({ getPostedPriceChanges: vi.fn(), acceptPostedPriceChange: vi.fn(), getResearchUsingPrice: vi.fn() }));
vi.mock("@/lib/api/strategy-builder.api", async (importOriginal) => ({ ...(await importOriginal<typeof import("@/lib/api/strategy-builder.api")>()), reproduceStrategyBuilderEvidence: vi.fn() }));
vi.mock("@/lib/ledger-reports-api", async (importOriginal) => ({ ...(await importOriginal<typeof import("@/lib/ledger-reports-api")>()), getLedgerBooks: vi.fn() }));

const mocked = vi.mocked(api);
const change = (overrides: Partial<PostedPriceChange> = {}): PostedPriceChange => ({
  changeKey: "key-aapl", kind: "PriceChanged", journalEntryId: "journal-1", symbol: "AAPL", securityId: null, financialAccountId: "acct-1", valuationDate: "2026-07-15",
  postedPrice: 100, postedObservedOn: "2026-07-14", postedSource: "alpaca", newPrice: 101.25, newObservedOn: "2026-07-15", newSource: "alpaca", sourcesDiffer: false,
  postedAmount: 250, currency: "USD", periodState: "Open", periodLabel: "July 2026", periodId: "2026-07", review: null, correction: null, ...overrides
});
const report = (overrides: Partial<PostedPriceChangeReport> = {}): PostedPriceChangeReport => ({
  checkedAtUtc: "2026-08-01T09:00:00Z", fundProfileId: "fund-alpha", ledgerBookId: BOOK_ID, bookName: "Alpha primary", from: "2026-07-01", to: "2026-07-31",
  isComplete: true, problems: [], postedPriceCount: 3, unchangedCount: 2, changes: [change()], canReview: true, ...overrides
});
const research = (overrides: Partial<ResearchUsingPrice> = {}): ResearchUsingPrice => ({
  id: "strategy-builder-research:trend/ev-1", kind: "Backtest", name: "Trend study", recordedAtUtc: "2026-07-20T09:00:00Z", from: "2026-01-01", to: "2026-07-20",
  symbolRecorded: true, finished: true, runId: null, definitionId: "trend", evidenceId: "ev-1", canRunAgain: true, ...overrides
});

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getLedgerBooks).mockResolvedValue([ledgerBook]);
  mocked.getPostedPriceChanges.mockResolvedValue(report());
  mocked.getResearchUsingPrice.mockResolvedValue({ symbol: "AAPL", dates: ["2026-07-15"], isComplete: true, problems: [], research: [] });
});

async function check() {
  const view = renderWithRouter(<PostedPriceChangesScreen />, { initialEntries: [`/accounting/price-changes?ledgerBookId=${BOOK_ID}`] });
  fireEvent.click(await screen.findByRole("button", { name: "Check prices" }));
  await waitFor(() => expect(mocked.getPostedPriceChanges).toHaveBeenCalledTimes(1));
  return view;
}
const open = async () => fireEvent.click(await screen.findByRole("button", { name: "Review AAPL, valued 2026-07-15" }));

describe("PostedPriceChangesScreen", () => {
  it("checks only when asked, then shows each change with its posted amount, source, book and period", async () => {
    const { container } = await check();
    const table = await screen.findByRole("table", { name: "Prices changed after posting" });
    const row = within(table).getByRole("row", { name: /AAPL/ });
    for (const text of ["2026-07-15", "alpaca", "Alpha primary", "July 2026", "Open", "Needs review"]) expect(within(row).getByText(text)).toBeInTheDocument();
    expect(row).toHaveTextContent("100");
    expect(row).toHaveTextContent("101.25");
    expect(row).toHaveTextContent("250.00 USD");
    expect(mocked.getResearchUsingPrice).not.toHaveBeenCalled();
    await open();
    expect(await screen.findByRole("link", { name: "Open period work" })).toHaveAttribute("href",
      `/accounting/workflow?fundProfileId=fund-alpha&ledgerBookId=${BOOK_ID}&periodId=2026-07`);
    expect(screen.getByText(/no page here can value 2026-07-15 again/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("says nothing was checked before the first check", async () => {
    renderWithRouter(<PostedPriceChangesScreen />, { initialEntries: [`/accounting/price-changes?ledgerBookId=${BOOK_ID}`] });
    expect(await screen.findByText("These dates have not been checked yet.")).toBeInTheDocument();
    expect(mocked.getPostedPriceChanges).not.toHaveBeenCalled();
  });

  it("never reads an incomplete or failed check as a clean result", async () => {
    mocked.getPostedPriceChanges.mockResolvedValueOnce(report({ isComplete: false, problems: ["The ledger could not be read."], changes: [] }));
    await check();
    expect(await screen.findByText("This check is incomplete")).toBeInTheDocument();
    expect(screen.getByText(/The ledger could not be read\./)).toBeInTheDocument();
    expect(screen.getByText("None found so far, but the check is incomplete.")).toBeInTheDocument();
    expect(screen.queryByText("No posted price has changed")).not.toBeInTheDocument();

    mocked.getPostedPriceChanges.mockRejectedValueOnce(new ApiError({ path: "/p", status: 501 }));
    fireEvent.click(screen.getByRole("button", { name: "Check prices" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("This check is incomplete: posted prices could not be compared");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("sends a locked period to prior-period adjustments", async () => {
    mocked.getPostedPriceChanges.mockResolvedValue(report({ changes: [change({ periodState: "HardClosed", postedAmount: null })] }));
    await check();
    const table = await screen.findByRole("table", { name: "Prices changed after posting" });
    expect(within(table).getByText("Closed and locked")).toBeInTheDocument();
    expect(within(table).getByText("The journal's amount cannot be tied to this price alone.")).toBeInTheDocument();
    await open();
    expect(await screen.findByText(/stays closed/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open prior-period adjustments" })).toBeInTheDocument();
  });

  it("does not offer a prior-period adjustment while a closed period is not locked", async () => {
    mocked.getPostedPriceChanges.mockResolvedValue(report({ changes: [change({ periodState: "SoftClosed" })] }));
    await check();
    expect(within(await screen.findByRole("table", { name: "Prices changed after posting" })).getByText("Closed")).toBeInTheDocument();
    await open();
    expect(await screen.findByText(/closed but not locked, so the price cannot be corrected yet. A closed period cannot be opened again/)).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Open prior-period adjustments" })).not.toBeInTheDocument();
  });

  it.each([
    { periodState: "JournalLocked", label: "Open, posting locked", note: /a close locked this posting/ },
    { periodState: "DateLocked", label: "Open, date locked", note: /another locked period of this book covers the same date/ }
  ] as const)("explains an open period that cannot take the correction ($periodState)", async ({ periodState, label, note }) => {
    mocked.getPostedPriceChanges.mockResolvedValue(report({ changes: [change({ periodState })] }));
    await check();
    expect(within(await screen.findByRole("table", { name: "Prices changed after posting" })).getByText(label)).toBeInTheDocument();
    await open();
    expect(await screen.findByText(note)).toBeInTheDocument();
    expect(screen.queryByText(/reopened|cannot be opened again/)).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Open prior-period adjustments" })).not.toBeInTheDocument();
  });

  it("says a correction being reversed still counts", async () => {
    mocked.getPostedPriceChanges.mockResolvedValue(report({ changes: [change({ periodState: "HardClosed",
      correction: { journalEntryId: "journal-2", state: "Posted", isPeriodEndReversal: false, periodId: "2026-08", isBeingUndone: true } })] }));
    await check();
    await open();
    expect(await screen.findByText(/It still counts until that is posted, so do not make another adjustment/)).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Open prior-period adjustments" })).not.toBeInTheDocument();
  });

  it.each([
    { state: "Posted", isPeriodEndReversal: false, status: "Correction posted", summary: "Every changed price has been reviewed or corrected", link: "Open the posted correction", canAccept: false },
    { state: "InProgress", isPeriodEndReversal: false, status: "Correction in progress", summary: "1 posted price needs review", link: "Open the drafted correction", canAccept: true },
    { state: "Posted", isPeriodEndReversal: true, status: "Needs review", summary: "1 posted price needs review", link: "Open the period-end reversal", canAccept: true }
  ] as const)("shows an existing adjustment ($status, $link) instead of offering another", async ({ state, isPeriodEndReversal, status, summary, link, canAccept }) => {
    mocked.getPostedPriceChanges.mockResolvedValue(report({ changes: [change({ periodState: "HardClosed",
      correction: { journalEntryId: "journal-2", state, isPeriodEndReversal, periodId: "2026-08" } })] }));
    await check();
    expect(within(await screen.findByRole("table", { name: "Prices changed after posting" })).getByText(status)).toBeInTheDocument();
    expect(screen.getByText(summary)).toBeInTheDocument();
    await open();
    expect(await screen.findByRole("link", { name: link })).toHaveAttribute("href", expect.stringContaining("periodId=2026-08&journalEntryId=journal-2"));
    expect(screen.queryByRole("link", { name: "Open prior-period adjustments" })).not.toBeInTheDocument();
    expect(screen.queryAllByRole("button", { name: "Accept as posted" })).toHaveLength(canAccept ? 1 : 0);
  });

  it("records a reason for exactly the change shown", async () => {
    const shown = report();
    mocked.getPostedPriceChanges.mockResolvedValue(shown);
    mocked.acceptPostedPriceChange.mockResolvedValue({ changeKey: "key-aapl", reason: "Below tolerance", reviewedBy: "controller", reviewedAtUtc: "2026-08-01T10:00:00Z" });
    await check();
    await open();
    expect(await screen.findByRole("button", { name: "Accept as posted" })).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Reason"), { target: { value: " Below tolerance " } });
    fireEvent.click(screen.getByRole("button", { name: "Accept as posted" }));
    expect(await screen.findByText(/Accepted as posted by controller/)).toBeInTheDocument();
    expect(mocked.acceptPostedPriceChange).toHaveBeenCalledWith(shown, shown.changes[0], "Below tolerance");
    expect(screen.getByText("Every changed price has been reviewed or corrected")).toBeInTheDocument();
  });

  it("offers no acceptance to a reader or for a price the source no longer returns", async () => {
    mocked.getPostedPriceChanges.mockResolvedValue(report({ canReview: false }));
    await check();
    await open();
    expect(await screen.findByText("Accepting a posted price needs Manage ledger reports.")).toBeInTheDocument();
    mocked.getPostedPriceChanges.mockResolvedValue(report({ changes: [change({ kind: "MarkUnavailable", newPrice: null, newSource: null })], isComplete: false }));
    fireEvent.click(screen.getByRole("button", { name: "Check prices" }));
    await waitFor(() => expect(screen.getByText("Could not compare")).toBeInTheDocument());
    await open();
    expect(await screen.findByText(/no new price to accept/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Accept as posted" })).not.toBeInTheDocument();
  });

  it("lists dependent research as unknown and reruns only on request", async () => {
    mocked.getResearchUsingPrice.mockResolvedValue({ symbol: "AAPL", dates: [], isComplete: false, problems: ["Backtest history could not be fully read."],
      research: [research(), research({ id: "strategy-run:r1", name: "Momentum", runId: "r1", definitionId: null, evidenceId: null, canRunAgain: false })] });
    vi.mocked(reproduceStrategyBuilderEvidence).mockResolvedValue({ status: "Recorded", check: {
      checkId: "c1", evidenceId: "ev-1", checkedAt: "2026-08-01T10:00:00Z", checkedBy: "r", outcome: "Diverged", detail: "Something the run reads has changed.", recordedNetPnl: 10, observedNetPnl: 12 } });
    await check();
    await open();
    const table = await screen.findByRole("table", { name: "Research that used this price" });
    expect(mocked.getResearchUsingPrice).toHaveBeenCalledWith("AAPL", ["2026-07-14", "2026-07-15"], expect.anything());
    expect(within(table).getAllByText("Unknown until run again")).toHaveLength(2);
    expect(screen.getByText("This list is incomplete")).toBeInTheDocument();
    expect(within(table).getByRole("link", { name: "Momentum" })).toHaveAttribute("href", "/strategy/run-ledger?runId=r1");
    expect(within(table).getByRole("link", { name: "Trend study" })).toHaveAttribute("href", "/strategy/builder?definitionId=trend");
    expect(reproduceStrategyBuilderEvidence).not.toHaveBeenCalled();

    const buttons = within(table).getAllByRole("button", { name: /^Run .* again$/ });
    expect(buttons).toHaveLength(1);
    fireEvent.click(buttons[0]!);
    expect(await within(table).findByText("Diverged")).toBeInTheDocument();
    expect(reproduceStrategyBuilderEvidence).toHaveBeenCalledExactlyOnceWith("trend", "ev-1");
    expect(within(table).getAllByText("Unknown until run again")).toHaveLength(1);
  });

  it("says when research may not be read instead of listing none", async () => {
    mocked.getResearchUsingPrice.mockRejectedValue(new ApiError({ path: "/r", status: 403 }));
    await check();
    await open();
    expect(await screen.findByText("Permission required")).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Research that used this price" })).not.toBeInTheDocument();
  });
});
