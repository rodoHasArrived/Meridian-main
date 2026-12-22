import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getEntityOperation, postEntityOperation } from "@/lib/api/entity-operations.api";
import { parseOrdersCsv, parseValuationCsv, unitRegisterPath, type UnitRegisterView } from "@/lib/api/fund-unit-register.api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { FundUnitRegisterPanel } from "./accounting-screen.fund-unit-register";
import { CAPITAL_BOOK_ID, capitalBook, capitalScope } from "./private-capital.test-fixtures";

vi.mock("@/lib/api/entity-operations.api", () => ({ getEntityOperation: vi.fn(), postEntityOperation: vi.fn() }));

const strike = {
  dealingDate: "2026-06-30", status: "Struck", netAssetsBefore: "1320000", netAssetsAfter: "1210000", navPerUnit: "11",
  unitsIssued: "0", unitsCancelled: "10000", roundingResidual: "0", diagnostics: [], inputDigest: "a".repeat(64),
  orders: [{ orderId: "red-a", investorId: "investor-a", kind: "Redemption", outcome: "Dealt", unitsIssued: "0", unitsCancelled: "10000", cashAmount: "110000", reason: "Payable, not yet paid." }]
};
const dealingInput = {
  dealingDate: "2026-06-30", valuationDate: "2026-06-30", sourceReference: "sheet", correctsActivityId: null,
  valuation: [{ lineId: "nav", kind: "Asset", amount: "1320000", source: "books" }],
  orders: [{ orderId: "red-a", investorId: "investor-a", kind: "Redemption", cashAmount: null, units: "10000", cashStatus: "NotConfirmed", cashReceiptReference: null }]
};

function view(overrides: Record<string, unknown> = {}, activity: Record<string, unknown> = {}): UnitRegisterView {
  return {
    scope: capitalScope, shareClassId: "class-a", revision: 7, asOf: "2026-10-01", knownAt: null,
    terms: { displayName: "Class A", inceptionNavPerUnit: "10", inceptionDate: "2026-01-02" },
    unitsOutstanding: "110000", lastStrikeDate: "2026-06-30", lastStrikeNavPerUnit: "11",
    holdings: [{ investorId: "investor-a", units: "90000", ownership: "0.8181818182", valueAtLastStrike: "990000" }],
    pendingSubscriptions: [], statements: [],
    activities: [{
      activityId: "act-1", status: "Approved", effectiveDate: "2026-06-30", proposedBy: "maker", proposedAt: "2026-07-01T09:00:00Z", proposalRationale: "Priced",
      decidedBy: "checker", decisionRationale: "Agreed", correctsActivityId: null, dealing: { input: dealingInput, strike }, distribution: null,
      investmentMovementSincePrior: "120000", review: null, callerMayApprove: null, ...activity
    }],
    ...overrides
  } as unknown as UnitRegisterView;
}

let current: UnitRegisterView;
function serve(extra: Record<string, unknown> = {}) {
  vi.mocked(getEntityOperation).mockImplementation(async (path: string) => {
    const match = Object.entries(extra).find(([key]) => path.includes(key));
    if (match) return match[1] as never;
    if (path === UI_API_ROUTES.LedgerBooks) return [capitalBook] as never;
    if (path.startsWith(UI_API_ROUTES.LedgerPrivateCapitalUnitRegisters + "?"))
      return [{ shareClassId: "class-a", displayName: "Class A", isReadable: true, revision: 7, openProposals: 0, activitiesNeedingReview: 0 }] as never;
    return current as never;
  });
}
async function openPanel() {
  render(<FundUnitRegisterPanel />);
  fireEvent.click(screen.getByRole("button", { name: "Open unit register" }));
  await screen.findByRole("table", { name: "Unit holdings" });
}
const fill = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

