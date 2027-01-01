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
const cashOnly = { ...review, positions: [], lots: [], securitiesCost: "0", total: review.cash };
const chosen: LedgerAccountOpening = {
  ...choices, accountId: "account-1", statementDate: "2025-12-31", statementDates: ["2025-12-31"], review: cashOnly,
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
    .mockResolvedValueOnce(response({ ...chosen, lotFileId: "file-1", review }))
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
  expect(screen.getByRole("table", { name: "Opening holdings" })).not.toHaveTextContent(/On the statement|Agrees|Differs/);
  const link = screen.getByRole("link", { name: "Inspect opening journal in a new tab" });
  expect(link).toHaveAttribute("href",
    `/accounting/journal-entries/detail?ledgerBookId=${targetBook.ledgerBookId}&periodId=period-1&journalEntryId=journal-1`);
  expect(link).toHaveAttribute("target", "_blank");
  expect(link).toHaveAttribute("rel", "noopener noreferrer");
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
  expect(fetchMock.mock.calls[2][0]).toBe(`${route}?accountId=account-1&statementDate=2025-12-31&lotFileId=file-1`);
  const [url, init] = fetchMock.mock.calls[3];
  expect(url).toBe(route);
  expect(JSON.parse(String(init?.body))).toEqual({ accountId: "account-1", statementDate: "2025-12-31", lotFileId: "file-1", reviewToken: "token-1" });
});

it("opens the journal for each posted lot part in the receipt's book and period", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen,
    review: { ...review, status: "Posted", reviewToken: null,
      positions: [{ ...review.positions[0], statementQuantity: null, lots: 2 }],
      lots: [
        { ...review.lots[0], lotId: "part-2", quantity: "90", cost: "1080", journalEntryId: "acquisition-2" },
        { ...review.lots[0], lotId: "part-1", quantity: "10", cost: "120", journalEntryId: "acquisition-1" }
      ], posted: { journalEntryId: "cash", periodId: "opening-period", postedAtUtc: "2026-01-03T10:00:00Z", postedBy: null, journals: 3 } }
  }));
  await chooseAccount();
  const table = await screen.findByRole("table", { name: "Opening lots" });
  const holdings = screen.getByRole("table", { name: "Opening holdings" });
  expect(holdings).toHaveTextContent("Posted quantity");
  expect(holdings).toHaveTextContent("1,200.00");
  expect(holdings).not.toHaveTextContent(/On the statement|Agrees|Differs|None/);
  for (const id of [1, 2]) {
    const link = within(table).getByRole("link", { name: `Inspect lot part-${id} journal in a new tab` });
    expect(link).toHaveAttribute("href",
      `/accounting/journal-entries/detail?ledgerBookId=${targetBook.ledgerBookId}&periodId=opening-period&journalEntryId=acquisition-${id}`);
    expect(link).toHaveAttribute("target", "_blank");
    expect(link).toHaveAttribute("rel", "noopener noreferrer");
  }
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
});

it("explains a same-date retry when a different operator's opening already exists", async () => {
  const existing = { ...review, status: "Posted", reviewToken: null, total: "1500", cash: "300",
    notes: ["This account was already open. This request posted nothing."],
    posted: { journalEntryId: "cash", periodId: "original-period", postedAtUtc: "2026-01-03T10:00:00Z", postedBy: "earlier-operator", journals: 2 } };
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ ...chosen, review: existing }));
  const user = await chooseAccount();
  await user.click(await screen.findByRole("button", { name: "Post opening balances" }));
  expect(await screen.findByText("Existing opening")).toBeInTheDocument();
  const panel = screen.getByRole("region", { name: "Opening review" });
  expect(panel).toHaveTextContent("This request posted nothing.");
  expect(panel).toHaveTextContent("earlier-operator");
  expect(panel).toHaveTextContent("1,500.00 USD");
  expect(panel).not.toHaveTextContent(/Before you post|1,450.25/);
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
});

