import { act, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Link, MemoryRouter } from "react-router-dom";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import type { CloseEvidence, LockedJournal } from "@/lib/api/month-close-evidence.api";
import * as ledger from "@/lib/ledger-reports-api";
import type { LedgerMonthClose } from "@/types/ledger-month-close";
import { AccountingScreen } from "./accounting-screen";
import { AccountingMonthRoute } from "./accounting-screen.close-landing";
import { MonthClosePanel } from "./accounting-screen.month-close";
import { targetBook, targetPeriod } from "./accounting-screen.prepare-next-period.test-fixtures";

vi.mock("@/lib/ledger-reports-api", () => ({ getLedgerBooks: vi.fn() }));
const fetchMock = vi.fn<typeof fetch>();
const { ledgerBookId } = targetBook;
const { periodId, startDate, endDate } = targetPeriod;
const periodVersion = "9007199254740993";
const sourceEventId = "12345678-1234-1234-1234-123456789012";
const period = { periodId, startDate, endDate, label: targetPeriod.label, version: periodVersion, status: "HardClosed" as const };
const month: LedgerMonthClose = {
  ledgerBookId, periodId, bookName: targetBook.displayName, currency: "USD", fundProfileId: targetBook.fundProfileId,
  status: "Locked", periods: [period, { ...period, periodId: "next", label: "November", status: "Open" }], accounts: [],
  bookChecks: [{ key: "trial-balance", summary: "Tied.", count: 0, items: [], status: "Done" }],
  openChecks: 0, notes: [], trialBalance: null, canManage: false
};
const amount = "9007199254740993.123456789";
const journal: LockedJournal = {
  journalEntryId: "30000000-0000-4000-8000-000000000001", periodId, sourceEventId, accountingDate: endDate,
  recordedAt: "2026-11-01T00:30:00Z", description: "Synthetic capital", accountingBasis: "Primary",
  accountingPolicyId: "policy", accountingPolicyVersion: "3", postingKind: "Originating",
  lines: [{ entryId: "30000000-0000-4000-8000-000000000002", account: "Cash", accountType: "Asset", debit: amount, credit: "0",
    currency: { transactionCurrency: "EUR", functionalCurrency: "USD", transactionDebit: amount, transactionCredit: "0", fxRateToFunctional: "1" } },
  { entryId: "30000000-0000-4000-8000-000000000003", account: "Capital", accountType: "Equity", debit: "0", credit: amount }]
};
const page: CloseEvidence = {
  ledgerBookId, periodId, periodVersion, startDate, endDate, closedAt: "2026-11-03T01:00:00Z", closedBy: "Synthetic controller",
  closeEventId: "40000000-0000-4000-8000-000000000001", contentHashSha256: "a".repeat(64), pageSize: 20, periodCount: 1, historyCount: 0,
  history: false, offset: 0, matchingCount: 1, journals: [journal]
};
const root = "/api/ledger/books/" + ledgerBookId;
const path = root + "/periods/" + periodId + "/month-close/evidence?periodVersion=" + periodVersion;
const lockLink = "/accounting/workflow?ledgerBookId=" + ledgerBookId + "&periodId=" + periodId + "&lockVersion=" + periodVersion + "#month-lock";
const checklistLink = lockLink.split("&lockVersion=")[0] + "#month-close";
const response = (data: unknown, status = 200) => new Response(JSON.stringify(data), { status, headers: { "Content-Type": "application/json" } });
beforeEach(() => {
  fetchMock.mockReset().mockResolvedValueOnce(response(month));
  vi.stubGlobal("fetch", fetchMock);
  vi.mocked(ledger.getLedgerBooks).mockResolvedValue([targetBook]);
});
afterEach(() => vi.unstubAllGlobals());

async function inspect() {
  const user = userEvent.setup();
  render(<MemoryRouter><MonthClosePanel /></MemoryRouter>);
  await user.click(screen.getByRole("button", { name: "Check the month" }));
  await user.click(await screen.findByRole("button", { name: "Inspect lock evidence" }));
  return user;
}