describe("Investor unit register", () => {
  beforeEach(() => { vi.resetAllMocks(); current = view(); });

  it("keeps an unavailable value distinct from zero, and unconfirmed cash distinct from received cash", () => {
    expect(parseValuationCsv("lineId,kind,amount,source\nprivate,Asset,,pending\ncash,Asset,0,bank").map(line => line.amount)).toEqual([null, 0]);
    const [confirmed, waiting, redemption] = parseOrdersCsv("orderId,investorId,kind,amount,cashReceiptReference\ns1,a,Subscription,100,r1\ns2,b,Subscription,50,\nr1,a,Redemption,5,");
    expect(confirmed).toMatchObject({ cashAmount: 100, units: null, cashStatus: "Confirmed", cashReceiptReference: "r1" });
    expect(waiting).toMatchObject({ cashAmount: 50, cashStatus: "NotConfirmed", cashReceiptReference: null });
    expect(redemption).toMatchObject({ cashAmount: null, units: 5 });
    expect(() => parseOrdersCsv("orderId,investorId\ns1,a")).toThrow(/first Order row must be/);
    expect(() => parseValuationCsv("lineId,kind,amount,source\nx,Asset,1e5,s")).toThrow(/plain positive decimal/);
  });

  it("prices a dealing, sends the priced figures at the revision read, and drops the price when an input changes", async () => {
    serve();
    vi.mocked(postEntityOperation).mockResolvedValueOnce(strike as never).mockResolvedValueOnce(strike as never).mockResolvedValueOnce(view() as never);
    await openPanel();
    fireEvent.click(screen.getByText("Record a dealing"));
    fill("Dealing date", "2026-06-30");
    fill("Dealing source", "sheet");
    fill("Class valuation (CSV; leave an amount empty when it is unavailable)", "lineId,kind,amount,source\nnav,Asset,1320000,books");
    fill("Orders (CSV; cash for a subscription, units for a redemption)", "orderId,investorId,kind,amount,cashReceiptReference\nred-a,investor-a,Redemption,10000,");
    fireEvent.click(screen.getByRole("button", { name: "Price dealing" }));
    await screen.findByText("11 USD per unit");
    fill("Dealing source", "sheet 2");
    expect(screen.queryByText("11 USD per unit")).toBeNull();
    expect(screen.queryByRole("button", { name: "Propose dealing" })).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Price dealing" }));
    await screen.findByText("11 USD per unit");
    fill("Rationale to propose dealing", "Agreed to sheet");
    fireEvent.click(screen.getByRole("button", { name: "Propose dealing" }));
    await waitFor(() => expect(postEntityOperation).toHaveBeenCalledTimes(3));
    const [path, body] = vi.mocked(postEntityOperation).mock.calls[2];
    expect(path).toBe(unitRegisterPath("LedgerPrivateCapitalUnitRegisterDealings", CAPITAL_BOOK_ID, { shareClassId: "class-a" }));
    expect(body).toMatchObject({ expectedRevision: 7, rationale: "Agreed to sheet", dealing: { sourceReference: "sheet 2", valuationDate: "2026-06-30", correctsActivityId: null } });
    expect((body as { commandId: string }).commandId).toMatch(/^[0-9a-f-]{36}$/);
  });

  it("does not offer to propose a blocked price", async () => {
    serve();
    vi.mocked(postEntityOperation).mockResolvedValueOnce({ ...strike, status: "Blocked", navPerUnit: null, netAssetsBefore: null, netAssetsAfter: null, roundingResidual: null,
      orders: [], diagnostics: [{ code: "x", message: "1 valuation line(s) have no amount." }] } as never);
    await openPanel();
    fireEvent.click(screen.getByText("Record a dealing"));
    fill("Dealing date", "2026-06-30");
    fill("Dealing source", "sheet");
    fill("Class valuation (CSV; leave an amount empty when it is unavailable)", "lineId,kind,amount,source\nnav,Asset,,books");
    fireEvent.click(screen.getByRole("button", { name: "Price dealing" }));
    await screen.findByText("1 valuation line(s) have no amount.");
    expect(vi.mocked(postEntityOperation).mock.calls[0][1]).toMatchObject({ valuation: [{ amount: null }] });
    expect(screen.queryByRole("button", { name: "Propose dealing" })).toBeNull();
  });

  it("lets a proposer withdraw but not approve, and lets another operator approve", async () => {
    current = view({}, { status: "Proposed", decidedBy: null, decisionRationale: null, investmentMovementSincePrior: null, callerMayApprove: false });
    serve();
    vi.mocked(postEntityOperation).mockResolvedValue(view() as never);
    await openPanel();
    const proposal = screen.getByRole("region", { name: "Proposal awaiting a decision" });
    fireEvent.change(within(proposal).getByLabelText("Decision rationale"), { target: { value: "Checked" } });
    expect(within(proposal).getByRole("button", { name: "Approve" })).toBeDisabled();
    expect(within(proposal).getByText(/another operator must approve it/)).toBeInTheDocument();
    current = view();
    fireEvent.click(within(proposal).getByRole("button", { name: "Reject" }));
    await waitFor(() => expect(screen.queryByRole("region", { name: "Proposal awaiting a decision" })).toBeNull());
    expect(vi.mocked(postEntityOperation).mock.calls[0]).toEqual([
      unitRegisterPath("LedgerPrivateCapitalUnitRegisterDecision", CAPITAL_BOOK_ID, { shareClassId: "class-a", activityId: "act-1" }),
      expect.objectContaining({ approve: false, expectedRevision: 7, rationale: "Checked" }), expect.anything()]);
  });

  it("prefills a correction from the retained dealing and names what it corrects", async () => {
    serve();
    vi.mocked(postEntityOperation).mockResolvedValue(strike as never);
    await openPanel();
    fireEvent.click(screen.getByRole("button", { name: "Correct dealing of 2026-06-30" }));
    expect(screen.getByLabelText("Orders (CSV; cash for a subscription, units for a redemption)")).toHaveValue(
      "orderId,investorId,kind,amount,cashReceiptReference\nred-a,investor-a,Redemption,10000,");
    fill("Dealing source", "restated valuation");
    fireEvent.click(screen.getByRole("button", { name: "Price dealing" }));
    await screen.findByText("11 USD per unit");
    expect(vi.mocked(postEntityOperation).mock.calls[0][1]).toMatchObject({ correctsActivityId: "act-1", dealingDate: "2026-06-30" });
  });

  it("proposes withdrawing an activity that should not have been recorded", async () => {
    serve();
    vi.mocked(postEntityOperation).mockResolvedValue(view() as never);
    await openPanel();
    fireEvent.click(screen.getByRole("button", { name: "Correct dealing of 2026-06-30" }));
    fireEvent.click(screen.getByRole("button", { name: "Withdraw it instead" }));
    fill("Reason to withdraw", "Entered in the wrong class");
    fireEvent.click(screen.getByRole("button", { name: "Propose withdrawal" }));
    await waitFor(() => expect(postEntityOperation).toHaveBeenCalledTimes(1));
    expect(vi.mocked(postEntityOperation).mock.calls[0]).toEqual([
      unitRegisterPath("LedgerPrivateCapitalUnitRegisterWithdrawal", CAPITAL_BOOK_ID, { shareClassId: "class-a", activityId: "act-1" }),
      expect.objectContaining({ expectedRevision: 7, rationale: "Entered in the wrong class" }), expect.anything()]);
  });

  it("reads history without offering to change it, sending the knowledge time as UTC", async () => {
    serve();
    await openPanel();
    fill("As it was known at (UTC)", "2026-07-01T10:00");
    await waitFor(() => expect(vi.mocked(getEntityOperation).mock.calls.at(-1)?.[0]).toContain("knownAt=2026-07-01T10%3A00%3A00Z"));
    await screen.findByText(/This is a historical reading/);
    expect(screen.queryByText("Record a dealing")).toBeNull();
    expect(screen.queryByRole("button", { name: /^Correct dealing/ })).toBeNull();
  });

  it("shows orders that posted journals do not support", async () => {
    serve({ "ledger-tie-out": { registerNetCapital: "1090000", ledgerNetCapital: "1200000", difference: "110000", isTied: false,
      rows: [{ fundEventId: "red-a", investorId: "investor-a", dealingDate: "2026-06-30", registerAmount: "-110000", ledgerAmount: null, status: "NotPosted", issue: "No posted journal carries this order as its fund event." }] } });
    await openPanel();
    fireEvent.click(screen.getByRole("button", { name: "Compare with posted journals" }));
    const table = await screen.findByRole("table", { name: "Order to journal comparison" });
    expect(within(table).getByText("Not posted")).toBeInTheDocument();
    expect(within(table).getByText(VALUE_STATE_LABELS.unavailable)).toBeInTheDocument();
    expect(screen.getByText("Dealt orders and posted capital do not agree yet")).toBeInTheDocument();
  });
});