it("keeps legacy receipts readable without guessing a lot's journal from the first entry", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, review: {
    ...review, status: "Posted", reviewToken: null,
    posted: { journalEntryId: "cash", periodId: "original-period", postedAtUtc: "2026-01-03T10:00:00Z", postedBy: null, journals: 2 }
  } }));
  await chooseAccount();
  const table = await screen.findByRole("table", { name: "Opening lots" });
  expect(table).toHaveTextContent("lot-1");
  expect(within(table).queryByRole("link")).not.toBeInTheDocument();
  expect(screen.getByRole("link", { name: "Inspect opening journal in a new tab" })).toBeInTheDocument();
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

it("distinguishes a blocked draft with incomplete inputs from a zero-cost opening", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, review: {
    ...review, status: "Blocked", reviewToken: null, blockers: ["The statement is incomplete."],
    cash: "250.25", securitiesCost: "0", total: "250.25", positions: [], lots: [],
    attestation: "No posting attestation is available while this review is blocked."
  } }));
  await chooseAccount();
  const panel = await screen.findByRole("region", { name: "Opening review" });
  expect(panel).toHaveTextContent("No holdings available to compare.");
  expect(panel).not.toHaveTextContent("0.00 USD");
  expect(panel).not.toHaveTextContent("250.25 USD");
  expect(within(panel).getAllByText("Pending checks")).toHaveLength(3);
  expect(panel).toHaveTextContent("No posting attestation");
  expect(screen.queryByText("Opening balances posted")).not.toBeInTheDocument();
});

it("refuses a ready opening with holdings when the service names no file", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, review }));
  await chooseAccount();
  expect(await screen.findByRole("alert")).toHaveTextContent("Opening could not be verified");
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
});

it("withdraws the preview when the service omits the selected file from a ready review", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ ...chosen, lotFileId: "file-1", lotFiles: [], review }));
  const user = await chooseAccount();
  await user.selectOptions(await screen.findByRole("combobox", { name: "Lot file" }), "file-1");
  expect(await screen.findByRole("alert")).toHaveTextContent("Opening could not be verified");
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
  expect(screen.getByRole("combobox", { name: "Lot file" })).toHaveDisplayValue(/lots.csv/);
});

it("accepts cash alone and a reviewed position split across posted parts", async () => {
  const split = { ...review, lots: [
    { ...review.lots[0], quantity: "99", cost: "1188" },
    { ...review.lots[0], lotId: "part-2", quantity: "1", cost: "12" }
  ] };
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ ...chosen, lotFileId: "file-1", review: split }));
  const user = await chooseAccount();
  expect(await screen.findByRole("button", { name: "Post opening balances" })).toBeEnabled();
  expect(screen.queryByRole("table", { name: "Opening lots" })).not.toBeInTheDocument();
  await user.selectOptions(screen.getByRole("combobox", { name: "Lot file" }), "file-1");
  expect(await screen.findByRole("table", { name: "Opening lots" })).toHaveTextContent("part-2");
  expect(screen.getByRole("button", { name: "Post opening balances" })).toBeEnabled();
});

it.each([200, 206])("explains why results are withheld and reloads the same opening after a partial read (%i)", async status => {
  const selected = { ...chosen, lotFileId: "file-1", review };
  const partial = { ...selected, review: { ...review, lots: [{ ...review.lots[0], quantity: "99", cost: "1188" }] } };
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response(status === 200 ? partial : selected, status)).mockResolvedValueOnce(response(selected));
  const user = await chooseAccount();
  const field = await screen.findByRole("combobox", { name: "Lot file" });
  await user.selectOptions(field, "file-1");
  expect(await screen.findByRole("alert")).toHaveTextContent("incomplete or mismatched opening");
  expect(field).toHaveValue("file-1");
  expect(screen.queryByRole("region", { name: "Opening review" })).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
  await user.click(screen.getByRole("button", { name: "Reload opening" }));
  expect(await screen.findByRole("button", { name: "Post opening balances" })).toBeEnabled();
  expect(fetchMock.mock.calls[3][0]).toBe(fetchMock.mock.calls[2][0]);
  expect(fetchMock.mock.calls.every(([, init]) => (init?.method ?? "GET") === "GET")).toBe(true);
});

