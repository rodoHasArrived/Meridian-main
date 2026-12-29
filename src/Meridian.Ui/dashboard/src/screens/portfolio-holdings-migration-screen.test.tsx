import { act, fireEvent, screen, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  acceptHoldingsMigrationStage,
  getHoldingsMigrationProfile,
  getHoldingsMigrationStage,
  getPortfolioImportRun,
  reconcileHoldingsMigration,
  stageHoldingsMigrationFile
} from "@/lib/api/holdings-migration.api";
import { listHoldingsMigrationStages } from "@/lib/api/account-activity.api";
import { PortfolioHoldingsMigrationScreen } from "@/screens/portfolio-holdings-migration-screen";
import { ACCOUNT_ID, BOOK_ID, PERIOD_ID, RUN_ID, profileRecord, reportFixture, runFixture, stageFixture } from "@/screens/portfolio-holdings-migration.fixtures";
import { renderWithRouter } from "@/test/render";

vi.mock("@/lib/api/holdings-migration.api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/api/holdings-migration.api")>();
  return {
    ...actual,
    getHoldingsMigrationProfile: vi.fn(),
    stageHoldingsMigrationFile: vi.fn(),
    getHoldingsMigrationStage: vi.fn(),
    acceptHoldingsMigrationStage: vi.fn(),
    getPortfolioImportRun: vi.fn(),
    reconcileHoldingsMigration: vi.fn(),
    downloadHoldingsMigrationRejections: vi.fn(),
    downloadHoldingsMigrationStageHoldings: vi.fn(),
    downloadHoldingsMigrationRunHoldings: vi.fn()
  };
});

vi.mock("@/lib/api/account-activity.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/account-activity.api")>()), listHoldingsMigrationStages: vi.fn()
}));

const route = "/portfolio/holdings-migration";

function renderScreen(search = "") {
  return renderWithRouter(<PortfolioHoldingsMigrationScreen />, { initialEntries: [`${route}${search}`] });
}

async function loadProfileAndStage() {
  vi.mocked(getHoldingsMigrationProfile).mockResolvedValue(profileRecord());
  vi.mocked(stageHoldingsMigrationFile).mockResolvedValue(stageFixture());
  renderScreen();
  fireEvent.change(screen.getByLabelText("Profile id"), { target: { value: "legacy-pms" } });
  fireEvent.click(screen.getByRole("button", { name: "Load profile" }));
  expect(await screen.findByText("LegacyPMS")).toBeInTheDocument();
  const file = new File(["Ticker,Units\nAAPL,100\n"], "legacy.csv", { type: "text/csv" });
  fireEvent.change(screen.getByLabelText("Holdings file"), { target: { files: [file] } });
  fireEvent.click(screen.getByRole("button", { name: "Stage file" }));
  await screen.findByText(/3\. Review stage/);
  return file;
}

function fillAcceptForm() {
  fireEvent.change(screen.getByLabelText("Financial account id"), { target: { value: ACCOUNT_ID } });
  fireEvent.change(screen.getByLabelText("Ledger book id"), { target: { value: BOOK_ID } });
  fireEvent.change(screen.getByLabelText("Accounting period id"), { target: { value: PERIOD_ID } });
}

beforeEach(() => {
  vi.clearAllMocks();
  vi.mocked(listHoldingsMigrationStages).mockResolvedValue({ stages: [], truncated: false, unreadable: 0 });
});

