import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import * as ledger from "@/lib/ledger-reports-api";
import type { LedgerAccountOpening, LedgerAccountOpeningReview } from "@/types/ledger-account-opening";
import { AccountOpeningPanel } from "./accounting-screen.account-opening";
import { targetBook } from "./accounting-screen.prepare-next-period.test-fixtures";

vi.mock("@/lib/ledger-reports-api", () => ({ getLedgerBooks: vi.fn(), getLedgerPeriods: vi.fn() }));

const fetchMock = vi.fn<typeof fetch>();
const route = `/api/ledger/books/${targetBook.ledgerBookId}/account-opening`;
const review: LedgerAccountOpeningReview = {
  status: "Ready", openingDate: "2026-01-01", cash: "250.25", securitiesCost: "1200", total: "1450.25",
  positions: [{ symbol: "ABC", name: null, statementQuantity: "100", lotQuantity: "100", cost: "1200", lots: 1, matches: true }],
  lots: [{ symbol: "ABC", lotId: "lot-1", acquiredDate: "2024-03-01", holdingPeriodStart: "2023-12-15", quantity: "100", cost: "1200" }],
  blockers: [], notes: [], selfAttested: true, attestation: "Self-attested. Not independently reviewed.", reviewToken: "token-1", posted: null
};
const choices: LedgerAccountOpening = {
  ledgerBookId: targetBook.ledgerBookId, bookName: "Entity book", currency: "USD",
  accounts: [{ accountId: "account-1", displayName: "Synthetic account", institution: "Synthetic broker" }],
  accountId: null, statementDate: null, lotFileId: null, statementDates: [], lotFiles: [], review: null, canPost: true
};
const chosen: LedgerAccountOpening = {
  ...choices, accountId: "account-1", statementDate: "2025-12-31", statementDates: ["2025-12-31"], review,
  lotFiles: [{ lotFileId: "file-1", fileName: "lots.csv", externalAccount: null, stagedAtUtc: "2026-01-02T10:00:00Z", stagedBy: "preparer" }]
};
const response = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": status === 200 ? "application/json" : "application/problem+json" } });

beforeEach(() => {
  fetchMock.mockReset();
  vi.stubGlobal("fetch", fetchMock);
  vi.mocked(ledger.getLedgerBooks).mockResolvedValue([targetBook]);
});
afterEach(() => vi.unstubAllGlobals());

async function chooseAccount() {
  const user = userEvent.setup();
  render(<MemoryRouter><AccountOpeningPanel /></MemoryRouter>);
  expect(fetchMock).not.toHaveBeenCalled();
  await user.click(screen.getByRole("button", { name: "Review opening balances" }));
  await user.selectOptions(await screen.findByRole("combobox", { name: "Account" }), "account-1");
  return user;
}

it("posts exactly the reviewed opening and shows who posted it", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ ...chosen, lotFileId: "file-1" }))
    .mockResolvedValueOnce(response({ ...chosen, review: { ...review, status: "Posted", reviewToken: null,
      posted: { journalEntryId: "journal-1", periodId: "period-1", postedAtUtc: "2026-01-03T10:00:00Z", postedBy: "preparer", journals: 2 } } }));
  const user = await chooseAccount();
  await user.selectOptions(await screen.findByRole("combobox", { name: "Lot file" }), "file-1");

  const region = await screen.findByRole("region", { name: "Opening review" });
  expect(region).toHaveTextContent("1,450.25 USD");
  expect(region).toHaveTextContent("Not independently reviewed");
  expect(within(within(region).getByRole("table", { name: "Opening holdings" })).getByRole("row", { name: /ABC.*Agrees/ })).toBeInTheDocument();
  expect(within(region).getByRole("table", { name: "Opening lots" })).toHaveTextContent("1,200.00");
  await user.click(screen.getByRole("button", { name: "Post opening balances" }));

  expect(await screen.findByText("Opening balances posted")).toBeInTheDocument();
  expect(screen.getByText(/2 journals by preparer/)).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
  expect(fetchMock.mock.calls[2][0]).toBe(`${route}?accountId=account-1&statementDate=2025-12-31&lotFileId=file-1`);
  const [url, init] = fetchMock.mock.calls[3];
  expect(url).toBe(route);
  expect(JSON.parse(String(init?.body))).toEqual({ accountId: "account-1", statementDate: "2025-12-31", lotFileId: "file-1", reviewToken: "token-1" });
});

it("names what stops an opening and offers no posting", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, review: {
    ...review, status: "Blocked", reviewToken: null, cash: null, total: null, blockers: ["ABC: the statement shows 100 and no lot is stated for it."],
    positions: [{ ...review.positions[0], lotQuantity: null, cost: null, lots: 0, matches: false }], lots: []
  } }));
  await chooseAccount();

  expect(await screen.findByText("This account cannot be opened yet")).toBeInTheDocument();
  expect(screen.getByText(/no lot is stated for it/)).toBeInTheDocument();
  expect(screen.getAllByText("Not known")).toHaveLength(3);
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
});

it("requires a new review after the server refuses the posting", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ title: "Conflict", detail: "The statement changed after this review.", status: 409 }, 409))
    .mockResolvedValueOnce(response(chosen));
  const user = await chooseAccount();
  await user.click(await screen.findByRole("button", { name: "Post opening balances" }));

  expect(await screen.findByRole("alert")).toHaveTextContent("changed after this review");
  expect(screen.getByRole("button", { name: "Post opening balances" })).toBeDisabled();
  await user.click(screen.getByRole("button", { name: "Reload opening" }));
  expect(await screen.findByRole("button", { name: "Post opening balances" })).toBeEnabled();
});

it("shows the opening without a posting button to a reader who cannot post", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, canPost: false }));
  await chooseAccount();
  expect(await screen.findByText(/needs an administrator/)).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
});