it("checks every digit of a complete split review without rounding the costs", async () => {
  const cost = "9007199254740993.0000000001";
  const split = { ...review, securitiesCost: cost, total: "9007199254741243.2500000001",
    positions: [{ ...review.positions[0], statementQuantity: "3", lotQuantity: "3", cost }],
    lots: [
      { ...review.lots[0], quantity: "1", cost: "3002399751580331.0000000001" },
      { ...review.lots[0], lotId: "part-2", quantity: "2", cost: "6004799503160662" }
    ] };
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ ...chosen, lotFileId: "file-1", review: split }));
  const user = await chooseAccount();
  await user.selectOptions(await screen.findByRole("combobox", { name: "Lot file" }), "file-1");
  expect(await screen.findByRole("table", { name: "Opening lots" })).toHaveTextContent("3,002,399,751,580,331.0000000001");
  expect(screen.getByRole("button", { name: "Post opening balances" })).toBeEnabled();
});

it.each([
  { status: "Ready", lots: [{ ...review.lots[0], quantity: "99", cost: "1188" }] },
  { status: "Ready", lots: [{ ...review.lots[0], cost: "1199.9999999999" }] },
  { status: "Ready", positions: [{ ...review.positions[0], cost: "1201" }] },
  { status: "Ready", positions: [{ ...review.positions[0], lotQuantity: "99" }] },
  { status: "Ready", total: "1450.2500000001" },
  { status: "Ready", openingDate: "2026-01-02" },
  { status: "Posted", reviewToken: null, lots: [{ ...review.lots[0], cost: "1188" }],
    posted: { journalEntryId: "cash", periodId: "period-1", postedAtUtc: "2026-01-03T10:00:00Z", journals: 2 } },
  { status: "Ready", lots: [] },
  { status: "Ready", positions: [], lots: [] },
  { status: "Ready", positions: [{ ...review.positions[0], lots: 2 }] },
  { status: "Ready", positions: [{ ...review.positions[0], matches: false }] },
  { status: "Ready", positions: [{ ...review.positions[0], statementQuantity: null }] },
  { status: "Ready", openingDate: "2026-02-30" },
  { status: "Ready", reviewToken: " " },
  { status: "Posted", reviewToken: null, positions: [],
    posted: { journalEntryId: "cash", periodId: "period-1", postedAtUtc: "2026-01-03T10:00:00Z", journals: 2 } },
  { status: "Posted", reviewToken: null, posted: null },
  { status: "Ready", posted: { journalEntryId: "prior-opening" } },
  { status: "Posted", reviewToken: null,
    posted: { journalEntryId: "cash", periodId: "period-1", postedAtUtc: "2026-01-03T10:00:00Z", journals: 3 } },
  { status: "Posted", reviewToken: null, lots: [{ ...review.lots[0], journalEntryId: "cash" }],
    posted: { journalEntryId: "cash", periodId: "period-1", postedAtUtc: "2026-01-03T10:00:00Z", journals: 2 } },
  { status: "Posted", reviewToken: null, posted: { ledgerBookId: "no-journal" } }
])("refuses an inconsistent posting receipt %j", async change => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ ...chosen, lotFileId: "file-1", review: { ...review, ...change } }));
  const user = await chooseAccount();
  await user.selectOptions(await screen.findByRole("combobox", { name: "Lot file" }), "file-1");
  expect(await screen.findByRole("alert")).toHaveTextContent("Opening could not be verified");
  expect(screen.queryByText("Opening balances posted")).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
});

