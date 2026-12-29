import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import * as api from "@/lib/api/fixed-assets.api";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import { BOOK_ID, ledgerBook } from "@/screens/accounting-trial-balance-file.fixtures";
import { FixedAssetsScreen } from "@/screens/fixed-assets-screen";
import { asset, run, schedule, schedulePreview, workbench } from "@/screens/fixed-assets.fixtures";
import { renderWithRouter } from "@/test/render";

vi.mock("@/lib/api/fixed-assets.api", () => ({
  getFixedAssets: vi.fn(), saveFixedAsset: vi.fn(), previewDepreciationSchedule: vi.fn(), retainDepreciationSchedule: vi.fn(), runDepreciationSchedule: vi.fn(), setUpRecurringJournals: vi.fn()
}));
vi.mock("@/lib/ledger-reports-api", async (importOriginal) => ({ ...(await importOriginal<typeof import("@/lib/ledger-reports-api")>()), getLedgerBooks: vi.fn() }));
vi.mock("@/lib/operating-scope/use-scope-structure", () => ({ useScopeStructure: () => ({ structure: { status: "unavailable" }, loading: false, retry: () => {} }) }));

const mocked = vi.mocked(api);
const renderScreen = (search = `?ledgerBookId=${BOOK_ID}`) => renderWithRouter(<FixedAssetsScreen />, { initialEntries: [`/accounting/fixed-assets${search}`] });
const change = (label: string | RegExp, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });
const click = (name: string) => fireEvent.click(screen.getByRole("button", { name }));

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getLedgerBooks).mockResolvedValue([ledgerBook]);
  mocked.getFixedAssets.mockResolvedValue(workbench());
});

async function fillAsset() {
  fireEvent.click(await screen.findByRole("button", { name: "Register an asset" }));
  change("Asset name", "Office server");
  change("Cost (USD)", "36000");
  change("In service from", "2026-01-01");
  change("Useful life in months", "36");
  change("Invoice or source location", "evidence://invoice-1");
}

function fillSchedule() {
  change("Legal entity id", "entity-1");
  change("First run (a month end)", "2026-11-30");
  change("Evidence identity", "policy");
  change("Retained evidence location", "retained://policy");
  change("Evidence source system", "Vault");
  change("Evidence retained at (UTC)", "2026-10-01T00:00:00Z");
  change("Evidence custodian", "custodian");
  change("Evidence version (or supply SHA-256)", "1");
}