describe("PortfolioHoldingsMigrationScreen", () => {
  it("starts empty with the canonical profile id and no fabricated figures", async () => {
    renderScreen();
    expect(screen.getByLabelText("Profile id")).toHaveValue("meridian-holdings-snapshot-v1");
    expect(screen.getByText(/The built-in Meridian holdings snapshot profile/)).toBeInTheDocument();
    expect(screen.queryByText("meridian-holdings-snapshot-v1")).not.toBeInTheDocument();
    expect(screen.getByText("No stage yet")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Stage file" })).toBeDisabled();
    expect(getHoldingsMigrationProfile).not.toHaveBeenCalled();
    vi.mocked(getHoldingsMigrationProfile).mockResolvedValue(profileRecord());
    fireEvent.click(screen.getByRole("button", { name: "Load profile" }));
    expect(getHoldingsMigrationProfile).toHaveBeenCalledWith("meridian-holdings-snapshot-v1", expect.anything());
    expect(await screen.findByText("LegacyPMS")).toBeInTheDocument();
  });

  it("stages a file and shows the review summary with exports", async () => {
    const file = await loadProfileAndStage();
    expect(stageHoldingsMigrationFile).toHaveBeenCalledWith("legacy-pms", file);
    const summary = screen.getByLabelText("Stage summary");
    expect(within(summary).getByText("ACC-1")).toBeInTheDocument();
    expect(within(summary).getByText("Mar 31, 2026")).toBeInTheDocument();
    expect(within(summary).getByText("3 of 5")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Download rejections.csv (2)" })).toBeEnabled();
    expect(screen.getByRole("table", { name: "Stage diagnostics" })).toHaveTextContent("InvalidDecimal");
    expect(screen.getByRole("table", { name: "Control totals by currency" })).toHaveTextContent("9,000.00 USD known (1 unknown)");
  });

  it("accepts only after an explicit confirmation and shows the resulting run", async () => {
    await loadProfileAndStage();
    vi.mocked(acceptHoldingsMigrationStage).mockResolvedValue(runFixture());

    fireEvent.click(screen.getByRole("button", { name: "Review acceptance" }));
    expect(await screen.findByText("Enter the financial account id (a GUID).")).toBeInTheDocument();
    expect(acceptHoldingsMigrationStage).not.toHaveBeenCalled();

    fillAcceptForm();
    fireEvent.click(screen.getByLabelText(/Prepare an opening-balance draft/));
    fireEvent.click(screen.getByRole("button", { name: "Review acceptance" }));
    const confirm = screen.getByRole("group", { name: "Confirm acceptance" });
    expect(within(confirm).getByText("Requested (queued for approval)")).toBeInTheDocument();
    expect(acceptHoldingsMigrationStage).not.toHaveBeenCalled();

    fireEvent.click(within(confirm).getByRole("button", { name: "Confirm and run import" }));
    expect(await screen.findByText(RUN_ID)).toBeInTheDocument();
    expect(acceptHoldingsMigrationStage).toHaveBeenCalledTimes(1);
    expect(vi.mocked(acceptHoldingsMigrationStage).mock.calls[0]).toEqual(["stage-aaaa", expect.objectContaining({
      expectedStageHash: "f00dbabe0123456789", financialAccountId: ACCOUNT_ID, ledgerBookId: BOOK_ID, periodId: PERIOD_ID,
      prepareOpeningBalances: true, runId: expect.stringMatching(/^[0-9a-f-]{36}$/)
    })]);
    expect(screen.getByText(/Draft queued for human approval/)).toBeInTheDocument();
    expect(screen.queryByText("4. Accept into an account")).not.toBeInTheDocument();
  });

  it("shows a 409 conflict with server detail and retries with the same run id", async () => {
    await loadProfileAndStage();
    vi.mocked(acceptHoldingsMigrationStage)
      .mockRejectedValueOnce(new ApiError({ path: "/accept", status: 409, detail: "Mapping profile legacy-pms changed from revision 3 to 4 after this preview." }))
      .mockResolvedValueOnce(runFixture());
    fillAcceptForm();
    fireEvent.click(screen.getByRole("button", { name: "Review acceptance" }));
    fireEvent.click(screen.getByRole("button", { name: "Confirm and run import" }));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Conflict with the retained record");
    expect(alert).toHaveTextContent("changed from revision 3 to 4");

    fireEvent.click(screen.getByRole("button", { name: "Confirm and run import" }));
    await screen.findByText(RUN_ID);
    const [first, second] = vi.mocked(acceptHoldingsMigrationStage).mock.calls;
    expect(second[1].runId).toBe(first[1].runId);
  });

  it("explains a missing permission on acceptance", async () => {
    await loadProfileAndStage();
    vi.mocked(acceptHoldingsMigrationStage).mockRejectedValue(new ApiError({ path: "/accept", status: 403 }));
    fillAcceptForm();
    fireEvent.click(screen.getByRole("button", { name: "Review acceptance" }));
    fireEvent.click(screen.getByRole("button", { name: "Confirm and run import" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(/Permission required.*Manage fund structure.*human operator/);
  });

  it("shows server validation detail when staging is rejected", async () => {
    vi.mocked(getHoldingsMigrationProfile).mockResolvedValue(profileRecord());
    vi.mocked(stageHoldingsMigrationFile).mockRejectedValue(new ApiError({ path: "/stages", status: 422, detail: "Holdings files must be UTF-8 text or an .xlsx workbook." }));
    renderScreen("?profileId=legacy-pms");
    await screen.findByText("LegacyPMS");
    fireEvent.change(screen.getByLabelText("Holdings file"), { target: { files: [new File(["x"], "bad.bin")] } });
    fireEvent.click(screen.getByRole("button", { name: "Stage file" }));
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("The file or request was rejected");
    expect(alert).toHaveTextContent("Holdings files must be UTF-8 text or an .xlsx workbook.");
  });

  it("reports a missing profile and a forbidden profile read", async () => {
    vi.mocked(getHoldingsMigrationProfile).mockRejectedValueOnce(new ApiError({ path: "/p", status: 404 }));
    renderScreen("?profileId=missing-profile");
    expect(await screen.findByText("Mapping profile not found")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Stage file" })).toBeDisabled();

    vi.mocked(getHoldingsMigrationProfile).mockRejectedValueOnce(new ApiError({ path: "/p", status: 403 }));
    fireEvent.click(screen.getByRole("button", { name: "Load profile" }));
    expect(await screen.findByText("Permission required")).toBeInTheDocument();
  });

  it("rejects an invalid profile id without calling the server", () => {
    renderScreen();
    fireEvent.change(screen.getByLabelText("Profile id"), { target: { value: "Bad Id" } });
    fireEvent.click(screen.getByRole("button", { name: "Load profile" }));
    expect(screen.getByRole("alert")).toHaveTextContent(/lowercase/);
    expect(getHoldingsMigrationProfile).not.toHaveBeenCalled();
  });

  it("restores stage and run from the URL by reading them, never re-running acceptance", async () => {
    vi.mocked(getHoldingsMigrationProfile).mockResolvedValue(profileRecord());
    vi.mocked(getHoldingsMigrationStage).mockResolvedValue(stageFixture());
    vi.mocked(getPortfolioImportRun).mockResolvedValue(runFixture());
    renderScreen(`?profileId=legacy-pms&stageId=stage-aaaa&runId=${RUN_ID}`);
    expect(await screen.findByText(RUN_ID)).toBeInTheDocument();
    await screen.findByText(/3\. Review stage/);
    expect(getHoldingsMigrationStage).toHaveBeenCalledWith("stage-aaaa", expect.anything());
    expect(getPortfolioImportRun).toHaveBeenCalledWith(RUN_ID, expect.anything());
    expect(acceptHoldingsMigrationStage).not.toHaveBeenCalled();
    expect(screen.queryByRole("button", { name: "Review acceptance" })).not.toBeInTheDocument();
  });

  it("shows an explicit not-found state for a restored stage id", async () => {
    vi.mocked(getHoldingsMigrationStage).mockRejectedValue(new ApiError({ path: "/s", status: 404 }));
    renderScreen("?stageId=gone");
    expect(await screen.findByText("Stage not found")).toBeInTheDocument();
  });

  it("blocks acceptance for a blocked stage", async () => {
    vi.mocked(getHoldingsMigrationStage).mockResolvedValue(stageFixture({ status: "Blocked" }));
    renderScreen("?stageId=stage-aaaa");
    expect(await screen.findByText("This stage cannot be accepted")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Review acceptance" })).not.toBeInTheDocument();
  });

  it("reconciles against another stage and shows the breaks", async () => {
    vi.mocked(getHoldingsMigrationStage).mockResolvedValue(stageFixture());
    vi.mocked(reconcileHoldingsMigration).mockResolvedValue(reportFixture());
    renderScreen("?stageId=stage-aaaa");
    await screen.findByText(/3\. Review stage/);

    fireEvent.click(screen.getByRole("button", { name: "Reconcile" }));
    expect(screen.getByText("Enter the destination stage id.")).toBeInTheDocument();
    expect(reconcileHoldingsMigration).not.toHaveBeenCalled();

    fireEvent.change(screen.getByLabelText("Destination stage id"), { target: { value: "stage-bbbb" } });
    fireEvent.click(screen.getByRole("button", { name: "Reconcile" }));
    const report = await screen.findByRole("region", { name: "Reconciliation report" });
    expect(reconcileHoldingsMigration).toHaveBeenCalledWith({ sourceStageId: "stage-aaaa", destinationStageId: "stage-bbbb", destinationRunId: null, identityBasis: "SourceIdentifiers" }, expect.anything());
    expect(within(report).getByText("Breaks detected")).toBeInTheDocument();
    expect(within(report).getByRole("table", { name: "Monetary breaks" })).toHaveTextContent("-100.25 USD");
    // A new basis drops the old report; it is read again only when the operator asks.
    fireEvent.change(screen.getByLabelText("Match instruments by"), { target: { value: "SecurityMasterAsOf" } });
    expect(screen.queryByRole("region", { name: "Reconciliation report" })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Reconcile" }));
    await screen.findByRole("region", { name: "Reconciliation report" });
    expect(reconcileHoldingsMigration).toHaveBeenLastCalledWith(expect.objectContaining({ identityBasis: "SecurityMasterAsOf" }), expect.anything());
  });

  it("opens a listed stage without its id and offers it as an opening snapshot", async () => {
    vi.mocked(listHoldingsMigrationStages).mockResolvedValue({ stages: [stageFixture()], truncated: false, unreadable: 0 });
    vi.mocked(getHoldingsMigrationStage).mockResolvedValue(stageFixture());
    renderScreen();
    fireEvent.click(await screen.findByRole("button", { name: /Open stage legacy\.csv/ }));
    expect(await screen.findByLabelText("Stage summary")).toBeInTheDocument();
    expect(getHoldingsMigrationStage).toHaveBeenCalledWith("stage-aaaa", expect.anything());
    expect(screen.getByRole("link", { name: "Check them in Account activity" })).toHaveAttribute("href", "/portfolio/account-activity?openingStageId=stage-aaaa");
  });

  it("keeps the opened stage when the one restored from the link answers late", async () => {
    const other = stageFixture({ stageId: "stage-bbbb", sourceFileName: "newer.csv", accountId: "ACC-2" });
    vi.mocked(listHoldingsMigrationStages).mockResolvedValue({ stages: [other], truncated: false, unreadable: 0 });
    let finish: (stage: ReturnType<typeof stageFixture>) => void = () => undefined;
    vi.mocked(getHoldingsMigrationStage).mockImplementation((id) => id === "stage-bbbb" ? Promise.resolve(other) : new Promise((resolve) => { finish = resolve; }));
    renderScreen("?stageId=stage-aaaa");
    fireEvent.click(await screen.findByRole("button", { name: /Open stage newer/ }));
    const summary = await screen.findByLabelText("Stage summary");
    await act(async () => finish(stageFixture()));
    expect(within(summary).getByText("ACC-2")).toBeInTheDocument();
    expect(screen.queryByText("ACC-1")).not.toBeInTheDocument();
  });
});