it("never offers another account's statement or files when the requested account failed to load", async () => {
  const accounts = [...choices.accounts, { ...choices.accounts[0], accountId: "account-2", displayName: "Another account" }];
  fetchMock.mockResolvedValueOnce(response({ ...choices, accounts })).mockResolvedValueOnce(response({ ...chosen, accounts }))
    .mockResolvedValueOnce(response({ title: "Not available" }, 404))
    .mockResolvedValueOnce(response({ ...choices, accounts, accountId: "account-2" }));
  const user = await chooseAccount();
  await screen.findByRole("combobox", { name: "Lot file" });
  const picker = screen.getByRole("combobox", { name: "Account" });
  await user.selectOptions(picker, "account-2");
  expect(await screen.findByRole("alert")).toHaveTextContent("unavailable to this session");
  expect(picker).toHaveValue("account-2");
  expect(screen.queryByRole("combobox", { name: "Closing statement" })).not.toBeInTheDocument();
  expect(screen.queryByRole("combobox", { name: "Lot file" })).not.toBeInTheDocument();
  expect(screen.queryByText("No accepted statement")).not.toBeInTheDocument();
  await user.click(screen.getByRole("button", { name: "Reload opening" }));
  expect(await screen.findByText("No accepted statement")).toBeInTheDocument();
  expect(fetchMock.mock.calls[3][0]).toBe(`${route}?accountId=account-2`);
});

it("keeps a failed date selection separate from the previous list of files", async () => {
  const dates = ["2025-12-31", "2025-06-30"];
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, statementDates: dates }))
    .mockResolvedValueOnce(response({ title: "Unavailable" }, 503))
    .mockResolvedValueOnce(response({ ...chosen, statementDates: dates, statementDate: dates[1], lotFiles: [],
      review: { ...cashOnly, openingDate: "2025-07-01" } }));
  const user = await chooseAccount();
  const field = await screen.findByRole("combobox", { name: "Closing statement" });
  await user.selectOptions(field, dates[1]);
  await screen.findByRole("alert");
  expect(field).toHaveValue(dates[1]);
  expect(screen.queryByRole("combobox", { name: "Lot file" })).not.toBeInTheDocument();
  expect(screen.queryByRole("region", { name: "Opening review" })).not.toBeInTheDocument();
  await user.click(screen.getByRole("button", { name: "Reload opening" }));
  expect(await screen.findByRole("combobox", { name: "Lot file" })).toHaveDisplayValue("None for 2025-06-30");
  expect(fetchMock.mock.calls[3][0]).toBe(`${route}?accountId=account-1&statementDate=${dates[1]}`);
});

it("removes a previous receipt and all journal links when a reload loses access", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, review: {
    ...review, status: "Posted", reviewToken: null,
    posted: { journalEntryId: "cash", periodId: "period-1", postedAtUtc: "2026-01-03T10:00:00Z", journals: 2 }
  } })).mockResolvedValueOnce(response({ title: "Forbidden" }, 403));
  const user = await chooseAccount();
  await screen.findByText("Opening balances posted");
  await user.click(screen.getByRole("button", { name: "Reload opening" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("unavailable to this session");
  expect(screen.queryByText("Opening balances posted")).not.toBeInTheDocument();
  expect(screen.queryByRole("link", { name: /Inspect opening journal/ })).not.toBeInTheDocument();
  expect(screen.queryByRole("combobox", { name: "Closing statement" })).not.toBeInTheDocument();
  expect(screen.getByRole("combobox", { name: "Account" })).toHaveValue("account-1");
});

it("requires a new review after the server refuses the posting", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
    .mockResolvedValueOnce(response({ title: "Conflict", detail: "The statement changed after this review.", status: 409 }, 409))
    .mockResolvedValueOnce(response(chosen));
  const user = await chooseAccount();
  await user.click(await screen.findByRole("button", { name: "Post opening balances" }));

  expect(await screen.findByRole("alert")).toHaveTextContent("changed after this review");
  expect(screen.queryByRole("region", { name: "Opening review" })).not.toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Post opening balances" })).toBeDisabled();
  await user.click(screen.getByRole("button", { name: "Reload opening" }));
  expect(await screen.findByRole("button", { name: "Post opening balances" })).toBeEnabled();
});

