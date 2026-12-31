import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import * as ledger from "@/lib/ledger-reports-api";
import type { LedgerMonthClose, LedgerMonthCloseCheck } from "@/types/ledger-month-close";
import { MonthClosePanel } from "./accounting-screen.month-close";
import { targetBook } from "./accounting-screen.prepare-next-period.test-fixtures";

vi.mock("@/lib/ledger-reports-api", () => ({ getLedgerBooks: vi.fn(), getLedgerPeriods: vi.fn() }));

const fetchMock = vi.fn<typeof fetch>();
const route = `/api/ledger/books/${targetBook.ledgerBookId}/month-close`;
const check = (key: string, status: LedgerMonthCloseCheck["status"], summary: string, items: string[] = [], count = items.length): LedgerMonthCloseCheck =>
  ({ key, status, summary, items, count });
const base: LedgerMonthClose = {
  ledgerBookId: targetBook.ledgerBookId, bookName: "Entity book", fundProfileId: "synthetic-entity", currency: "USD", periodId: "period-1", status: "NeedsWork", openChecks: 5,
  periods: [{ periodId: "period-1", label: "January 2026", startDate: "2026-01-01", endDate: "2026-01-31", status: "Open" },
    { periodId: "period-2", label: "February 2026", startDate: "2026-02-01", endDate: "2026-02-28", status: "Open" }],
  accounts: [{ accountId: "account-1", displayName: "Synthetic account", institution: "Synthetic broker", entityId: "entity-1",
    checks: [check("statements", "Open", "No statement is expected for this account yet."), check("trades", "Open", "9 trades are not in the books yet.", ["2026-01-05 bought 1 ABC: ready to post"], 9),
      check("opening", "Done", "The books of this account start on 2026-01-01.")] }],
  bookChecks: [check("soft-close", "Open", "The month is still open for posting."), check("trial-balance", "NotChecked", "Checked once closed."), check("sign-offs", "Open", "Not started.")],
  trialBalance: null, notes: [], canManage: true
};
const settled: LedgerMonthClose = { ...base, openChecks: 3, accounts: [{ ...base.accounts[0], checks: [check("statements", "Done", "Every expected statement is here.")] }] };
const response = (body: unknown, status = 200) => new Response(body === null ? null : JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
const gap = { id: "gap-1", kind: "Gap", start: "2026-01-20", end: "2026-01-31", disposition: null };
const coverage = { id: "snapshot-1", rows: [{ expectation: { source: { accountId: "account-1", dataset: "Activity" } }, exceptions: [gap, { ...gap, id: "gap-0", disposition: {} }] },
  { expectation: { source: { accountId: "other", dataset: "Cash" } }, exceptions: [{ ...gap, id: "gap-2" }] }] };

beforeEach(() => {
  fetchMock.mockReset();
  vi.stubGlobal("fetch", fetchMock);
  vi.mocked(ledger.getLedgerBooks).mockResolvedValue([targetBook]);
});
afterEach(() => vi.unstubAllGlobals());

async function openMonth() {
  const user = userEvent.setup();
  render(<MemoryRouter><MonthClosePanel /></MemoryRouter>);
  expect(fetchMock).not.toHaveBeenCalled();
  await user.click(screen.getByRole("button", { name: "Check the month" }));
  await screen.findByRole("combobox", { name: "Month" });
  return user;
}

it("lists what is left, how much more there is, and where to settle it", async () => {
  fetchMock.mockResolvedValueOnce(response(base)).mockResolvedValueOnce(response({ ...settled, periodId: "period-2" }));
  const user = await openMonth();

  expect(screen.getByText("5 things left before this month can be locked")).toBeInTheDocument();
  const account = screen.getByRole("region", { name: /Synthetic account/ });
  expect(within(account).getByText("And 8 more.")).toBeInTheDocument();
  expect(within(account).getByRole("link", { name: "Import or review statements" })).toHaveAttribute("href",
    `/accounting/statement-import?fundProfileId=synthetic-entity&ledgerBookId=${targetBook.ledgerBookId}&periodId=period-1&fundAccountId=account-1&entityId=entity-1`);
  expect(screen.getByRole("button", { name: "Close the month to posting" })).toBeDisabled();
  await user.selectOptions(screen.getByRole("combobox", { name: "Month" }), "period-2");
  expect(await screen.findByText("Every expected statement is here.")).toBeInTheDocument();
  expect(fetchMock.mock.calls.map(call => call[0])).toEqual([route, `${route}?periodId=period-2`]);
});

it("lists the statements an account needs", async () => {
  fetchMock.mockResolvedValueOnce(response(base)).mockResolvedValueOnce(response({ detail: "none" }, 404)).mockResolvedValueOnce(response(settled));
  const user = await openMonth();
  await user.click(screen.getByRole("button", { name: "List or accept statements" }));
  await user.click(screen.getByRole("checkbox", { name: "Holdings" }));
  await user.click(screen.getByRole("button", { name: "List these statements" }));

  expect(await screen.findByText("Every expected statement is here.")).toBeInTheDocument();
  const [url, init] = fetchMock.mock.calls[2];
  expect(url).toBe(`${route}/expected-statements`);
  expect(JSON.parse(String(init?.body))).toEqual({ accountId: "account-1", periodId: "period-1", datasets: ["Activity", "Cash"] });
});

it("accepts only this account's open gap, and only with a reason", async () => {
  fetchMock.mockResolvedValueOnce(response(base)).mockResolvedValueOnce(response(coverage)).mockResolvedValueOnce(response(null, 204)).mockResolvedValueOnce(response(settled));
  const user = await openMonth();
  await user.click(screen.getByRole("button", { name: "List or accept statements" }));
  const accept = await screen.findByRole("button", { name: /^Accept Activity, 2026-01-20 to 2026-01-31/ });
  expect(screen.getAllByRole("button", { name: /^Accept / })).toHaveLength(1);
  expect(accept).toBeDisabled();
  await user.type(screen.getByRole("textbox", { name: "Reason for accepting a gap" }), "No activity after the 19th.");
  await user.click(accept);

  expect(await screen.findByText("Every expected statement is here.")).toBeInTheDocument();
  expect(JSON.parse(String(fetchMock.mock.calls[2][1]?.body))).toEqual({ snapshotId: "snapshot-1", exceptionId: "gap-1", rationale: "No activity after the 19th." });
});

it("closes a settled month to posting only after a confirmation", async () => {
  const closed: LedgerMonthClose = { ...settled, status: "ReadyToLock", openChecks: 0, periods: [{ ...base.periods[0], status: "SoftClosed" }],
    bookChecks: [check("trial-balance", "Done", "Debits equal credits.")], trialBalance: { debits: "5000000000000000.01", credits: "5000000000000000.01", tied: true } };
  fetchMock.mockResolvedValueOnce(response(settled)).mockResolvedValueOnce(response({})).mockResolvedValueOnce(response(closed));
  const user = await openMonth();
  await user.click(screen.getByRole("button", { name: "Close the month to posting" }));
  expect(fetchMock).toHaveBeenCalledTimes(1);
  await user.click(screen.getByRole("button", { name: "Close to posting" }));

  expect(await screen.findByText("Ready to lock")).toBeInTheDocument();
  expect(screen.getByText(/Debits 5,000,000,000,000,000\.01 USD/)).toBeInTheDocument();
  expect(fetchMock.mock.calls[1][0]).toBe("/api/ledger/periods/period-1/close");
  expect(JSON.parse(String(fetchMock.mock.calls[1][1]?.body))).toMatchObject({ closeKind: "SoftClose" });
  expect(screen.queryByRole("button", { name: /to posting/ })).not.toBeInTheDocument();
});

it("keeps a running month open and offers readers no changes", async () => {
  fetchMock.mockResolvedValueOnce(response({ ...settled, notes: ["The month ends on 2026-01-31."] })).mockResolvedValueOnce(response({ ...base, canManage: false }));
  const user = await openMonth();
  expect(screen.getByRole("button", { name: "Close the month to posting" })).toBeDisabled();
  await user.click(screen.getByRole("button", { name: "Check again" }));
  expect(await screen.findByText("5 things left before this month can be locked")).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /to posting|List or accept/ })).not.toBeInTheDocument();
});

it("refuses a month that calls itself ready with open checks", async () => {
  fetchMock.mockResolvedValueOnce(response({ ...base, status: "ReadyToLock" }));
  const user = userEvent.setup();
  render(<MemoryRouter><MonthClosePanel /></MemoryRouter>);
  await user.click(screen.getByRole("button", { name: "Check the month" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("could not be read");
  expect(screen.queryByText("Ready to lock")).not.toBeInTheDocument();
});
