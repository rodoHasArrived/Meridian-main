import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getEntityOperation, postEntityOperation } from "@/lib/api/entity-operations.api";
import { unitRegisterPath, type UnitLedgerTieRow, type UnitRegisterView } from "@/lib/api/fund-unit-register.api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { LedgerTieOut, RegisterLiquidity } from "./accounting-screen.fund-unit-settlement";
import { CAPITAL_BOOK_ID, capitalScope } from "./private-capital.test-fixtures";

vi.mock("@/lib/api/entity-operations.api", () => ({ getEntityOperation: vi.fn(), postEntityOperation: vi.fn() }));

const view = { scope: capitalScope, shareClassId: "class-a", revision: 9 } as unknown as UnitRegisterView;
const row = (overrides: Partial<UnitLedgerTieRow>): UnitLedgerTieRow => ({
  fundEventId: "red-a", investorId: "investor-a", dealingDate: "2026-06-20", registerAmount: "-110000", ledgerAmount: "-110000", status: "Matched", issue: null,
  kind: "Redemption", activityId: "act-3", capitalAccountId: "capital-a", paymentDate: null, paid: "60000", outstanding: "50000", ...overrides
});
const distribution = (investorId: string, amount: string) => row({ fundEventId: "class-a:dist-1", investorId, dealingDate: "2026-06-25", registerAmount: `-${amount}`, ledgerAmount: null,
  status: "NotPosted", issue: "No posted journal carries this order as its fund event.", kind: "Distribution", activityId: "act-4", capitalAccountId: null, paid: "0", outstanding: amount });

function serve(rows: UnitLedgerTieRow[], periodStatus = "Open") {
  vi.mocked(getEntityOperation).mockImplementation(async (path: string) => (path.startsWith(UI_API_ROUTES.LedgerPeriods)
    ? [{ periodId: "period-6", startDate: "2026-06-01", endDate: "2026-06-30", status: periodStatus }]
    : { registerNetCapital: "1079000", ledgerNetCapital: "1090000", difference: "11000", isTied: false, outstandingPayables: "61000", rows }) as never);
}
async function compare() {
  render(<LedgerTieOut view={view} />);
  fireEvent.click(screen.getByRole("button", { name: "Compare with posted journals" }));
  return screen.findByRole("table", { name: "Order to journal comparison" });
}
const fill = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

