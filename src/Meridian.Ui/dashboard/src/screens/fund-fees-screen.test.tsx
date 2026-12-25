import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import * as api from "@/lib/api/fund-fees.api";
import { setUpRecurringJournals } from "@/lib/api/fixed-assets.api";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import { BOOK_ID, ledgerBook } from "@/screens/accounting-trial-balance-file.fixtures";
import { FundFeesScreen } from "@/screens/fund-fees-screen";
import { feePreview, feeRun, feeSchedule, feeWorkbench } from "@/screens/fund-fees.fixtures";
import { renderWithRouter } from "@/test/render";

vi.mock("@/lib/api/fund-fees.api", () => ({ getFundFees: vi.fn(), previewFundFeeSchedule: vi.fn(), retainFundFeeSchedule: vi.fn(), runFundFeeSchedule: vi.fn(), endFundFeeSchedule: vi.fn() }));
vi.mock("@/lib/api/fixed-assets.api", () => ({ setUpRecurringJournals: vi.fn() }));
vi.mock("@/lib/ledger-reports-api", async (importOriginal) => ({ ...(await importOriginal<typeof import("@/lib/ledger-reports-api")>()), getLedgerBooks: vi.fn() }));
vi.mock("@/lib/operating-scope/use-scope-structure", () => ({ useScopeStructure: () => ({ structure: { status: "unavailable" }, loading: false, retry: () => {} }) }));

const mocked = vi.mocked(api);
const renderScreen = (search = `?ledgerBookId=${BOOK_ID}`) => renderWithRouter(<FundFeesScreen />, { initialEntries: [`/accounting/fund-fees${search}`] });
const change = (label: string | RegExp, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });
const click = (name: string) => fireEvent.click(screen.getByRole("button", { name }));

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getLedgerBooks).mockResolvedValue([ledgerBook]);
  mocked.getFundFees.mockResolvedValue(feeWorkbench());
});

function fillEvidence() {
  change("Evidence identity", "ima");
  change("Retained evidence location", "retained://ima");
  change("Evidence source system", "Vault");
  change("Evidence retained at (UTC)", "2026-10-01T00:00:00Z");
  change("Evidence custodian", "custodian");
  change("Evidence version (or supply SHA-256)", "1");
}

async function fillSchedule() {
  fireEvent.click(await screen.findByRole("button", { name: "Schedule a fee or expense" }));
  change("Legal entity id", "entity-1");
  change("Annual rate (%)", "2");
  change("Year basis", "365");
  change("First run (a month end)", "2026-10-31");
  fillEvidence();
}

