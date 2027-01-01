import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { MemoryRouter } from "react-router-dom";
import { listAccountOversightBooks } from "@/lib/api/account-oversight.api";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getJson, postJson } from "@/lib/api/http-client";
import type { FacilityObservation, TreasuryReviewData } from "@/types/treasury-review";
import TreasuryReview from "./treasury-review";
import { compareSale } from "./treasury-sale";
import { calendarDay, dateRange, missing } from "./treasury-review.shared";

vi.mock("@/lib/api/account-oversight.api", () => ({ listAccountOversightBooks: vi.fn() }));
vi.mock("@/lib/api/http-client", async original => ({
  ...await original<typeof import("@/lib/api/http-client")>(), getJson: vi.fn(), postJson: vi.fn()
}));

const time = "2026-06-16T09:30:00Z";
const profile = "fund A";
const item: FacilityObservation = {
  fundProfileId: profile, observationId: "obs", facilityId: "line", source: "Statement",
  currency: "USD", asOfDate: "2026-06-16", lenderName: "Lender", facilityKind: "CreditLine",
  principalOutstanding: "9007199254740993.01", committedLimit: null, accruedInterest: "0.00",
  recordedBy: "reviewer", recordedAt: time, evidenceReference: "evidence"
};
const statement = { ...item, observationId: "next" };
const cash = { snapshotId: "read", cash: "0.00", currency: "USD", asOf: "2026-06-16", recordedAt: time, source: "bank" };
const report: TreasuryReviewData = {
  fundProfileId: profile, generatedAt: time, notes: [],
  liabilities: { fundProfileId: profile, facilities: [{ current: item, history: [item], facilityId: item.facilityId }] },
  facilities: [{ facilityId: "line", subjectVersion: "lender-v1" }],
  outsideTotals: [{
    currency: "USD", facilityCount: 2, principalOutstanding: item.principalOutstanding, facilitiesWithUnknownPrincipal: 1,
    accruedInterest: "0", facilitiesWithUnknownAccruedInterest: 1, oldestAsOfDate: item.asOfDate, latestAsOfDate: item.asOfDate
  }],
  accounts: [{
    isBank: true, accountId: "one", name: "Operating", accountCode: "BANK", baseCurrency: "USD", balance: cash,
    marginCurrency: "USD", margin: "500.50", reportedAt: time, broker: "Broker",
    subjectVersion: "account-v1", holdings: [{ holdingId: "position", linkId: "link", symbol: "ABC", currency: "USD",
      quantity: "2", pledged: "3", unpledged: null, warning: "Pledged quantity exceeds the holding.", readAt: time }]
  }],
  calendar: [{ entryId: "date", due: "2027-02-01", event: "Maturity", subject: "Lender" }],
  register: { funding: [], institutions: [], pledges: [] }, byInstitution: []
};
const route = "/api/fund-accounts/treasury-overview";
const query = "?fundProfileId=fund+A";
function click(name: string | RegExp) {
  fireEvent.click(screen.getByRole("button", { name }));
}
function fill(label: string, value: string) {
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
}
async function openReview(source = report) {
  vi.mocked(getJson).mockResolvedValue(source);
  const rendered = render(<TreasuryReview defaultFundProfileId={profile} />);
  expect(getJson).not.toHaveBeenCalled();
  click("Review treasury");
  await screen.findByRole("table", { name: "Current outside facilities" });
  return rendered;
}
function saleFixture() {
  const data = structuredClone(report);
  const account = data.accounts[0];
  const holding = account.holdings[0];
  Object.assign(holding, { quantity: "100.25", pledged: "70", unpledged: "30.25", warning: null });
  data.liabilities.facilities.push({ facilityId: "repo", current: { ...item, facilityId: "repo", lenderName: "Second" }, history: [] });
  data.register.pledges = ["50", "45", "25"].map((quantity, i) => ({
    fundProfileId: profile, recordedAt: time, recordedBy: "tester",
    observation: { observationId: String(i), supersedes: i === 1 ? "0" : null, reference: "notice " + i,
      accountId: "one", linkId: "link", holdingId: "position", symbol: "ABC", asOf: "2026-06-15",
      quantity, facilityId: i === 2 ? "repo" : "line" },
  }));
  return { data, account, holding };
}

