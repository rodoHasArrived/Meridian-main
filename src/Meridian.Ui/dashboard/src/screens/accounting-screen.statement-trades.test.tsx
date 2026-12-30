import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import * as ledger from "@/lib/ledger-reports-api";
import type { LedgerStatementTrade, LedgerStatementTrades, LedgerStatementTradesReview } from "@/types/ledger-statement-trades";
import { StatementTradesPanel } from "./accounting-screen.statement-trades";
import { targetBook } from "./accounting-screen.prepare-next-period.test-fixtures";

vi.mock("@/lib/ledger-reports-api", () => ({ getLedgerBooks: vi.fn(), getLedgerPeriods: vi.fn() }));

const fetchMock = vi.fn<typeof fetch>();
const route = `/api/ledger/books/${targetBook.ledgerBookId}/statement-trades`;
const sale: LedgerStatementTrade = {
  tradeId: "sale-1", tradeDate: "2026-01-20", settlementDate: "2026-01-21", status: "Ready", side: "Sell", symbol: "ABC", quantity: "5",
  price: "150", fees: "2", netCash: "748", cost: "500", gain: "248", reason: null,
  lots: [{ lotId: "lot-1", acquiredDate: "2024-03-01", quantity: "5", cost: "500" }]
};
const matched: LedgerStatementTrade = {
  ...sale, tradeId: "buy-1", tradeDate: "2026-01-05", status: "MatchedToOrder", side: "Buy", cost: null, gain: null, lots: [],
  reason: "Already posted from a broker order, so it is not posted again."
};
const review: LedgerStatementTradesReview = {
  status: "Ready", saleMethod: "Fifo", saleMethodFixed: false, trades: [matched, sale], blockers: [], notes: [],
  selfAttested: true, attestation: "Self-attested. Not independently reviewed.", reviewToken: "token-1"
};
const choices: LedgerStatementTrades = {
  ledgerBookId: targetBook.ledgerBookId, bookName: "Entity book", currency: "USD",
  accounts: [{ accountId: "account-1", displayName: "Synthetic account", institution: "Synthetic broker" }],
  accountId: null, periods: [], periodId: null, review: null, canPost: true
};
const chosen: LedgerStatementTrades = {
  ...choices, accountId: "account-1", periodId: "period-1", review,
  periods: [{ periodId: "period-1", label: "January 2026", startDate: "2026-01-01", endDate: "2026-01-31", open: true },
    { periodId: "period-2", label: "February 2026", startDate: "2026-02-01", endDate: "2026-02-28", open: true }]
};
const response = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

beforeEach(() => {
  fetchMock.mockReset();
  vi.stubGlobal("fetch", fetchMock);
  vi.mocked(ledger.getLedgerBooks).mockResolvedValue([targetBook]);
});
afterEach(() => vi.unstubAllGlobals());

async function chooseAccount() {
  const user = userEvent.setup();
  render(<MemoryRouter><StatementTradesPanel /></MemoryRouter>);
  expect(fetchMock).not.toHaveBeenCalled();
  await user.click(screen.getByRole("button", { name: "Review purchases and sales" }));
  await user.selectOptions(await screen.findByRole("combobox", { name: "Account" }), "account-1");
  return user;
}

it("posts exactly the reviewed trades with the chosen sale method", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ ...chosen, review: { ...review, saleMethod: "Hifo" } }))
    .mockResolvedValueOnce(response({ ...chosen, review: { ...review, status: "Complete", saleMethod: "Hifo", saleMethodFixed: true, reviewToken: null,
      trades: [matched, { ...sale, status: "Posted", lots: [] }] } }));
  const user = await chooseAccount();

  const table = await screen.findByRole("table", { name: "Purchases and sales" });
  expect(within(table).getByRole("row", { name: /Sold 5 ABC.*248\.00.*Ready to post.*Sells 5 bought 2024-03-01/ })).toBeInTheDocument();
  expect(within(table).getByRole("row", { name: /Bought 5 ABC.*Posted from an order/ })).toBeInTheDocument();
  expect(screen.getByText(/Not independently reviewed/)).toBeInTheDocument();
  await user.selectOptions(screen.getByRole("combobox", { name: "Sales use" }), "Hifo");
  await user.click(await screen.findByRole("button", { name: "Post 1 trade" }));

  expect(await screen.findByText("1 trade posted")).toBeInTheDocument();
  expect(screen.getByText("Every trade of this period is in the books")).toBeInTheDocument();
  expect(screen.queryByRole("combobox", { name: "Sales use" })).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /^Post/ })).not.toBeInTheDocument();
  expect(fetchMock.mock.calls[2][0]).toBe(`${route}?accountId=account-1&periodId=period-1&saleMethod=Hifo`);
  const [url, init] = fetchMock.mock.calls[3];
  expect(url).toBe(route);
  expect(JSON.parse(String(init?.body))).toEqual({ accountId: "account-1", periodId: "period-1", saleMethod: "Hifo", reviewToken: "token-1" });
});

it("gives the reason beside each trade that cannot post", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, review: {
    ...review, status: "Blocked", reviewToken: null, blockers: ["December 2025 still has trades to post or resolve."],
    trades: [{ ...sale, status: "Blocked", cost: null, gain: null, lots: [], reason: "The sale is for 5, and the books hold 2." }]
  } }));
  await chooseAccount();

  expect(await screen.findByText("No trade can post yet")).toBeInTheDocument();
  expect(screen.getByText(/December 2025 still has trades/)).toBeInTheDocument();
  expect(screen.getByText("1 trade needs attention")).toBeInTheDocument();
  expect(screen.getByRole("row", { name: /Needs attention.*books hold 2/ })).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /^Post/ })).not.toBeInTheDocument();
});

it("requires a new review after the server refuses the posting", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ title: "Conflict", detail: "The trades changed after this review.", status: 409 }, 409))
    .mockResolvedValueOnce(response(chosen));
  const user = await chooseAccount();
  await user.click(await screen.findByRole("button", { name: "Post 1 trade" }));

  expect(await screen.findByRole("alert")).toHaveTextContent("changed after this review");
  expect(screen.getByRole("button", { name: "Post 1 trade" })).toBeDisabled();
  await user.click(screen.getByRole("button", { name: "Reload trades" }));
  expect(await screen.findByRole("button", { name: "Post 1 trade" })).toBeEnabled();
});

it("keeps the chosen account when another period is read, and hides posting from readers", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ ...chosen, periodId: "period-2", canPost: false }));
  const user = await chooseAccount();
  await user.selectOptions(await screen.findByRole("combobox", { name: "Period" }), "period-2");

  expect(await screen.findByText(/needs an administrator/)).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /^Post/ })).not.toBeInTheDocument();
  expect(fetchMock.mock.calls[2][0]).toBe(`${route}?accountId=account-1&periodId=period-2`);
});

it("refuses a review that does not say why it is blocked", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, review: { ...review, status: "Blocked", reviewToken: null } }));
  await chooseAccount();
  expect(await screen.findByRole("alert")).toHaveTextContent("could not be loaded");
});