describe("FundFeesScreen", () => {
  it("previews, needs confirmation, retains exactly the reviewed terms, then drafts and links the run", async () => {
    mocked.previewFundFeeSchedule.mockResolvedValue(feePreview());
    renderScreen("");
    fireEvent.change(await screen.findByLabelText("Ledger book"), { target: { value: BOOK_ID } });
    await fillSchedule();
    click("Preview runs");
    const table = await screen.findByRole("table", { name: "Previewed runs" });
    expect(within(table).getByText("$16,986.30")).toBeInTheDocument();
    expect(within(table).getByText("Not known yet")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Retain schedule" })).toBeDisabled();

    fireEvent.click(screen.getByLabelText("I reviewed the terms, dates and amounts."));
    mocked.retainFundFeeSchedule.mockResolvedValue(feeSchedule());
    mocked.getFundFees.mockResolvedValue(feeWorkbench({ schedules: [feeSchedule()] }));
    click("Retain schedule");
    expect(await screen.findByText(/^Schedule retained\./)).toBeInTheDocument();
    expect(mocked.retainFundFeeSchedule).toHaveBeenCalledWith(mocked.previewFundFeeSchedule.mock.calls[0]![0], "fingerprint-1");
    expect(screen.getByText("2% a year of opening net assets, 365-day year")).toBeInTheDocument();

    mocked.runFundFeeSchedule.mockResolvedValue([{ state: "DraftReady", summary: "" }, { state: "Blocked", summary: "" }]);
    mocked.getFundFees.mockResolvedValue(feeWorkbench({ schedules: [feeSchedule()], runs: [feeRun()] }));
    click("Draft due runs for Management fee from 2026-10-31");
    expect(await screen.findByText("1 run has a journal draft; 1 run needs attention below.")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open the 2026-10-31 Management fee journal" })).toHaveAttribute(
      "href", `/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=${BOOK_ID}&periodId=period-10&journalEntryId=journal-1`);
  });

  it("ends a schedule after its last journal and continues with new terms from the next day", async () => {
    mocked.getFundFees.mockResolvedValue(feeWorkbench({ schedules: [feeSchedule()], runs: [feeRun()] }));
    renderScreen();
    fireEvent.click(await screen.findByRole("button", { name: "End Management fee" }));
    expect(screen.getByLabelText("Last run to keep")).toHaveValue("2026-10-31");
    expect(screen.queryByRole("option", { name: "None; end it before any run" })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Confirm end" })).toBeDisabled();
    change("Reason", "Renegotiated");
    const ended = feeSchedule({ lastRunOn: "2026-10-31", endedBy: "controller", endedAtUtc: "2026-11-05T09:00:00Z", endReason: "Renegotiated" });
    mocked.endFundFeeSchedule.mockResolvedValue(ended);
    mocked.getFundFees.mockResolvedValue(feeWorkbench({ schedules: [ended], runs: [feeRun()] }));
    click("Confirm end");
    expect(await screen.findByText(/Management fee ends after the 2026-10-31 run/)).toBeInTheDocument();
    expect(mocked.endFundFeeSchedule).toHaveBeenCalledWith(expect.objectContaining({ version: 1 }), expect.anything(), "2026-10-31", "Renegotiated");

    click("Continue Management fee with new terms");
    expect(screen.getByLabelText("Accrue from (optional)")).toHaveValue("2026-11-01");
    expect(screen.getByLabelText("First run (a month end)")).toHaveValue("2026-11-30");
    expect(screen.getByLabelText("Annual rate (%)")).toHaveValue("2");
  });

  it("keeps the entered terms when the server refuses, and withdraws a preview when a term changes", async () => {
    mocked.previewFundFeeSchedule.mockResolvedValueOnce(feePreview({}, ["No schedule charges this fee from 2026-09-01 to 2026-09-30."]));
    renderScreen();
    await fillSchedule();
    click("Preview runs");
    expect(await screen.findByText("No schedule charges this fee from 2026-09-01 to 2026-09-30.")).toBeInTheDocument();
    change("Annual rate (%)", "1.5");
    expect(screen.queryByRole("region", { name: "Schedule preview" })).not.toBeInTheDocument();
    mocked.previewFundFeeSchedule.mockRejectedValueOnce(new ApiError({ path: "/p", status: 400, detail: "End that schedule first." }));
    click("Preview runs");
    expect(await screen.findByText("End that schedule first.")).toBeInTheDocument();
    expect(screen.getByLabelText("Annual rate (%)")).toHaveValue("1.5");
    mocked.previewFundFeeSchedule.mockResolvedValueOnce(feePreview({ blocker: "The period is closed." }));
    click("Preview runs");
    expect(await screen.findByText("This schedule cannot be retained yet")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Retain schedule" })).not.toBeInTheDocument();
  });

  it("asks for the close a performance fee's mark was measured at and sends it with the optional opening date", async () => {
    mocked.previewFundFeeSchedule.mockResolvedValue(feePreview());
    renderScreen();
    fireEvent.click(await screen.findByRole("button", { name: "Schedule a fee or expense" }));
    expect(screen.queryByLabelText("High-water mark date")).not.toBeInTheDocument();
    change("What to charge", "performance-fee-accrual");
    change("Legal entity id", "entity-1");
    change("Performance fee rate (%)", "20");
    change("High-water mark (USD)", "10000000");
    change("Hurdle amount (USD)", "0");
    change("First run (a month end)", "2026-10-31");
    fillEvidence();
    expect(screen.getByRole("button", { name: "Preview runs" })).toBeDisabled();
    expect(screen.getByLabelText("High-water mark date")).toHaveAccessibleDescription(/The day the mark was measured, at its close/);
    change("High-water mark date", "2025-12-31");
    change("Opening balance date (optional)", "2026-01-01");
    click("Preview runs");
    await screen.findByRole("table", { name: "Previewed runs" });
    expect(mocked.previewFundFeeSchedule.mock.calls[0]![0]).toMatchObject({ highWaterMark: 10000000, highWaterMarkDate: "2025-12-31", openingBalanceDate: "2026-01-01" });
  });

  it("offers no changes to a reader, explains refusal, and lets an administrator set up the host", async () => {
    mocked.getFundFees.mockResolvedValue(feeWorkbench({ canManage: false, schedules: [feeSchedule()] }));
    const reader = renderScreen();
    expect(await screen.findByText(/needs the Manage ledger reports permission/)).toBeInTheDocument();
    for (const name of [/^Draft due runs/, /^End /, "Schedule a fee or expense"]) expect(screen.queryByRole("button", { name })).not.toBeInTheDocument();
    reader.unmount();

    mocked.getFundFees.mockRejectedValue(new ApiError({ path: "/f", status: 403 }));
    const refused = renderScreen();
    expect(await screen.findByText("Permission required")).toBeInTheDocument();
    refused.unmount();

    mocked.getFundFees.mockResolvedValue(feeWorkbench({ schedulingIssue: "Not set up.", canSetUpScheduling: true }));
    vi.mocked(setUpRecurringJournals).mockResolvedValue({});
    renderScreen();
    fireEvent.click(await screen.findByRole("button", { name: "Set up recurring journals" }));
    await waitFor(() => expect(setUpRecurringJournals).toHaveBeenCalledOnce());
  });

  it("has no detectable accessibility violations with the forms open", async () => {
    mocked.getFundFees.mockResolvedValue(feeWorkbench({ schedules: [feeSchedule()], runs: [feeRun({ amount: 200000, reduces: true }), feeRun({ occurrenceId: "o2", state: "Blocked", amount: null, journalEntryId: null, journalStatus: null, reason: "The period is closed.", lockOwner: "controller" })] }));
    const { container } = renderScreen();
    fireEvent.click(await screen.findByRole("button", { name: "Schedule a fee or expense" }));
    change("What to charge", "performance-fee-accrual");
    click("End Management fee");
    expect((await axe(container)).violations).toEqual([]);
  });
});
