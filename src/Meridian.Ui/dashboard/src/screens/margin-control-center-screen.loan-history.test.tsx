import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { useState } from "react";
import { describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { downloadCsv } from "@/lib/csv";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import { accountNotes, loanDayRows, MarginLoanHistoryPanel } from "@/screens/margin-control-center-screen.loan-history";
import { renderWithRouter } from "@/test/render";
import type { MarginLoanAccountHistory, MarginLoanDay, MarginLoanHistory } from "@/types/margin-loan-history.types";

vi.mock("@/lib/csv", async importOriginal => ({ ...await importOriginal<typeof import("@/lib/csv")>(), downloadCsv: vi.fn(() => true) }));

const noRate = "No borrowing rate is shown. The broker's charge does not say which days it covers, and a rate needs a loan balance for each of those days.";
const shortNote = "The account had short positions. Cash from short sales can hide part of a loan.";

function day(date: string, loan: string | null, more: Partial<MarginLoanDay> = {}): MarginLoanDay {
  return { date, loan, currency: "USD", reportedAt: `${date}T21:05:00Z`, reportCount: 1, isComplete: true, notes: [], ...more };
}

const alpaca: MarginLoanAccountHistory = {
  fundAccountId: "11111111-1111-4111-8111-111111111111", providerId: "alpaca", externalAccountId: "PA-1", environment: "Live",
  firstRecordedDate: "2026-12-18", lastRecordedDate: "2026-12-22", daysRecorded: 4, daysWithLoanFigure: 3, daysInWindow: 6, longestGapDays: 1,
  earlierRecordsExist: false, historyReadable: true, unreadableLineCount: 0,
  days: [
    day("2026-12-18", "0"),
    day("2026-12-19", "0.004"),
    day("2026-12-20", null, { notes: ["The report did not show whether there was a loan."] }),
    day("2026-12-22", "50000.1", { reportCount: 2, notes: [shortNote] })
  ]
};
const neverSynced: MarginLoanAccountHistory = {
  ...alpaca, fundAccountId: "22222222-2222-4222-8222-222222222222", providerId: "ibkr", externalAccountId: "U200",
  firstRecordedDate: null, lastRecordedDate: null, daysRecorded: 0, daysWithLoanFigure: 0, daysInWindow: 0, longestGapDays: 0, days: []
};
const history: MarginLoanHistory = {
  generatedAt: "2026-12-23T09:00:00Z", from: "2026-09-23", to: "2026-12-23", accounts: [alpaca, neverSynced],
  rateUnavailableReason: noRate,
  notes: ["Each figure is the last report received that day, not a closing balance. Days are UTC dates."]
};

const table = (name: string) => screen.findByRole("table", { name });
const row = (within_: HTMLElement, text: string) => {
  const found = within(within_).getAllByRole("row").find(candidate => candidate.textContent?.includes(text));
  if (!found) throw new Error(`No row containing ${text}`);
  return found;
};
const open = (load: unknown) => renderWithRouter(<MarginLoanHistoryPanel api={{ load: load as never }} />);

function RefreshHarness({ load }: { load: unknown }) {
  const [sequence, setSequence] = useState(0);
  return <GlobalRefreshProvider sequence={sequence}>
    <button type="button" onClick={() => setSequence(value => value + 1)}>Header refresh</button>
    <MarginLoanHistoryPanel api={{ load: load as never }} />
  </GlobalRefreshProvider>;
}

describe("recorded loan balances", () => {
  it("shows the latest loan, its time and how many days were recorded, and no rate", async () => {
    open(vi.fn().mockResolvedValue(history));

    const accounts = await table("Recorded loan balances by account");
    const first = row(accounts, "alpaca · PA-1");
    expect(first).toHaveTextContent("50,000.10 USD");
    expect(first).toHaveTextContent("Dec 22, 2026, 21:05 UTC");
    expect(first).toHaveTextContent("2026-12-18");
    expect(first).toHaveTextContent("Reports on 4 of 6 days, loan figure on 3");
    expect(first).toHaveTextContent("1 day");
    const second = row(accounts, "ibkr · U200");
    expect(second).toHaveTextContent("No report");
    expect(second).not.toHaveTextContent("0.00");
    const card = screen.getByRole("region", { name: "Recorded loan balances" });
    expect(card).toHaveTextContent(noRate);
    expect(card.textContent).not.toMatch(/%|average|annual/i);
    expect(screen.queryByText(/No loan balance is recorded yet/)).not.toBeInTheDocument();
  });

  it("shows what limits the latest loan before any days are opened", async () => {
    const zero = day("2026-12-22", "0", { notes: [shortNote] });
    open(vi.fn().mockResolvedValue({ ...history, accounts: [{ ...alpaca, days: [zero] }, neverSynced] }));

    const accounts = await table("Recorded loan balances by account");
    expect(row(accounts, "alpaca · PA-1")).toHaveTextContent("0.00 USD");
    expect(row(accounts, "alpaca · PA-1")).toHaveTextContent(shortNote);
    expect(row(accounts, "ibkr · U200")).toHaveTextContent("No account report was recorded on these dates.");
    expect(accountNotes(alpaca)).toBe(shortNote);
    expect(accountNotes({ ...alpaca, historyReadable: false })).toContain("Part of the record could not be read");
  });

  it("does not count reports without a loan figure as recorded loans", async () => {
    const days = [day("2026-12-21", null), day("2026-12-22", null)];
    const noFigures = { ...alpaca, days, daysRecorded: 2, daysWithLoanFigure: 0, daysInWindow: 2, longestGapDays: 0 };
    const allFigures = { ...neverSynced, days, daysRecorded: 2, daysWithLoanFigure: 2, daysInWindow: 2 };
    open(vi.fn().mockResolvedValue({ ...history, accounts: [noFigures, allFigures] }));

    const accounts = await table("Recorded loan balances by account");
    expect(row(accounts, "alpaca · PA-1")).toHaveTextContent("Reports on 2 of 2 days, loan figure on 0");
    expect(row(accounts, "ibkr · U200")).toHaveTextContent("Reports on 2 of 2 days");
    expect(row(accounts, "ibkr · U200")).not.toHaveTextContent("loan figure on");
  });

  it("names the fund account when one broker account is linked to two", async () => {
    const other = { ...alpaca, fundAccountId: "33333333-3333-4333-8333-333333333333", days: [day("2026-12-22", "7")] };
    open(vi.fn().mockResolvedValue({ ...history, accounts: [alpaca, other, neverSynced] }));

    const accounts = await table("Recorded loan balances by account");
    const name = `alpaca · PA-1 · fund account ${other.fundAccountId}`;
    expect(row(accounts, name)).toHaveTextContent("7.00 USD");
    expect(row(accounts, `alpaca · PA-1 · fund account ${alpaca.fundAccountId}`)).toHaveTextContent("50,000.10 USD");
    expect(row(accounts, "ibkr · U200")).not.toHaveTextContent("fund account");
    await userEvent.click(screen.getByRole("button", { name: `Show days for ${name}` }));
    expect(row(await table(`Recorded days for ${name}`), "2026-12-22")).toHaveTextContent("7.00 USD");
  });

  it("puts the notes, the coverage and the fund account in the export", async () => {
    const other = { ...alpaca, fundAccountId: "33333333-3333-4333-8333-333333333333" };
    open(vi.fn().mockResolvedValue({ ...history, accounts: [alpaca, other] }));
    await table("Recorded loan balances by account");
    await userEvent.click(screen.getAllByRole("button", { name: "Export CSV", hidden: true })[0]);

    await waitFor(() => expect(downloadCsv).toHaveBeenCalledOnce());
    const csv = vi.mocked(downloadCsv).mock.calls[0][1];
    expect(csv.split("\n")[0]).toContain("Currency");
    expect(csv).toContain(shortNote);
    expect(csv).toContain("Reports on 4 of 6 days, loan figure on 3");
    for (const account of [alpaca, other]) expect(csv).toContain(`alpaca · PA-1 · fund account ${account.fundAccountId}`);
  });

  it("lists each day and keeps zero, unreported and unrecorded apart", async () => {
    open(vi.fn().mockResolvedValue(history));
    await userEvent.click(await screen.findByRole("button", { name: "Show days for alpaca · PA-1" }));

    const days = await table("Recorded days for alpaca · PA-1");
    expect(row(days, "2026-12-18")).toHaveTextContent("0.00 USD");
    expect(row(days, "2026-12-19")).toHaveTextContent("0.004 USD");
    expect(row(days, "2026-12-20")).toHaveTextContent("No loan figure");
    expect(row(days, "2026-12-20")).not.toHaveTextContent("0.00");
    expect(row(days, "2026-12-21")).toHaveTextContent("No report");
    expect(row(days, "2026-12-21")).toHaveTextContent("No account report was recorded this day.");
    expect(row(days, "2026-12-22")).toHaveTextContent(shortNote);
    expect(row(days, "2026-12-23")).toHaveTextContent("No report");

    await userEvent.click(screen.getByRole("button", { name: "Hide days for alpaca · PA-1" }));
    expect(screen.queryByRole("table", { name: "Recorded days for alpaca · PA-1" })).not.toBeInTheDocument();
  });

  it("starts at the first requested day when earlier records exist", () => {
    const rows = loanDayRows({ ...alpaca, earlierRecordsExist: true, daysInWindow: 92 }, "2026-09-23");

    expect(rows).toHaveLength(92);
    expect(rows.at(-1)).toMatchObject({ date: "2026-09-23", report: null, missing: "No report" });
    expect(rows[0].date).toBe("2026-12-23");
  });

  it("says the record has not started, instead of showing zero", async () => {
    open(vi.fn().mockResolvedValue({ ...history, accounts: [neverSynced] }));

    expect(await screen.findByText("No loan balance is recorded yet. The next account sync starts the record.")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Recorded loan balances" })).not.toHaveTextContent("0.00");
  });

  it("calls missing days unknown when part of the record cannot be read", async () => {
    open(vi.fn().mockResolvedValue({ ...history, accounts: [{ ...alpaca, historyReadable: false, unreadableLineCount: 1 }] }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Affected: alpaca · PA-1. Missing days there are unknown");
    await userEvent.click(screen.getByRole("button", { name: "Show days for alpaca · PA-1" }));
    const days = await table("Recorded days for alpaca · PA-1");
    expect(row(days, "2026-12-21")).toHaveTextContent("Unknown");
    expect(row(days, "2026-12-21")).not.toHaveTextContent("No report");
    expect(row(days, "2026-12-22")).toHaveTextContent("50,000.10 USD");
  });

  it("keeps the last figures after a failed refresh and says so", async () => {
    const load = vi.fn().mockResolvedValueOnce(history).mockRejectedValueOnce(new Error("Gateway timeout"));
    renderWithRouter(<RefreshHarness load={load} />);
    await table("Recorded loan balances by account");
    await userEvent.click(screen.getByRole("button", { name: "Header refresh" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("The last loaded figures are still shown; the refresh failed.");
    expect(screen.getByText("50,000.10 USD")).toBeInTheDocument();
  });

  it.each([401, 403])("clears the figures when access is refused with %i", async status => {
    const load = vi.fn().mockResolvedValueOnce(history).mockRejectedValueOnce(new ApiError({ path: "/api/portfolio/margin-loan-history", status }));
    renderWithRouter(<RefreshHarness load={load} />);
    await table("Recorded loan balances by account");
    await userEvent.click(screen.getByRole("button", { name: "Header refresh" }));

    expect(await screen.findByRole("alert")).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByText("50,000.10 USD")).not.toBeInTheDocument());
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("has no accessibility violations", async () => {
    const { container } = open(vi.fn().mockResolvedValue(history));
    await userEvent.click(await screen.findByRole("button", { name: "Show days for alpaca · PA-1" }));
    await table("Recorded days for alpaca · PA-1");

    expect((await axe(container)).violations).toHaveLength(0);
  });
});