it.each([[206, "2025-12-31"], [200, "2025-09-30"]] as const)(
  "requires a reload after an unconfirmed posting receipt (%s, %s)", async (status, statementDate) => {
    fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(chosen))
      .mockResolvedValueOnce(response({ ...chosen, statementDate, review: { ...review, status: "Posted", reviewToken: null,
        posted: { journalEntryId: "journal-1", periodId: "period-1", postedAtUtc: "2026-01-03T10:00:00Z", journals: 2 } } }, status));
    const user = await chooseAccount();
    await user.click(await screen.findByRole("button", { name: "Post opening balances" }));
    const warning = await screen.findByRole("alert");
    expect(warning).toHaveTextContent("Opening could not be verified");
    expect(warning).toHaveTextContent("did not confirm the posting");
    expect(warning).not.toHaveTextContent("not loaded or posted");
    expect(screen.queryByRole("region", { name: "Opening review" })).not.toBeInTheDocument();
    expect(screen.queryByText("Opening balances posted")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Post opening balances" })).toBeDisabled();
    expect(screen.getByRole("combobox", { name: "Closing statement" })).toHaveValue("2025-12-31");
    expect(fetchMock.mock.calls.filter(([, init]) => init?.method === "POST")).toHaveLength(1);
  });

it("shows the opening without a posting button to a reader who cannot post", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, canPost: false }));
  await chooseAccount();
  expect(await screen.findByText(/needs an administrator/)).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
  expect(screen.queryByRole("link", { name: /Inspect opening journal/ })).not.toBeInTheDocument();
});

it("reopens the recorded period and first lot journal for a cashless account without posting again", async () => {
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response({ ...chosen, canPost: false,
    review: { ...review, cash: "0", total: "1200", status: "Posted", reviewToken: null,
      posted: { journalEntryId: "first-lot", periodId: "original-period", postedAtUtc: "2026-01-03T10:00:00Z", postedBy: null, journals: 1 } } }));
  await chooseAccount();
  const link = await screen.findByRole("link", { name: "Inspect opening journal in a new tab" });
  expect(link).toHaveAttribute("href",
    `/accounting/journal-entries/detail?ledgerBookId=${targetBook.ledgerBookId}&periodId=original-period&journalEntryId=first-lot`);
  expect(screen.queryByRole("link", { name: /Inspect selected lot file/ })).not.toBeInTheDocument();
  expect(fetchMock.mock.calls.every(([, init]) => (init?.method ?? "GET") === "GET")).toBe(true);
});

it("opens only the selected retained lot file in another tab without posting or leaking the review token", async () => {
  const stageId = "a".repeat(32);
  const selected = { ...chosen, lotFiles: [{ ...chosen.lotFiles[0], lotFileId: stageId }] };
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(selected))
    .mockResolvedValueOnce(response({ ...selected, lotFileId: stageId, review }))
    .mockResolvedValueOnce(response(selected));
  const user = await chooseAccount();
  const picker = await screen.findByRole("combobox", { name: "Lot file" });
  expect(screen.queryByRole("link", { name: /Inspect selected lot file/ })).not.toBeInTheDocument();
  await user.selectOptions(picker, stageId);
  const link = await screen.findByRole("link", { name: /Inspect selected lot file/ });
  expect(link).toHaveAttribute("href", `/portfolio/tax-lots?stageId=${stageId}`);
  expect(link).toHaveAttribute("target", "_blank");
  expect(link).toHaveAttribute("rel", "noopener noreferrer");
  await user.selectOptions(picker, "");
  expect(screen.queryByRole("link", { name: /Inspect selected lot file/ })).not.toBeInTheDocument();
  expect(fetchMock.mock.calls.every(([, init]) => (init?.method ?? "GET") === "GET")).toBe(true);
});