describe("fund treasury", () => {
  it("compares separate releases without recording a pledge or order", async () => {
    const { data } = saleFixture();
    const original = structuredClone(data);
    await openReview(data);
    click("Pledged holdings");
    const picker = screen.getByLabelText("Position to test") as HTMLSelectElement;
    fill("Position to test", picker.options[1].value);
    fill("Proposed sale (units)", "55.5");
    fill("Unpledged reserve (units)", "5");
    expect(screen.getByText(/Theoretical minimum release.*30\.25/)).toBeInTheDocument();
    const rows = within(screen.getByRole("table", { name: "Modeled units after sale" })).getAllByRole("row");
    expect(rows).toHaveLength(4);
    expect(within(rows[1]).getByText("-25.25")).toBeInTheDocument();
    expect(within(rows[2]).getByText("14.75")).toBeInTheDocument();
    expect(within(rows[3]).getByText("5.25")).toBeInTheDocument();
    fill("Unpledged reserve (units)", "25");
    expect(screen.getByText(/No single full release/)).toBeInTheDocument();
    fill("Unpledged reserve (units)", "50");
    expect(screen.getByText(/Reserve impossible/)).toBeInTheDocument();
    fill("Proposed sale (units)", "");
    expect(screen.queryByRole("table", { name: "Modeled units after sale" })).toBeNull();
    expect(data).toEqual(original);
    expect(postJson).not.toHaveBeenCalled();
  });

  it("preserves a fractional boundary above binary integer precision and replays it", () => {
    const { data, account, holding } = saleFixture();
    holding.quantity = "9007199254741063.000000000001";
    holding.unpledged = "9007199254740993.000000000001";
    const run = () => compareSale(data, account, holding, "9007199254740993", "0.000000000002");
    expect(run().minimum).toBe("0.000000000001");
    expect(run()).toEqual(run());
    expect(compareSale(data, account, holding, holding.unpledged, "0").minimum).toBe("0");
  });

  it.each(["", "-1", "1e1", "1,2", "0", "101", "1.00000000000000000000000000001"])("rejects sale %s", sale => {
    const { data, account, holding } = saleFixture();
    expect(compareSale(data, account, holding, sale, "0").baseline).toBeUndefined();
  });

  it("withholds incomplete, stale, foreign, future or inconsistent evidence", () => {
    for (const change of [{ warning: "old" }, { unpledged: null }, { pledged: "69" }, { readAt: "invalid" },
      { linkId: "other" }, { holdingId: "other" }]) {
      const { data, account, holding } = saleFixture();
      expect(compareSale(data, account, Object.assign(holding, change), "1", "0").error).toBeTruthy();
    }
    for (const change of [{ accountId: "other" }, { asOf: "2026-06-17" }, { facilityId: "repo" }, { quantity: "44" }]) {
      const { data, account, holding } = saleFixture();
      Object.assign(data.register.pledges[1].observation, change);
      expect(compareSale(data, account, holding, "1", "0").error).toBeTruthy();
    }
    const { data, account, holding } = saleFixture();
    data.register.pledges[2].fundProfileId = "other";
    expect(compareSale(data, account, holding, "1", "0").error).toBeTruthy();
  });
  it("keeps the accounting day and never rolls missing or impossible dates forward", () => {
    expect(calendarDay("2028-02-29")).toBe("Feb 29, 2028");
    expect(calendarDay("2026-02-29")).toBe(missing);
    expect(calendarDay(null)).toBe(missing);
    expect(dateRange("2026-12-31", "2027-01-01")).toBe("Dec 31, 2026 – Jan 1, 2027");
    expect(dateRange("2026-06-16", "2026-06-16")).toBe("Jun 16, 2026");
  });

  beforeEach(() => { vi.resetAllMocks(); });

  it("explains the required fund profile and sends only a nonblank selection", async () => {
    const user = userEvent.setup();
    vi.mocked(getJson).mockResolvedValue(report);
    render(<TreasuryReview />);
    const input = screen.getByRole("textbox", { name: "Fund profile ID" });
    const review = screen.getByRole("button", { name: "Review treasury" });
    const reason = "Enter a fund profile ID to review treasury.";
    expect(review).toBeDisabled();
    expect(review).toHaveAccessibleDescription(reason);
    expect(input).toHaveAccessibleDescription(reason);
    expect(screen.getByText(reason)).toBeVisible();
    await user.type(input, "  {Enter}");
    expect(review).toBeDisabled();
    expect(getJson).not.toHaveBeenCalled();
    await user.type(input, profile + " ");
    expect(review).toBeEnabled();
    expect(review).not.toHaveAccessibleDescription();
    expect(screen.queryByText(reason)).not.toBeInTheDocument();
    await user.keyboard("{Enter}");
    await screen.findByRole("table", { name: "Current outside facilities" });
    expect(getJson).toHaveBeenCalledWith(route + query, expect.anything());
  });

  it("shows an exact minimum and holds a correction for review until explicit confirmation", async () => {
    const { container } = await openReview();
    expect(getJson).toHaveBeenCalledWith(route + query, expect.objectContaining({
      allowDevelopmentFallback: false, requireCompleteResponse: true
    }));
    expect(screen.getByText(/At least 9,007,199,254,740,993.01 USD/)).toBeVisible();
    expect((await axe(container)).violations).toEqual([]);
    click("Review Lender line");
    click("Correct observation");
    fill("Reason for correction", "Incorrect amount");
    fill("Principal outstanding", "9007199254740993.02");
    click("Review observation");
    expect(postJson).not.toHaveBeenCalled();
    expect(screen.getByText("9,007,199,254,740,993.02 USD")).toBeVisible();
    vi.mocked(postJson).mockImplementation(async (_path, value) => value);
    click("Record correction");
    expect(postJson).toHaveBeenCalledWith("/api/fund-accounts/external-liabilities" + query, expect.objectContaining({
      principalOutstanding: "9007199254740993.02", committedLimit: null, accruedInterest: "0.00",
      source: "Manual", note: "Incorrect amount", facilityId: "line", supersedesObservationId: "obs"
    }));
    expect(await screen.findByText(/Facility observation recorded/)).toBeVisible();
  });

  it("keeps the two cash observations visible and shows only a comparable exact difference", async () => {
    await openReview();
    click("Cash and margin");
    vi.mocked(getJson).mockResolvedValueOnce({ accountId: "one", selectedSnapshotId: cash.snapshotId, reads: [
      cash, { ...cash, snapshotId: "prior", cash: "12.01", source: "Previous", selectedLessRead: "-12.01" },
      { ...cash, snapshotId: "other", currency: "CAD", source: "Foreign", cash: "4.10" }
    ] });
    click("Trace cash for Operating");
    const table = await screen.findByRole("table", { name: "Recorded cash sources" });
    expect(within(table).getByText("Selected less this read")).toBeVisible();
    expect(within(table).getByText(/^[−-]12[.]01 USD$/).closest("tr")).toHaveTextContent("Previous");
    expect(within(table).getByText("Different currency").closest("tr")).toHaveTextContent("Foreign");
  });

  it("clears the old profile during a pending history read and rejects a response for a different fund", async () => {
    const view = await openReview();
    click("Cash and margin");
    let finish!: (value: unknown) => void;
    vi.mocked(getJson).mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }));
    click("Trace cash for Operating");
    expect(getJson).toHaveBeenLastCalledWith(route + "/cash/one" + query + "&snapshotId=read", expect.anything());
    view.rerender(<TreasuryReview defaultFundProfileId="other" />);
    await act(async () => finish({ accountId: "one", selectedSnapshotId: "read", reads: [cash] }));
    expect(screen.queryByText("Operating")).toBeNull();
    click("Review treasury");
    expect(await screen.findByRole("alert")).toHaveTextContent(/does not match/);
    expect(screen.queryByText("Lender")).toBeNull();
  });

  it("opens the matching book's cash cases without granting or assuming ledger access", async () => {
    const book = { fundProfileId: profile, ledgerBookId: "book", fundStructureNodeId: "one", displayName: "Account book", baseCurrency: "USD" };
    vi.mocked(listAccountOversightBooks).mockResolvedValue([
      book, { ...book, ledgerBookId: "unrelated", fundStructureNodeId: "other" },
      { ...book, ledgerBookId: "foreign", baseCurrency: "CAD" }, { ...book, ledgerBookId: "wrong-fund", fundProfileId: "other" }
    ] as Awaited<ReturnType<typeof listAccountOversightBooks>>);
    vi.mocked(getJson).mockResolvedValue(report);
    render(<MemoryRouter><TreasuryReview defaultFundProfileId={profile} /></MemoryRouter>);
    click("Review treasury");
    await screen.findByRole("table", { name: "Current outside facilities" });
    click("Cash and margin");
    vi.mocked(getJson).mockResolvedValueOnce({ accountId: "one", selectedSnapshotId: "read", reads: [cash] });
    click("Trace cash for Operating");
    expect(await screen.findByRole("button", { name: "Review bank balance" })).toBeEnabled();
    expect(listAccountOversightBooks).not.toHaveBeenCalled();
    click("Find account cash cases");
    const links = await screen.findAllByRole("link", { name: /Cash cases/ });
    expect(links).toHaveLength(1);
    const url = new URL(links[0]!.getAttribute("href")!, "https://example.invalid");
    expect(Object.fromEntries(url.searchParams)).toMatchObject({
      oversight: "cases", accountId: "one", fundProfileId: profile, ledgerBookId: "book"
    });
    expect(url.hash).toBe("#account-oversight");
    expect(postJson).not.toHaveBeenCalled();
  });

  it("preserves the source and date on zero cash and withholds unknown settlement", async () => {
    await openReview();
    click("Cash and margin");
    vi.mocked(getJson).mockResolvedValueOnce({ accountId: "one", selectedSnapshotId: "read", reads: [cash] });
    click("Trace cash for Operating");
    const rows = within(await screen.findByRole("table", { name: "Recorded cash sources" }));
    expect(rows.getByText("0.00 USD")).toBeVisible();
    expect(rows.getAllByText("Not reported").length).toBeGreaterThan(0);
    expect(rows.getByText("Selected")).toBeVisible();
    expect(rows.getByRole("rowheader")).toHaveTextContent("Jun 16, 2026");
    expect(rows.getByText("bank")).toBeVisible();
    expect(postJson).not.toHaveBeenCalled();
  });

  it("approves a single server-previewed observation and refuses to imply success on a lost receipt", async () => {
    const user = userEvent.setup();
    await openReview();
    click("Preview lender CSV");
    const file = new File(["CSV data"], "lender.csv", { type: "text/csv" });
    Object.defineProperty(file, "arrayBuffer", { value: async () => new TextEncoder().encode("CSV data").buffer });
    vi.mocked(postJson).mockResolvedValueOnce({ observation: statement, alreadyRecorded: false }).mockRejectedValueOnce(new Error());
    await user.upload(screen.getByLabelText("Lender statement file"), file);
    await screen.findByText("Approve lender observation");
    expect(postJson).toHaveBeenCalledTimes(1);
    expect(postJson).toHaveBeenCalledWith("/api/fund-accounts/external-liabilities/statement-preview" + query,
      { csv: "CSV data" }, expect.anything());
    click("Approve lender observation");
    expect(await screen.findByRole("alert")).toHaveTextContent("Save unconfirmed");
    expect(screen.queryByText("Approve lender observation")).toBeNull();
    expect(postJson).toHaveBeenLastCalledWith("/api/fund-accounts/external-liabilities" + query, statement);
  });

  it("records the exact holding link, shows excess pledges and never offers an order action", async () => {
    await openReview();
    click("Pledged holdings");
    expect(screen.getByText("Withheld")).toBeVisible();
    expect(screen.getByText(/Pledged quantity exceeds/)).toBeVisible();
    click("Record pledge for ABC in Operating");
    fill("Facility", "line");
    fill("Pledged quantity", "3.25");
    fill("As of", "2026-06-16");
    fill("Evidence reference", "pledge notice");
    vi.mocked(postJson).mockImplementation(async (_path, value) => ({
      saved: { observation: value }, warning: "Review the excess."
    }));
    click("Save pledged quantity");
    expect(postJson).toHaveBeenCalledWith(route + "/pledge" + query, expect.objectContaining({
      accountId: "one", holdingId: "position", linkId: "link", quantity: "3.25", facilityId: "line",
      reference: "pledge notice", asOf: "2026-06-16"
    }));
    expect(await screen.findByText(/Review the excess/)).toBeVisible();
    expect(postJson).toHaveBeenCalledTimes(1);
  });

  it("requires an explicit match to the selected account version", async () => {
    await openReview();
    click("Institutions");
    click(/Review match for Operating/);
    fill("Institution", "new");
    fill("Legal name", "Bank Ltd");
    fill("Evidence reference", "bank notice");
    vi.mocked(postJson).mockImplementation(async (_path, observation) => ({ observation }));
    click("Confirm institution match");
    expect(postJson).toHaveBeenCalledWith(route + "/institution" + query, expect.objectContaining({
      accountId: "one", subjectVersion: "account-v1", legalName: "Bank Ltd", reference: "bank notice"
    }));
    expect(await screen.findByText("Institution match confirmed.")).toBeVisible();
  });

  it("does not infer a maturity payment and binds the signed expected flow to the reviewed link", async () => {
    await openReview();
    click("Funding calendar");
    expect(screen.getByText("No amount scheduled")).toBeVisible();
    click("Add expected flow");
    fill("Funding account", "one");
    fill("Description", "Loan payment");
    fill("Currency", "CAD");
    fill("Expected date", "2027-01-02");
    fill("Signed amount", "-12.30");
    fill("Evidence reference", "notice");
    vi.mocked(postJson).mockImplementation(async (_path, observation) => ({ observation }));
    click("Record expected flow");
    expect(postJson).toHaveBeenCalledWith(route + "/funding" + query, expect.objectContaining({
      accountVersion: "account-v1", accountId: "one", currency: "CAD", amount: "-12.30", closed: false
    }));
    expect(await screen.findByText("Expected flow recorded.")).toBeVisible();
  });

  it("compares only the chosen observation and clears the old balance when the account changes", async () => {
    await openReview();
    click("Review Lender line");
    click("Compare with ledger");
    fill("Ledger book ID", "book");
    fill("Principal account name", "Loan payable");
    vi.mocked(getJson).mockResolvedValueOnce({
      observationId: "obs", ledgerBookId: "book", accountName: "Loan payable", accountingBasis: "Primary",
      asOf: "2026-06-16", currency: "USD", postedLiability: "8.20", difference: null, lines: []
    });
    click("Compare posted principal");
    expect(await screen.findByText("8.20 USD")).toBeVisible();
    fill("Principal account name", "Other");
    await waitFor(() => expect(screen.queryByText("8.20 USD")).toBeNull());
    expect(postJson).not.toHaveBeenCalled();
  });
});
