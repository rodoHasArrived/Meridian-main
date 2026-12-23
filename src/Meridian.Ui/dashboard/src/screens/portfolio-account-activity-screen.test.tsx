import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import * as api from "@/lib/api/account-activity.api";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import { PortfolioAccountActivityScreen } from "@/screens/portfolio-account-activity-screen";
import {
  CLOSING_ID, OPENING_ID, STAGE_ID, activityProfile, activityRow, activityStage, journalPreview, retentionReceipt, rollForwardReport, snapshot
} from "@/screens/portfolio-account-activity.fixtures";
import { renderWithRouter } from "@/test/render";

vi.mock("@/lib/api/account-activity.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/account-activity.api")>()),
  listAccountActivityProfiles: vi.fn(), saveAccountActivityProfile: vi.fn(), listAccountActivityStages: vi.fn(), listHoldingsMigrationStages: vi.fn(),
  stageAccountActivityFile: vi.fn(), getAccountActivityStage: vi.fn(), getAccountActivityRetention: vi.fn(), retainAccountActivityStage: vi.fn(),
  downloadAccountActivityStage: vi.fn(), downloadAccountActivityRegister: vi.fn(), previewAccountActivityJournal: vi.fn(), rollForwardAccountActivity: vi.fn()
}));
vi.mock("@/lib/ledger-reports-api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/ledger-reports-api")>()), getLedgerBooks: vi.fn()
}));

const mocked = vi.mocked(api);
const canonical = activityProfile({ profileId: api.CANONICAL_ACTIVITY_PROFILE_ID, sourceSystem: "meridian", cashSign: "InflowPositive" });
const retentionOf = (state: api.AccountActivityRetentionState, detail = "") => ({ stageId: STAGE_ID, state, detail, registerEntries: 0, receipt: null });

function renderScreen(search = "") {
  return renderWithRouter(<PortfolioAccountActivityScreen />, { initialEntries: [`/portfolio/account-activity${search}`] });
}

beforeEach(() => {
  vi.resetAllMocks();
  mocked.listAccountActivityProfiles.mockResolvedValue({ profiles: [canonical, activityProfile()], unreadable: 0 });
  mocked.listAccountActivityStages.mockResolvedValue({ stages: [], truncated: false, unreadable: 0 });
  mocked.listHoldingsMigrationStages.mockResolvedValue({
    stages: [snapshot({ stageId: CLOSING_ID, asOfDate: "2026-12-09", sourceFileName: "closing.csv" }), snapshot()], truncated: false, unreadable: 0
  });
  mocked.getAccountActivityStage.mockResolvedValue(activityStage());
  mocked.getAccountActivityRetention.mockResolvedValue(retentionOf("Open"));
  vi.mocked(getLedgerBooks).mockResolvedValue([]);
});