describe("FixedAssetsScreen", () => {
  it("registers an asset only after its earlier depreciation is stated, and retries with the same id", async () => {
    renderScreen("");
    fireEvent.change(await screen.findByLabelText("Ledger book"), { target: { value: BOOK_ID } });
    await fillAsset();
    expect(screen.getByRole("button", { name: "Register asset" })).toBeDisabled();
    expect(screen.getByText("Say whether depreciation before this month is already in the ledger.")).toBeInTheDocument();
    change("Depreciation before this month", "recorded");
    change("Recorded through (a month end)", "2026-10-31");

    mocked.saveFixedAsset.mockRejectedValueOnce(new TypeError("Failed to fetch"));
    click("Register asset");
    expect(await screen.findByText(/it is recorded once/)).toBeInTheDocument();

    mocked.saveFixedAsset.mockResolvedValue({});
    mocked.getFixedAssets.mockResolvedValue(workbench({ assets: [asset()] }));
    click("Register asset");
    expect(await screen.findByText("Office server is registered.")).toBeInTheDocument();
    const [first, second] = mocked.saveFixedAsset.mock.calls;
    expect(second).toEqual(first);
    expect(first![0]).toMatchObject({ fundProfileId: "fund-alpha", ledgerBookId: BOOK_ID, depreciatedThrough: "2026-10-31", asset: { cost: 36000, method: "StraightLine" } });
    expect(within(screen.getByRole("table", { name: "Fixed assets" })).getByText("Depreciating")).toBeInTheDocument();
  });

  it("previews, needs confirmation, retains exactly the reviewed schedule, then drafts and links the run", async () => {
    mocked.getFixedAssets.mockResolvedValue(workbench({ assets: [asset()] }));
    mocked.previewDepreciationSchedule.mockResolvedValue(schedulePreview());
    renderScreen();
    await screen.findByRole("form", { name: "New depreciation schedule" });
    fillSchedule();
    click("Preview runs");
    expect(within(await screen.findByRole("table", { name: "Previewed runs" })).getByText("Due now")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Retain schedule" })).toBeDisabled();
    expect(mocked.retainDepreciationSchedule).not.toHaveBeenCalled();

    fireEvent.click(screen.getByLabelText("I reviewed the runs and their amounts."));
    mocked.retainDepreciationSchedule.mockResolvedValue(schedule);
    mocked.getFixedAssets.mockResolvedValue(workbench({ assets: [asset()], schedules: [schedule] }));
    click("Retain schedule");
    expect(await screen.findByText(/^Schedule retained\./)).toBeInTheDocument();
    expect(mocked.retainDepreciationSchedule).toHaveBeenCalledWith(mocked.previewDepreciationSchedule.mock.calls[0]![0], "fingerprint-1");

    mocked.runDepreciationSchedule.mockResolvedValue([{ state: "DraftReady", summary: "" }]);
    mocked.getFixedAssets.mockResolvedValue(workbench({ assets: [asset()], schedules: [schedule], runs: [run()] }));
    click("Draft due runs");
    expect(await screen.findByText("1 run has a journal draft.")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open the 2026-11-30 depreciation journal" })).toHaveAttribute(
      "href", `/accounting/journal-entries?fundProfileId=fund-alpha&ledgerBookId=${BOOK_ID}&periodId=period-11&journalEntryId=journal-1`);
  });

  it("withdraws a preview when an input changes and reports a stale one", async () => {
    mocked.getFixedAssets.mockResolvedValue(workbench({ assets: [asset()] }));
    mocked.previewDepreciationSchedule.mockResolvedValue(schedulePreview());
    renderScreen();
    await screen.findByRole("form", { name: "New depreciation schedule" });
    fillSchedule();
    click("Preview runs");
    await screen.findByRole("region", { name: "Schedule preview" });
    change("How often", "Quarterly");
    expect(screen.queryByRole("region", { name: "Schedule preview" })).not.toBeInTheDocument();

    click("Preview runs");
    fireEvent.click(await screen.findByLabelText("I reviewed the runs and their amounts."));
    mocked.retainDepreciationSchedule.mockRejectedValue(new ApiError({ path: "/s", status: 409, detail: "The register changed after this preview. Preview it again." }));
    click("Retain schedule");
    expect(await screen.findByText("The register changed after this preview. Preview it again.")).toBeInTheDocument();
  });

  it("does not offer retention while a run is blocked", async () => {
    mocked.getFixedAssets.mockResolvedValue(workbench({ assets: [asset()] }));
    mocked.previewDepreciationSchedule.mockResolvedValue(schedulePreview({ blocker: "The period is closed." }));
    renderScreen();
    await screen.findByRole("form", { name: "New depreciation schedule" });
    fillSchedule();
    click("Preview runs");
    expect(await screen.findByText("This schedule cannot be retained yet")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Retain schedule" })).not.toBeInTheDocument();
  });

  it("states earlier depreciation and retires an asset with evidence", async () => {
    mocked.getFixedAssets.mockResolvedValue(workbench({ assets: [asset({ depreciatedThrough: null, posted: 0 })] }));
    mocked.saveFixedAsset.mockResolvedValue({});
    renderScreen();
    fireEvent.click(await screen.findByRole("button", { name: "Show Office server" }));
    click("State earlier depreciation");
    change("Depreciation before this month", "none");
    change("Supporting source location", "evidence://memo");
    click("Record");
    await waitFor(() => expect(mocked.saveFixedAsset).toHaveBeenCalledWith(expect.objectContaining({ depreciatedThrough: "2025-12-31", retiredOn: null })));
    await screen.findByText("Earlier depreciation of Office server is recorded.");
    click("Retire asset");
    expect(screen.getByRole("button", { name: "Confirm retirement" })).toBeDisabled();
    change("Retired on", "2026-12-31");
    change("Supporting source location", "evidence://sale");
    click("Confirm retirement");
    await waitFor(() => expect(mocked.saveFixedAsset).toHaveBeenLastCalledWith(expect.objectContaining({ retiredOn: "2026-12-31", evidenceUri: "evidence://sale" })));
  });

  it("lets an administrator set up recurring journals and tells others who can", async () => {
    const issue = "Recurring journals have not been set up.";
    mocked.getFixedAssets.mockResolvedValue(workbench({ schedulingIssue: issue }));
    const first = renderScreen();
    expect(await screen.findByText(/An administrator can set them up here/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Set up recurring journals" })).not.toBeInTheDocument();
    first.unmount();

    mocked.getFixedAssets.mockResolvedValue(workbench({ schedulingIssue: issue, canSetUpScheduling: true }));
    mocked.setUpRecurringJournals.mockResolvedValue({});
    renderScreen();
    await screen.findByRole("button", { name: "Set up recurring journals" });
    mocked.getFixedAssets.mockResolvedValue(workbench());
    click("Set up recurring journals");
    expect(await screen.findByText("Recurring journals are set up.")).toBeInTheDocument();
  });

  it("offers no changes to a reader, and explains refusal, an unknown book and an empty company", async () => {
    mocked.getFixedAssets.mockResolvedValue(workbench({ canManage: false, assets: [asset()], schedules: [schedule] }));
    const reader = renderScreen();
    fireEvent.click(await screen.findByRole("button", { name: "Show Office server" }));
    for (const name of ["Register an asset", "Retire asset", "Draft due runs"]) expect(screen.queryByRole("button", { name })).not.toBeInTheDocument();
    reader.unmount();

    mocked.getFixedAssets.mockRejectedValue(new ApiError({ path: "/f", status: 403 }));
    const refused = renderScreen();
    expect(await screen.findByText("Permission required")).toBeInTheDocument();
    refused.unmount();

    const unknown = renderScreen("?ledgerBookId=other");
    expect(await screen.findByText("The linked ledger book is not available")).toBeInTheDocument();
    unknown.unmount();

    vi.mocked(getLedgerBooks).mockResolvedValue([]);
    renderScreen("");
    expect(await screen.findByText("There are no ledger books in this company")).toBeInTheDocument();
  });

  it("has no detectable accessibility violations with the forms open", async () => {
    mocked.getFixedAssets.mockResolvedValue(workbench({ assets: [asset()], runs: [run({ state: "Blocked", journalStatus: null, journalEntryId: null, reason: "The period is closed.", lockOwner: "controller" })] }));
    const { container } = renderScreen();
    fireEvent.click(await screen.findByRole("button", { name: "Show Office server" }));
    click("Register an asset");
    expect((await axe(container)).violations).toEqual([]);
  });
});