describe("Unit register settlement", () => {
  beforeEach(() => vi.resetAllMocks());

  it("shows a distribution that was never posted and what each investor is still owed", async () => {
    serve([row({}), distribution("investor-b", "2000"), row({ fundEventId: "sub-a", kind: "Subscription", registerAmount: "1000000", ledgerAmount: "1000000", paid: null, outstanding: null })]);
    const table = await compare();
    expect(screen.getByText("Approved and posted capital do not agree yet")).toBeInTheDocument();
    expect(screen.getByText(/unpaid to investors 61,?000 USD/)).toBeInTheDocument();
    expect(within(table).getByText("Not posted")).toBeInTheDocument();
    expect(within(table).getByText("Not applicable")).toBeInTheDocument();
    expect(within(table).getAllByRole("button").map(button => button.getAttribute("aria-label"))).toEqual(
      expect.arrayContaining(["Record payment for red-a of investor-a", "Prepare journals for class-a:dist-1 of investor-b"]));
  });

  it("prepares one draft per investor, asking only for accounts no posted journal names", async () => {
    serve([row({}), distribution("investor-a", "9000"), distribution("investor-b", "2000")]);
    vi.mocked(postEntityOperation).mockResolvedValue({ drafts: [
      { journalEntryId: "j1", fundEventId: "class-a:dist-1", investorId: "investor-a", amount: "9000", status: "Draft", alreadyPrepared: false, issues: [] },
      { journalEntryId: "j2", fundEventId: "class-a:dist-1", investorId: "investor-b", amount: "2000", status: "NeedsFix", alreadyPrepared: false, issues: ["Account is not in the chart."] }] } as never);
    await compare();
    fireEvent.click(screen.getByRole("button", { name: "Prepare journals for class-a:dist-1 of investor-b" }));
    const form = screen.getByRole("region", { name: "Journal drafts" });
    expect(within(form).queryByLabelText("Capital account of investor-a")).toBeNull();
    fill("Capital account of investor-b", "capital-b");
    await waitFor(() => expect(within(form).getByRole("button", { name: "Prepare journal drafts" })).toBeEnabled());
    fireEvent.click(within(form).getByRole("button", { name: "Prepare journal drafts" }));
    await screen.findByText(/Nothing is posted yet/);
    expect(vi.mocked(postEntityOperation).mock.calls[0].slice(0, 2)).toEqual([
      unitRegisterPath("LedgerPrivateCapitalUnitRegisterJournalDrafts", CAPITAL_BOOK_ID, { shareClassId: "class-a", activityId: "act-4" }),
      { periodId: "period-6", capitalAccounts: [{ investorId: "investor-b", capitalAccountId: "capital-b" }], evidenceLinks: [] }]);
    expect(within(form).getByText(/Account is not in the chart/)).toBeInTheDocument();
  });

  it("records a payment only with its bank evidence, and in an open period", async () => {
    serve([row({})]);
    vi.mocked(postEntityOperation).mockResolvedValue({ drafts: [] } as never);
    await compare();
    fireEvent.click(screen.getByRole("button", { name: "Record payment for red-a of investor-a" }));
    const prepare = () => screen.getByRole("button", { name: "Prepare payment draft" });
    fill("Bank payment reference", "wire-2");
    fill("Date paid", "2026-07-02");
    await screen.findByText(/No open accounting period of this book covers 2026-07-02/);
    fill("Date paid", "2026-06-29");
    expect(prepare()).toBeDisabled();
    fill("Accepted bank evidence (one Evidence Vault reference per line)", "evidence://evidence-vault/ev-1\n");
    fireEvent.click(prepare());
    await waitFor(() => expect(postEntityOperation).toHaveBeenCalledTimes(1));
    expect(vi.mocked(postEntityOperation).mock.calls[0][1]).toEqual({ activityId: "act-3", fundEventId: "red-a", investorId: "investor-a", amount: 50000, paymentDate: "2026-06-29",
      paymentReference: "wire-2", periodId: "period-6", evidenceLinks: ["evidence://evidence-vault/ev-1"] });
  });

  it("builds the cash plan from records and shows what it assumed", async () => {
    vi.mocked(postEntityOperation).mockResolvedValue({ postedLedgerCash: null, commitmentsIncluded: false, notes: ["Redemptions are assumed due 30 calendar days after dealing."],
      ladder: { fundId: "fund-a", asOf: "2026-06-30", horizonEnd: "2026-09-30", method: "m", inputDigest: "d", currencies: [{ currency: "USD", status: "Blocked", settledCash: null,
        settledCashSource: "not supplied", totalCommitment: "0", called: "0", funded: "0", uncalled: "0", calledUnpaid: "0", unfunded: "0", commitments: [], flows: [], rows: [], gaps: [], diagnostics: [] }] } } as never);
    render(<RegisterLiquidity bookId={CAPITAL_BOOK_ID} currency="USD" />);
    fill("Cash position at the close of", "2026-06-30");
    fill("Plan until", "2026-09-30");
    fill("Days to pay a redemption", "30");
    fireEvent.click(screen.getByRole("button", { name: "Build cash plan" }));
    await screen.findByText(/ladder blocked: settled cash unavailable/);
    // An empty bank balance is sent as unavailable, never as zero.
    expect(vi.mocked(postEntityOperation).mock.calls[0][1]).toEqual({ asOf: "2026-06-30", horizonEnd: "2026-09-30", settledCash: null, settledCashSource: null, redemptionPaymentDays: 30 });
    expect(screen.getByText("Redemptions are assumed due 30 calendar days after dealing.")).toBeInTheDocument();
    expect(screen.getByText(/none posted/)).toBeInTheDocument();
    fill("Bank cash (USD)", "100");
    expect(screen.getByRole("button", { name: "Build cash plan" })).toBeDisabled();
  });
});