it("reads only the selected lock, shows both exact legs and keeps other periods separate", async () => {
  fetchMock.mockResolvedValueOnce(response(page)).mockResolvedValueOnce(response({ ...page, history: true, journals: [], matchingCount: 0 }));
  const user = await inspect();
  await user.click(await screen.findByText(/Synthetic capital/));
  expect(screen.getByText(/Synthetic controller/)).toBeInTheDocument();
  expect(screen.getByText(/did not retain currency evidence/)).toBeInTheDocument();
  expect(document.querySelector('time[datetime="' + page.closedAt + '"]')).toBeInTheDocument();
  expect(document.querySelector('time[datetime="' + journal.recordedAt + '"]')).toBeInTheDocument();
  const posted = screen.getByRole("link", { name: /Open current posted journal/ });
  expect(posted).toHaveAttribute("target", "_blank");
  expect(posted).toHaveAttribute("href", "/accounting/journal-entries/detail?ledgerBookId=" + ledgerBookId
    + "&periodId=" + periodId + "&journalEntryId=" + journal.journalEntryId);
  const lines = screen.getByRole("table", { name: /Locked lines/ });
  expect(within(lines).getAllByText("9,007,199,254,740,993.123456789")).toHaveLength(2);
  expect(within(lines).getByText(/EUR · Dr/)).toBeInTheDocument();
  expect(within(lines).getAllByText("Not available")).toHaveLength(2);
  await user.selectOptions(screen.getByLabelText("Journal population"), "history");
  expect(await screen.findByText("No journals from other periods were retained.")).toBeInTheDocument();
  expect(screen.queryByText(/Synthetic capital/)).toBeNull();
  expect(fetchMock.mock.calls.map(call => call[0])).toEqual([root + "/month-close", path + "&history=false&offset=0", path + "&history=true&offset=0"]);
  expect(fetchMock.mock.calls.every(call => !call[1]?.method || call[1]?.method === "GET")).toBe(true);
});