describe("PortfolioAccountActivityScreen", () => {
  it("runs from choosing a profile to a retained receipt, with consent and confirmation before anything is kept", async () => {
    mocked.stageAccountActivityFile.mockResolvedValue(activityStage());
    mocked.retainAccountActivityStage.mockResolvedValue(retentionReceipt());
    renderScreen();
    fireEvent.change(await screen.findByLabelText("Profile"), { target: { value: "custodian-monthly" } });
    const file = new File(["Art;Depot\n"], "december.csv", { type: "text/csv" });
    fireEvent.change(screen.getByLabelText("Activity file"), { target: { files: [file] } });
    fireEvent.click(screen.getByRole("button", { name: "Stage file" }));

    const summary = await screen.findByLabelText("Stage summary");
    expect(mocked.stageAccountActivityFile).toHaveBeenCalledWith("custodian-monthly", file);
    expect(within(summary).getByText("1 rejected, 0 duplicate, 0 conflicting, 0 stale")).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Stage diagnostics" })).toHaveTextContent("A source transaction id is required.");

    expect(await screen.findByRole("button", { name: "Review retention" })).toBeDisabled();
    fireEvent.click(screen.getByLabelText(/Retain without the excluded rows/));
    fireEvent.click(screen.getByRole("button", { name: "Review retention" }));
    expect(mocked.retainAccountActivityStage).not.toHaveBeenCalled();
    fireEvent.click(within(screen.getByRole("group", { name: "Confirm retention" })).getByRole("button", { name: "Confirm and retain" }));

    const receipt = await screen.findByLabelText("Retention receipt");
    expect(mocked.retainAccountActivityStage).toHaveBeenCalledWith(STAGE_ID, { expectedStageHash: "5ea1", retainWithExclusions: true });
    expect(within(receipt).getByText("Dec 5, 2026, 11:00 UTC by ops@example.test")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Review retention" })).not.toBeInTheDocument();
  });

  it("restores a retained stage and its roll-forward from the link without retaining again", async () => {
    mocked.getAccountActivityRetention.mockResolvedValue({ ...retentionOf("Retained"), registerEntries: 2, receipt: retentionReceipt({ alreadyRetained: true }) });
    mocked.rollForwardAccountActivity.mockResolvedValue(rollForwardReport());
    renderScreen(`?stageId=${STAGE_ID}&openingStageId=${OPENING_ID}&closingStageId=${CLOSING_ID}&cashDateBasis=TradeDate`);

    expect(await screen.findByLabelText("Retention receipt")).toBeInTheDocument();
    const result = await screen.findByRole("region", { name: "Roll-forward result" });
    expect(within(result).getByText("Breaks found")).toBeInTheDocument();
    expect(within(result).getByRole("table", { name: "Cash roll-forward" })).toHaveTextContent("-100.00 USD");
    expect(mocked.rollForwardAccountActivity).toHaveBeenCalledWith(
      { openingStageId: OPENING_ID, closingStageId: CLOSING_ID, cashDateBasis: "TradeDate", identityBasis: "SourceIdentifiers", activityStageId: STAGE_ID }, expect.anything());
    expect(mocked.retainAccountActivityStage).not.toHaveBeenCalled();
  });

  it("waits for every roll-forward input to be stated and drops a report when an input changes", async () => {
    mocked.rollForwardAccountActivity.mockResolvedValueOnce(rollForwardReport()).mockRejectedValueOnce(
      new ApiError({ path: "/r", status: 400, detail: "The opening snapshot must be observed before the closing snapshot." }));
    renderScreen(`?stageId=${STAGE_ID}`);
    expect(await screen.findAllByRole("option", { name: /closing\.csv/ })).toHaveLength(2);
    fireEvent.change(screen.getByLabelText("Opening snapshot"), { target: { value: OPENING_ID } });
    fireEvent.change(screen.getByLabelText("Closing snapshot"), { target: { value: CLOSING_ID } });
    expect(mocked.rollForwardAccountActivity).not.toHaveBeenCalled();
    fireEvent.change(screen.getByLabelText("Cash falls on"), { target: { value: "TradeDate" } });
    expect(await screen.findByRole("region", { name: "Roll-forward result" })).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("Closing snapshot"), { target: { value: OPENING_ID } });
    expect(await screen.findByText("The opening snapshot must be observed before the closing snapshot.")).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Roll-forward result" })).not.toBeInTheDocument();
  });

  it("records a dropped transaction as cancelled only when it is selected, explained and confirmed", async () => {
    mocked.getAccountActivityStage.mockResolvedValue(activityStage({
      status: "Ready", rows: [activityRow({ classification: "Unchanged" })],
      notInFile: [{ sourceTransactionId: "R-9", sourceRevision: 1, activityType: "Buy", tradeDate: "2026-12-03", instrumentIdType: "TICKER", instrumentId: "AAPL", quantity: 2, netCashAmount: -20, currency: "USD" }]
    }));
    mocked.retainAccountActivityStage.mockResolvedValue(retentionReceipt({ newTransactions: 0, cancelled: 1 }));
    renderScreen(`?stageId=${STAGE_ID}`);
    expect(await screen.findByRole("table", { name: "Retained transactions not in this file" })).toHaveTextContent("-20.00 USD");
    const review = screen.getByRole("button", { name: "Review retention" });
    expect(review).toBeDisabled();
    fireEvent.click(screen.getByLabelText("Record R-9 as cancelled"));
    expect(review).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Why are they cancelled?"), { target: { value: " Bust notice " } });
    fireEvent.click(review);
    const confirm = screen.getByRole("group", { name: "Confirm retention" });
    expect(confirm).toHaveTextContent("Recorded as cancelledR-9ReasonBust notice");
    expect(screen.getByLabelText("Record R-9 as cancelled")).toBeDisabled();
    fireEvent.click(within(confirm).getByRole("button", { name: "Confirm and retain" }));
    await screen.findByLabelText("Retention receipt");
    expect(mocked.retainAccountActivityStage).toHaveBeenCalledWith(STAGE_ID,
      { expectedStageHash: "5ea1", retainWithExclusions: false, cancelTransactionIds: ["R-9"], cancellationReason: "Bust notice" });
  });

  it("re-reads the roll-forward through the Security Master and shows splits and matches", async () => {
    mocked.rollForwardAccountActivity.mockResolvedValueOnce(rollForwardReport()).mockResolvedValueOnce(rollForwardReport({
      identities: [{ identifierType: "TICKER", identifier: "OLDT", firstDate: "2026-11-30", lastDate: "2026-11-30", status: "AssumedFromCurrentRecord", securityId: "sec-1", candidateSecurityIds: ["sec-1"] }],
      corporateActions: [{ instrumentKey: "SECURITY:sec-1:USD", sourceTransactionId: "S-1", tradeDate: "2026-12-05", unitsBefore: 100, splitFrom: 1, splitTo: 4, statedChange: 330, ratioChange: 300, status: "Break", note: "Activity before 2026-12-05 may be missing." }]
    }));
    renderScreen(`?stageId=${STAGE_ID}&openingStageId=${OPENING_ID}&closingStageId=${CLOSING_ID}&cashDateBasis=TradeDate`);
    await screen.findByRole("region", { name: "Roll-forward result" });
    expect(screen.queryByRole("table", { name: "Instrument matches" })).not.toBeInTheDocument();
    fireEvent.change(screen.getByLabelText("Match instruments by"), { target: { value: "SecurityMasterAsOfOrCurrent" } });
    expect(await screen.findByRole("table", { name: "Instrument matches" })).toHaveTextContent("Assumed from today's record");
    expect(screen.getByRole("table", { name: "Corporate action ratios" })).toHaveTextContent("+330");
    expect(mocked.rollForwardAccountActivity).toHaveBeenLastCalledWith(expect.objectContaining({ identityBasis: "SecurityMasterAsOfOrCurrent" }), expect.anything());
  });

  it("shows why a refused retention was refused and re-reads the state that now holds", async () => {
    mocked.getAccountActivityRetention.mockResolvedValueOnce(retentionOf("Open"))
      .mockResolvedValue(retentionOf("Outdated", "The account's activity register changed after this preview."));
    mocked.getAccountActivityStage.mockResolvedValue(activityStage({ status: "Ready" }));
    mocked.retainAccountActivityStage.mockRejectedValue(new ApiError({ path: "/retain", status: 409, detail: "Restage the file." }));
    renderScreen(`?stageId=${STAGE_ID}`);
    fireEvent.click(await screen.findByRole("button", { name: "Review retention" }));
    fireEvent.click(screen.getByRole("button", { name: "Confirm and retain" }));
    expect(await screen.findByText("This preview is outdated")).toBeInTheDocument();
    expect(screen.getByText("Restage the file.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Review retention" })).not.toBeInTheDocument();
  });

  it("saves a new profile through the server and keeps the entries when the server refuses it", async () => {
    mocked.saveAccountActivityProfile
      .mockRejectedValueOnce(new ApiError({ path: "/p", status: 400, detail: "State the net cash sign convention; it is never assumed." }))
      .mockResolvedValueOnce(activityProfile({ profileId: "new-broker", sourceSystem: "new-broker" }));
    renderScreen();
    fireEvent.click(await screen.findByRole("button", { name: "New profile" }));
    fireEvent.change(screen.getByLabelText("Profile id"), { target: { value: "new-broker" } });
    fireEvent.change(screen.getByLabelText("Activity type (required)"), { target: { value: "Kind" } });
    fireEvent.change(screen.getByLabelText(/Activity codes/), { target: { value: "BOT = buy" } });
    fireEvent.click(screen.getByRole("button", { name: "Save profile" }));
    expect(await screen.findByText(/it is never assumed/)).toBeInTheDocument();
    expect(mocked.saveAccountActivityProfile.mock.calls[0][0]).toMatchObject({ cashSign: null, columns: { activity_type: "Kind" }, activityTypeValues: { BOT: "buy" } });
    expect(screen.getByLabelText("Activity type (required)")).toHaveValue("Kind");

    fireEvent.change(screen.getByLabelText("Net cash direction"), { target: { value: "InflowPositive" } });
    fireEvent.click(screen.getByRole("button", { name: "Save profile" }));
    await waitFor(() => expect(screen.getByLabelText("Profile")).toHaveValue("new-broker"));
  });

  it("evaluates a measured row against a book's posting rules and shows the review reason", async () => {
    mocked.getAccountActivityStage.mockResolvedValue(activityStage({ rows: [activityRow({ sourceTransactionId: "B-1", journalPreview: journalPreview() })] }));
    vi.mocked(getLedgerBooks).mockResolvedValue([{ ledgerBookId: "book-1", fundProfileId: "fund-1", displayName: "Main book" } as never]);
    mocked.previewAccountActivityJournal.mockResolvedValue(journalPreview({ ruleId: "unresolved", reviewReason: "No active rule for SecurityPurchaseSettled.", journalLines: [] }));
    renderScreen(`?stageId=${STAGE_ID}`);
    expect(await screen.findByRole("table", { name: "Journal proposed by the file" })).toHaveTextContent("1,017.00 USD");
    await screen.findByRole("option", { name: "Main book" });
    fireEvent.change(screen.getByLabelText("Ledger book"), { target: { value: "book-1" } });
    fireEvent.click(screen.getByRole("button", { name: "Evaluate posting rules" }));
    expect(await screen.findByText(/No active rule for SecurityPurchaseSettled/)).toBeInTheDocument();
    expect(mocked.previewAccountActivityJournal).toHaveBeenCalledWith(STAGE_ID, 2, { fundProfileId: "fund-1", ledgerBookId: "book-1" });
  });

  it("opens a listed stage, and says when records are unreadable or access is refused", async () => {
    mocked.listAccountActivityStages.mockResolvedValue({ stages: [activityStage()], truncated: true, unreadable: 1 });
    renderScreen();
    expect(await screen.findByText("1 retained stage could not be read")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: /Open stage december\.csv/ }));
    expect(await screen.findByLabelText("Stage summary")).toBeInTheDocument();
    expect(mocked.getAccountActivityStage).toHaveBeenCalledWith(STAGE_ID, expect.anything());
  });

  it("explains a missing permission instead of showing an empty workflow", async () => {
    mocked.listAccountActivityProfiles.mockRejectedValue(new ApiError({ path: "/p", status: 403 }));
    mocked.listAccountActivityStages.mockRejectedValue(new ApiError({ path: "/s", status: 403 }));
    renderScreen();
    expect(await screen.findByText(/You cannot load the mapping profiles.*Manage fund structure/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Stage file" })).toBeDisabled();
  });

  it("never shows a late retention of one stage on the stage opened after it", async () => {
    const other = activityStage({ stageId: "d".repeat(32), sourceFileName: "january.csv", status: "Ready" });
    const first = activityStage({ status: "Ready" });
    mocked.listAccountActivityStages.mockResolvedValue({ stages: [first, other], truncated: false, unreadable: 0 });
    mocked.getAccountActivityStage.mockImplementation(async (id) => (id === STAGE_ID ? first : other));
    let finish: (receipt: ReturnType<typeof retentionReceipt>) => void = () => undefined;
    mocked.retainAccountActivityStage.mockReturnValue(new Promise((resolve) => { finish = resolve; }));
    renderScreen(`?stageId=${STAGE_ID}`);
    fireEvent.click(await screen.findByRole("button", { name: "Review retention" }));
    fireEvent.click(screen.getByRole("button", { name: "Confirm and retain" }));
    fireEvent.click(screen.getByRole("button", { name: /Open stage january/ }));
    expect(await screen.findByText(/Review january\.csv/)).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: "Review retention" })).toBeEnabled();
    await act(async () => finish(retentionReceipt()));
    expect(screen.queryByLabelText("Retention receipt")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Review retention" })).toBeEnabled();
  });

  it("does not claim a snapshot is missing when the listing is incomplete", async () => {
    mocked.listHoldingsMigrationStages.mockResolvedValue({ stages: [snapshot({ accountId: "OTHER" })], truncated: true, unreadable: 1 });
    renderScreen(`?stageId=${STAGE_ID}`);
    expect(await screen.findByText("No ready holdings snapshot of account ACCT-001 among the 1 stages listed")).toBeInTheDocument();
    expect(screen.getByText(/1 retained stage could not be read/)).toBeInTheDocument();
  });
});