it.each([{ lotFileId: "b".repeat(32) }, { statementDate: "2025-11-30" }])(
  "withdraws the opening review when the server returns a different file or date %j", async changed => {
    const stageId = "a".repeat(32);
    const selected = { ...chosen, lotFiles: [{ ...chosen.lotFiles[0], lotFileId: stageId }] };
    fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(selected))
      .mockResolvedValueOnce(response({ ...selected, lotFileId: stageId, ...changed }));
    const user = await chooseAccount();
    await user.selectOptions(await screen.findByRole("combobox", { name: "Lot file" }), stageId);
    expect(await screen.findByRole("alert")).toHaveTextContent("Opening could not be verified");
    expect(screen.queryByRole("link", { name: /Inspect selected lot file/ })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
  });

it("reviews an older retained file from its saved link without forwarding other parameters or replaying an action", async () => {
  const stageId = "a".repeat(32);
  const partial = { ...chosen, lotFiles: [], lotFileListIncomplete: true,
    review: { ...review, status: "Blocked", reviewToken: null, blockers: ["Choose the lot file."] } };
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(partial))
    .mockResolvedValueOnce(response({ title: "Unavailable", detail: "The chosen lot file is no longer retained.", status: 409 }, 409))
    .mockResolvedValueOnce(response({ ...chosen, lotFileListIncomplete: true, lotFileId: stageId, review,
      lotFiles: [{ ...chosen.lotFiles[0], lotFileId: stageId, fileName: "first.csv" }] }));
  const user = await chooseAccount();
  await user.click(await screen.findByText("Find a file outside this list"));
  const field = screen.getByLabelText("Saved Tax lots link");
  const open = screen.getByRole("button", { name: "Review linked file" });
  const saved = `${window.location.origin}/workstation/portfolio/tax-lots?stageId=${stageId}&compareStageId=${"b".repeat(32)}`;
  await user.click(field);
  await user.paste(saved);
  await user.click(open);
  expect(await screen.findByRole("alert")).toHaveTextContent("no longer retained");
  expect(field).toHaveValue(saved);
  expect(screen.getByRole("combobox", { name: "Account" })).toHaveValue("account-1");
  expect(screen.getByRole("combobox", { name: "Closing statement" })).toHaveValue("2025-12-31");
  expect(screen.queryByRole("button", { name: "Post opening balances" })).not.toBeInTheDocument();
  await user.click(open);
  expect(await screen.findByRole("link", { name: /Inspect selected lot file/ })).toHaveAttribute("href", `/portfolio/tax-lots?stageId=${stageId}`);
  expect(screen.getByRole("combobox", { name: "Lot file" })).toHaveDisplayValue(/first.csv/);
  expect(fetchMock.mock.calls.slice(2).map(([url]) => url)).toEqual(
    Array(2).fill(`${route}?accountId=account-1&statementDate=2025-12-31&lotFileId=${stageId}`));
  expect(fetchMock.mock.calls.every(([, init]) => (init?.method ?? "GET") === "GET")).toBe(true);
});

it("keeps foreign, ambiguous and non-lot links out of the opening review", async () => {
  const partial = { ...chosen, lotFiles: [], lotFileListIncomplete: true,
    review: { ...review, status: "Blocked", reviewToken: null, blockers: ["Choose the lot file."] } };
  fetchMock.mockResolvedValueOnce(response(choices)).mockResolvedValueOnce(response(partial));
  const user = await chooseAccount();
  await user.click(await screen.findByText("Find a file outside this list"));
  const field = screen.getByLabelText("Saved Tax lots link");
  const path = `/workstation/portfolio/tax-lots?stageId=${"a".repeat(32)}`;
  for (const value of ["https://other.invalid" + path, path + "&stageId=" + "b".repeat(32), path.replace("tax-lots", "account-activity"), path.slice(0, -2)]) {
    await user.clear(field);
    await user.paste(value);
    await user.click(screen.getByRole("button", { name: "Review linked file" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Use a Tax lots link from this workstation");
  }
  expect(fetchMock).toHaveBeenCalledTimes(2);
});