it("preserves a reference on denial, retries the same scope and clears a failed result", async () => {
  fetchMock.mockResolvedValueOnce(response(page)).mockResolvedValueOnce(response({}, 403))
    .mockResolvedValueOnce(response({ ...page, referenceId: sourceEventId }));
  const user = await inspect();
  await screen.findByText(/Synthetic capital/);
  const input = screen.getByLabelText(/Journal, line/);
  await user.type(input, "wrong");
  expect(screen.getByRole("button", { name: "Find journals" })).toBeDisabled();
  await user.clear(input);
  await user.paste(sourceEventId);
  await user.click(screen.getByRole("button", { name: "Find journals" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("permission");
  expect(input).toHaveValue(sourceEventId);
  expect(screen.queryByText(/Synthetic capital/)).toBeNull();
  await user.click(screen.getByRole("button", { name: "Retry evidence" }));
  await screen.findByText(/Synthetic capital/);
  expect(fetchMock.mock.calls[2][0]).toBe(path + "&history=false&offset=0&referenceId=" + sourceEventId);
  expect(fetchMock.mock.calls[3][0]).toBe(fetchMock.mock.calls[2][0]);
  const saved = screen.getByRole("link", { name: "Open this lock in a new tab" });
  expect(saved).toHaveAttribute("href", lockLink);
  expect(saved).toHaveAttribute("target", "_blank");
});

it.each([
  [409, page, "lock changed"], [404, page, "No snapshot"], [501, page, "retains snapshots"], [503, page, "service availability"],
  [200, { ...page, closedBy: {} }, "complete evidence"],
  [200, { ...page, closedAt: "2026-06-30" }, "complete evidence"],
  [200, { ...page, journals: [{ ...journal, periodId: "another" }] }, "complete evidence"],
  [200, { ...page, journals: [{ ...journal, lines: [journal.lines[0], { ...journal.lines[1], debit: "4" }] }] }, "complete evidence"],
  [200, { ...page, periodCount: 2, matchingCount: 2 }, "complete evidence"],
  [200, { ...page, journals: [{ ...journal, lines: [journal.lines[0], journal.lines[0]] }] }, "complete evidence"],
  [206, page, "complete evidence"], [200, { ...page, periodVersion: "4" }, "complete evidence"],
  [200, { ...page, ledgerBookId: "other" }, "complete evidence"],
  [200, { ...page, journals: [{ ...journal, lines: [journal.lines[0], { ...journal.lines[1], credit: 1 }] }] }, "complete evidence"]
] as const)("refuses partial, mismatched or unavailable evidence (%s)", async (status, body, reason) => {
  fetchMock.mockResolvedValueOnce(response(body, status));
  await inspect();
  expect(await screen.findByRole("alert")).toHaveTextContent(reason);
  expect(screen.queryByText(/Synthetic capital/)).toBeNull();
});

it("discards a late lock when the operator changes months", async () => {
  let complete!: (value: Response) => void;
  fetchMock.mockReturnValueOnce(new Promise(resolve => { complete = resolve; }))
    .mockResolvedValueOnce(response({ ...month, periodId: "next", status: "NeedsWork", notes: ["November is open."] }));
  const user = await inspect();
  await user.selectOptions(screen.getByRole("combobox", { name: "Month" }), "next");
  await screen.findByText("November is open.");
  expect(fetchMock.mock.calls[1][1]?.signal?.aborted).toBe(true);
  await act(async () => complete(response(page)));
  expect(screen.queryByText(/Synthetic capital/)).toBeNull();
});

it("reopens a Close hub link read-only and never switches to a default period on failure", async () => {
  const user = userEvent.setup();
  fetchMock.mockReset().mockResolvedValueOnce(response({}, 503)).mockResolvedValueOnce(response(month)).mockResolvedValueOnce(response(page));
  render(<MemoryRouter initialEntries={["/accounting/workflow?ledgerBookId=" + ledgerBookId + "&periodId=" + periodId + "#month-lock"]}>
    <MonthClosePanel initialBookId={ledgerBookId} />
  </MemoryRouter>);
  await user.click(await screen.findByRole("button", { name: "Check again" }));
  await screen.findByText(/Synthetic capital/);
  expect(fetchMock.mock.calls.slice(0, 2).map(call => call[0])).toEqual(Array(2).fill(root + "/month-close?periodId=" + periodId));
  expect(screen.queryByRole("button", { name: /posting/ })).toBeNull();
});

it("keeps pagination bound to one retained digest and the server's page size", async () => {
  const first = { ...page, pageSize: 1, periodCount: 2, matchingCount: 2 };
  const second = { ...first, offset: 1, journals: [{ ...journal, description: "Second journal", journalEntryId: sourceEventId }] };
  fetchMock.mockResolvedValueOnce(response(first)).mockResolvedValueOnce(response(second))
    .mockResolvedValueOnce(response({ ...first, contentHashSha256: "b".repeat(64) }));
  const user = await inspect();
  await user.click(await screen.findByRole("button", { name: "Next journals" }));
  expect(await screen.findByText(/Second journal/)).toBeInTheDocument();
  await user.click(screen.getByRole("button", { name: "Previous journals" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("complete evidence");
  expect(screen.queryByText(/Synthetic capital/)).toBeNull();
  expect(fetchMock.mock.calls.slice(1).map(call => call[0])).toEqual([0, 1, 0].map(offset => path + "&history=false&offset=" + offset));
});

it("uses the selected ledger period from Check the month and never carries it into a different book", async () => {
  const other = { ...targetBook, ledgerBookId: "20000000-0000-4000-8000-000000000002" };
  vi.mocked(ledger.getLedgerBooks).mockResolvedValue([targetBook, other]);
  fetchMock.mockResolvedValueOnce(response({ ...month, ledgerBookId: other.ledgerBookId }));
  const user = userEvent.setup();
  render(<MemoryRouter initialEntries={["/accounting/workflow?ledgerBookId=" + ledgerBookId + "&periodId=" + periodId + "#month-close"]}>
    <MonthClosePanel initialBookId={ledgerBookId} />
  </MemoryRouter>);
  await screen.findByRole("button", { name: "Inspect lock evidence" });
  expect(fetchMock.mock.calls[0][0]).toBe(root + "/month-close?periodId=" + periodId);
  await user.selectOptions(screen.getByRole("combobox", { name: "Ledger book" }), other.ledgerBookId);
  expect(fetchMock.mock.calls[1][0]).toBe("/api/ledger/books/" + other.ledgerBookId + "/month-close");
  expect(screen.getByText("Choose the ledger month")).toBeInTheDocument();
});

it("distinguishes an existing lock from an outstanding current check and keeps the exact month", async () => {
  const subject = "/accounting/workflow?ledgerBookId=" + ledgerBookId + "&periodId=" + periodId;
  const unresolved = { ...month, openChecks: 1, bookChecks: [{ ...month.bookChecks[0], status: "NotChecked", summary: "Unavailable." }] };
  fetchMock.mockReset().mockResolvedValueOnce(response(unresolved)).mockResolvedValueOnce(response(page))
    .mockResolvedValueOnce(response(unresolved));
  const user = userEvent.setup();
  render(<MemoryRouter initialEntries={[subject + "#month-lock"]}><MonthClosePanel initialBookId={ledgerBookId} /></MemoryRouter>);
  await screen.findByText(/Synthetic capital/);
  expect(screen.getByText("1 current check needs review")).toBeInTheDocument();
  const review = screen.getByRole("link", { name: "Review current checks for this month" });
  expect(review).toHaveAttribute("href", subject + "#month-close");
  await user.click(review);
  await screen.findByText("This month is locked");
  expect(fetchMock.mock.calls.at(-1)?.[0]).toBe(root + "/month-close?periodId=" + periodId);
  expect(screen.queryByText(/Synthetic capital/)).toBeNull();
});

it("does not auto-load the only accessible book when the requested one is missing", async () => {
  const foreign = "20000000-0000-4000-8000-000000000002";
  const user = userEvent.setup();
  render(<MemoryRouter initialEntries={["/accounting/workflow?ledgerBookId=" + foreign + "&periodId=" + periodId + "#month-close"]}>
    <MonthClosePanel initialBookId={foreign} />
  </MemoryRouter>);
  await screen.findByText(/requested book is unavailable/);
  expect(fetchMock).not.toHaveBeenCalled();
  await user.selectOptions(screen.getByLabelText("Ledger book"), ledgerBookId);
  await screen.findByRole("button", { name: "Inspect lock evidence" });
  expect(fetchMock.mock.calls[0][0]).toBe(root + "/month-close");
});

it("refuses duplicate period inputs before reading a book", () => {
  render(<MemoryRouter initialEntries={["/accounting/workflow?ledgerBookId=" + ledgerBookId + "&periodId=" + periodId + "&periodId=other#month-lock"]}>
    <MonthClosePanel initialBookId={ledgerBookId} />
  </MemoryRouter>);
  expect(screen.getByRole("alert")).toHaveTextContent("more than one book or month");
  expect(fetchMock).not.toHaveBeenCalled();
});

it("offers an explicit recovery when a linked month is no longer available in the selected book", async () => {
  fetchMock.mockReset().mockResolvedValueOnce(response({}, 404)).mockResolvedValueOnce(response(month));
  const user = userEvent.setup();
  render(<MemoryRouter initialEntries={["/accounting/workflow?ledgerBookId=" + ledgerBookId + "&periodId=" + periodId + "#month-close"]}>
    <MonthClosePanel initialBookId={ledgerBookId} />
  </MemoryRouter>);
  await user.click(await screen.findByRole("link", { name: "Choose another month in this book" }));
  await screen.findByRole("button", { name: "Inspect lock evidence" });
  expect(fetchMock.mock.calls.map(call => call[0])).toEqual([root + "/month-close?periodId=" + periodId, root + "/month-close"]);
});

it("opens an exact lock bookmark without restoring filters or offering a second bookmark", async () => {
  fetchMock.mockResolvedValueOnce(response(page));
  render(<MemoryRouter initialEntries={[lockLink]}><MonthClosePanel initialBookId={ledgerBookId} /></MemoryRouter>);
  await screen.findByText(/Synthetic capital/);
  expect(screen.queryByRole("link", { name: "Open this lock in a new tab" })).toBeNull();
  expect(fetchMock.mock.calls.map(call => call[0])).toEqual([
    root + "/month-close?periodId=" + periodId, path + "&history=false&offset=0"
  ]);
});

it("refuses a replacement lock until the operator chooses to review that month again", async () => {
  const user = userEvent.setup();
  const updated = { ...month, periods: [{ ...period, version: "9007199254740994" }] };
  fetchMock.mockReset().mockResolvedValueOnce(response(updated)).mockResolvedValueOnce(response(updated));
  render(<MemoryRouter initialEntries={[lockLink]}><MonthClosePanel initialBookId={ledgerBookId} /></MemoryRouter>);
  expect(await screen.findByRole("alert")).toHaveTextContent("This link does not match the current lock");
  expect(screen.getByRole("alert")).toHaveTextContent(periodVersion);
  expect(fetchMock).toHaveBeenCalledTimes(1);
  const review = screen.getByRole("link", { name: "Review this month again" });
  expect(review).toHaveAttribute("href", checklistLink);
  await user.click(review);
  await screen.findByRole("button", { name: "Inspect lock evidence" });
  expect(fetchMock.mock.calls.map(call => call[0])).toEqual(Array(2).fill(root + "/month-close?periodId=" + periodId));
});

it.each(["", "0", "3.5", "9223372036854775808", "1&lockVersion=2"])("rejects ambiguous lock version %s before loading the month", value => {
  render(<MemoryRouter initialEntries={[lockLink.replace(periodVersion, value)]}>
    <MonthClosePanel initialBookId={ledgerBookId} />
  </MemoryRouter>);
  expect(screen.getByRole("alert")).toHaveTextContent("one valid lock version");
  expect(fetchMock).not.toHaveBeenCalled();
});

it.each([lockLink, checklistLink])("opens an authorized ledger review without the wider Accounting response at %s", async entry => {
  const user = userEvent.setup();
  fetchMock.mockResolvedValueOnce(response(page));
  render(<MemoryRouter initialEntries={[entry]}><AccountingScreen data={null} /></MemoryRouter>);
  if (entry === checklistLink) {
    expect(screen.getByText("Month review is read-only")).toBeVisible();
    await user.click(await screen.findByRole("button", { name: "Inspect lock evidence" }));
  }
  await screen.findByText(/Synthetic capital/);
  expect(screen.getAllByRole("region", { name: "Lock evidence" })).toHaveLength(1);
  expect(fetchMock.mock.calls.map(call => call[0])).toEqual([
    root + "/month-close?periodId=" + periodId, path + "&history=false&offset=0"
  ]);
});

function review(overviewAvailable: boolean) {
  return <MemoryRouter initialEntries={[checklistLink]}>
    <AccountingMonthRoute overviewAvailable={overviewAvailable}><p>Other accounting tools</p></AccountingMonthRoute>
  </MemoryRouter>;
}

it("preserves expanded evidence when the overview arrives or becomes unavailable", async () => {
  const user = userEvent.setup();
  fetchMock.mockResolvedValueOnce(response(page));
  const view = render(review(false));
  await user.click(await screen.findByRole("button", { name: "Inspect lock evidence" }));
  await user.click(await screen.findByText(/Synthetic capital/));
  const journal = screen.getByRole("table");
  view.rerender(review(true));
  expect(screen.getByText("Other accounting tools")).toBeVisible();
  expect(screen.getByRole("table")).toBe(journal);
  view.rerender(review(false));
  expect(screen.queryByText("Other accounting tools")).toBeNull();
  expect(screen.getByRole("table")).toBe(journal);
  expect(fetchMock).toHaveBeenCalledTimes(2);
});

it("does not surface preparation commands while the overview is missing even for a manager", async () => {
  fetchMock.mockReset().mockResolvedValueOnce(response({
    ...month, status: "NeedsWork", canManage: true, periods: [{ ...period, status: "Open" }]
  }));
  const view = render(review(false));
  await screen.findByRole("button", { name: "Check again" });
  const command = { name: "Close the month to posting" };
  expect(screen.queryByRole("button", command)).toBeNull();
  view.rerender(review(true));
  expect(await screen.findByRole("button", command)).toBeVisible();
  view.rerender(review(false));
  expect(screen.queryByRole("button", command)).toBeNull();
  expect(fetchMock).toHaveBeenCalledTimes(1);
});

it.each(["June", ""])("keeps an unresolved period '%s' read-only until a fresh scoped read", async value => {
  const user = userEvent.setup();
  const open = { ...month, status: "NeedsWork", canManage: true, periods: [{ ...period, status: "Open" }] };
  fetchMock.mockReset().mockResolvedValueOnce(response(open)).mockResolvedValueOnce(response(open));
  render(<MemoryRouter initialEntries={[checklistLink.replace(periodId, value)]}>
    <AccountingMonthRoute overviewAvailable><p>Overview loaded</p></AccountingMonthRoute>
  </MemoryRouter>);
  const select = await screen.findByRole("link", { name: "Use this book and month for preparation" });
  expect(select).toHaveAttribute("href", checklistLink);
  expect(screen.queryByRole("button", { name: "Close the month to posting" })).toBeNull();
  expect(fetchMock).toHaveBeenCalledTimes(1);
  await user.click(select);
  await screen.findByRole("button", { name: "Close the month to posting" });
  expect(fetchMock.mock.calls.map(call => call[0])).toEqual([root + "/month-close", root + "/month-close?periodId=" + periodId]);
  expect(fetchMock.mock.calls.every(call => (call[1]?.method ?? "GET") === "GET")).toBe(true);
});

it.each([lockLink, checklistLink])("keeps an investigation open when only the research subject changes at %s", async route => {
  const user = userEvent.setup();
  fetchMock.mockResolvedValueOnce(response(page));
  const add = (pair: string) => route.replace("#", "&" + pair + "#");
  render(<MemoryRouter initialEntries={[route]}>
    <AccountingMonthRoute overviewAvailable={false}>{null}</AccountingMonthRoute>
    <Link to={add("symbol=ZZAUTO")}>Choose subject</Link>
    <Link to={add("fundAccountId=other")}>Change account</Link>
  </MemoryRouter>);
  if (route === checklistLink) await user.click(await screen.findByRole("button", { name: "Inspect lock evidence" }));
  await user.click(await screen.findByText(/Synthetic capital/));
  await user.type(screen.getByLabelText(/Journal, line/), "1234");
  await user.click(screen.getByRole("link", { name: "Choose subject" }));
  expect(screen.getByRole("table")).toBeVisible();
  expect(screen.getByLabelText(/Journal, line/)).toHaveValue("1234");
  expect(fetchMock).toHaveBeenCalledTimes(2);
  fetchMock.mockResolvedValueOnce(response({ error: "Access denied" }, 403));
  await user.click(screen.getByRole("link", { name: "Change account" }));
  expect(screen.queryByText(/Synthetic capital/)).not.toBeInTheDocument();
  expect(await screen.findByText(/unavailable to this session/)).toBeVisible();
});
