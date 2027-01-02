import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { Link } from "react-router-dom";
import * as activity from "@/lib/api/account-activity.api";
import * as api from "@/lib/api/lot-exchange.api";
import { ApiError } from "@/lib/api-errors";
import { lotExchangeComparisonEndpoint, lotExchangeStageExportEndpoint, lotExchangeStageUploadEndpoint, lotExchangeTieOutEndpoint } from "@/lib/workstation-endpoints";
import { snapshot } from "@/screens/portfolio-account-activity.fixtures";
import { PortfolioTaxLotsScreen } from "@/screens/portfolio-tax-lots-screen";
import { buildComparisonView, buildLotStageView, buildTieOutView, cleanLotProfile, EMPTY_LOT_PROFILE, lotFilesToCompare, readLotUrlState, snapshotsForLots } from "@/screens/portfolio-tax-lots.view-model";
import { renderWithRouter } from "@/test/render";

vi.mock("@/lib/api/lot-exchange.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/lot-exchange.api")>()),
  listLotProfiles: vi.fn(), saveLotProfile: vi.fn(), listLotStages: vi.fn(), stageLotFile: vi.fn(), getLotStage: vi.fn(), downloadLotStage: vi.fn(), tieOutLots: vi.fn(), compareLots: vi.fn()
}));
vi.mock("@/lib/api/account-activity.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/account-activity.api")>()), listHoldingsMigrationStages: vi.fn()
}));

const mocked = vi.mocked(api);
const STAGE_ID = "a".repeat(32);
const OTHER_ID = "d".repeat(32);
const HOLDINGS_ID = "b".repeat(32);

const record = (profileId: string, sourceSystem: string): api.LotExchangeProfileRecord => ({
  profile: { ...EMPTY_LOT_PROFILE, profileId, sourceSystem }, revision: 1, profileHash: "h", savedBy: "ops", savedAtUtc: "2026-12-01T09:00:00Z"
});

function lotStage(overrides: Partial<api.LotExchangeStage> = {}): api.LotExchangeStage {
  const scope = { accountId: overrides.accountId ?? "ACCT-001", asOfDate: "2026-12-09" };
  return {
    stageId: STAGE_ID, stageHash: "5ea1", profileId: api.CANONICAL_LOT_PROFILE_ID, profileRevision: 1, sourceSystem: "meridian", sourceFileName: "lots.csv", accountId: "ACCT-001",
    asOfDate: "2026-12-09", stagedBy: "ops", stagedAtUtc: "2026-12-10T10:00:00Z", status: "Ready", unmappedColumns: [], diagnostics: [],
    rows: [
      { ...scope, rowNumber: 2, disposition: "Accepted", instrumentIdType: "TICKER", instrumentId: "AAPL", lotId: "0007", acquisitionDate: "2024-01-05", holdingPeriodStart: null, quantity: 10, costPerUnit: null, costTotal: 100, currency: "USD" },
      { ...scope, rowNumber: 3, disposition: "Accepted", instrumentIdType: "TICKER", instrumentId: "AAPL", lotId: null, acquisitionDate: null, holdingPeriodStart: null, quantity: 1, costPerUnit: null, costTotal: null, currency: "USD" }
    ],
    controlTotals: {
      lots: 2, currencies: [{ currency: "USD", lots: 2, knownLongCost: 100, knownShortCost: 0, unknownCostLots: 1 }],
      instruments: [{ instrumentKey: "TICKER:AAPL:USD", lots: 2, quantity: 11, knownLongCost: 100, knownShortCost: 0, unknownCostLots: 1, unknownDateLots: 1, earliestAcquisition: "2024-01-05", latestAcquisition: "2024-01-05" }]
    },
    ...overrides
  };
}

function tieOut(overrides: Partial<api.LotTieOutReport["lines"][number]> = {}, status: api.LotTieOutReport["status"] = "Breaks"): api.LotTieOutReport {
  return {
    lotStageId: STAGE_ID, holdingsStageId: HOLDINGS_ID, identityBasis: "SourceIdentifiers",
    lotsLabel: "l", holdingsLabel: "h", accountId: "ACCT-001", asOfDate: "2026-12-09", status, notes: ["Units must agree exactly."], identities: [],
    lines: [{
      instrumentKey: "TICKER:AAPL:USD", lots: 2, lotQuantity: 11, holdingQuantity: 12, quantityDifference: 1, quantityStatus: "Break",
      lotCost: null, holdingCost: null, costDifference: null, costStatus: "NotComparable", unknownDateLots: 1, note: "The open lots do not add up.", ...overrides
    }]
  };
}

const comparison: api.LotComparisonReport = {
  sourceStageId: STAGE_ID, destinationStageId: OTHER_ID, identityBasis: "SourceIdentifiers",
  sourceLabel: "s", destinationLabel: "d", asOfDate: "2026-12-09", matchBasis: "AcquisitionDate", status: "Breaks", matchedLines: 0, notes: [], identities: [],
  lines: [{
    instrumentKey: "TICKER:AAPL:USD", lot: "2024-01-05 (short)", sourceLots: 1, destinationLots: 0, sourceQuantity: -10, destinationQuantity: null, quantityDifference: null,
    sourceCost: 100, destinationCost: null, costDifference: null, status: "Break", note: "Only the source lists this."
  }]
};

const paired: api.LotComparisonReport = {
  ...comparison,
  lines: [...comparison.lines, { ...comparison.lines[0], lot: "2024-02-15", sourceQuantity: 21, destinationLots: 1, destinationQuantity: 20,
    destinationCost: 95, note: "Different units." }]
};

const renderScreen = (search = "") => renderWithRouter(<PortfolioTaxLotsScreen />, { initialEntries: [`/portfolio/tax-lots${search}`] });

beforeEach(() => {
  vi.resetAllMocks();
  mocked.listLotProfiles.mockResolvedValue({ profiles: [record(api.CANONICAL_LOT_PROFILE_ID, "meridian")], unreadable: 0 });
  mocked.listLotStages.mockResolvedValue({ stages: [lotStage(), lotStage({ stageId: OTHER_ID, sourceFileName: "other.csv", accountId: "77-1" })], truncated: false, unreadable: 0 });
  mocked.getLotStage.mockResolvedValue(lotStage());
  vi.mocked(activity.listHoldingsMigrationStages).mockResolvedValue({
    stages: [snapshot({ stageId: HOLDINGS_ID, asOfDate: "2026-12-09", sourceFileName: "holdings.csv" }), snapshot({ stageId: "e".repeat(32), asOfDate: "2026-11-30" })], truncated: false, unreadable: 0
  });
});

describe("PortfolioTaxLotsScreen", () => {
  it("reports a refused upload beside the input and keeps the file until the operator retries", async () => {
    mocked.stageLotFile.mockRejectedValueOnce(new ApiError({ path: "/s", status: 422, detail: "The retained file is for another account." }))
      .mockResolvedValueOnce(lotStage());
    renderScreen();
    fireEvent.change(await screen.findByLabelText("Profile"), { target: { value: api.CANONICAL_LOT_PROFILE_ID } });
    await screen.findByLabelText("Selected profile");
    const file = new File(["x"], "lots.csv", { type: "text/csv" });
    fireEvent.change(screen.getByLabelText("Lot file"), { target: { files: [file] } });
    const upload = screen.getByRole("button", { name: "Stage file" });
    expect(upload).toBeEnabled();
    await act(async () => { fireEvent.click(upload); });
    const error = screen.getByRole("alert");
    expect(error).toHaveTextContent("The retained file is for another account.");
    expect(error.compareDocumentPosition(upload) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Go to file review" })).not.toBeInTheDocument();
    expect(mocked.stageLotFile).toHaveBeenCalledTimes(1);
    expect(upload).toBeEnabled();
    await act(async () => { fireEvent.click(upload); });
    expect(screen.getByText(/Selected for review.*lots\.csv.*ACCT-001/)).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(mocked.stageLotFile).toHaveBeenLastCalledWith(api.CANONICAL_LOT_PROFILE_ID, file, expect.anything());
    expect(mocked.stageLotFile).toHaveBeenCalledTimes(2);
  });

  it("lets a linked-file visitor skip to the current review without staging or requesting the file again", async () => {
    renderScreen(`?stageId=${STAGE_ID}`);
    const jump = await screen.findByRole("button", { name: "Go to file review" });
    const heading = screen.getByRole("heading", { name: /3\. Review lots\.csv/ });
    expect(jump).toHaveAttribute("aria-controls", heading.id);
    fireEvent.click(jump);
    expect(heading).toHaveFocus();
    expect(mocked.getLotStage).toHaveBeenCalledTimes(1);
    expect(mocked.stageLotFile).not.toHaveBeenCalled();
  });

  it("stages a file, then ties it to a snapshot of the same account and date", async () => {
    mocked.stageLotFile.mockResolvedValue(lotStage());
    mocked.tieOutLots.mockResolvedValue(tieOut());
    renderScreen();
    fireEvent.change(await screen.findByLabelText("Profile"), { target: { value: api.CANONICAL_LOT_PROFILE_ID } });
    await screen.findByLabelText("Selected profile");
    const file = new File(["x"], "lots.csv", { type: "text/csv" });
    fireEvent.change(screen.getByLabelText("Lot file"), { target: { files: [file] } });
    const upload = screen.getByRole("button", { name: "Stage file" });
    expect(upload).toBeEnabled();
    await act(async () => { fireEvent.click(upload); });
    expect(await screen.findByRole("table", { name: "Lots by instrument" })).toHaveTextContent("100.00 USD; 1 lot unknown");
    expect(mocked.stageLotFile).toHaveBeenCalledWith(api.CANONICAL_LOT_PROFILE_ID, file, expect.anything());
    expect(mocked.stageLotFile).toHaveBeenCalledTimes(1);

    expect(mocked.getLotStage).not.toHaveBeenCalled();
    const picker = await screen.findByLabelText("Holdings snapshot");
    await within(picker).findByRole("option", { name: /holdings\.csv/ });
    expect(within(picker).getAllByRole("option").filter((option) => (option as HTMLOptionElement).value)).toHaveLength(1);
    fireEvent.change(picker, { target: { value: HOLDINGS_ID } });
    const result = await screen.findByRole("region", { name: "Tie-out result" });
    expect(within(result).getByText("1 instrument where the lots and the position disagree.")).toBeInTheDocument();
    expect(within(result).getByRole("table", { name: "Lots against holdings" })).toHaveTextContent("Not compared");
    expect(mocked.tieOutLots).toHaveBeenCalledWith({ lotStageId: STAGE_ID, holdingsStageId: HOLDINGS_ID, identityBasis: "SourceIdentifiers" }, expect.anything());
  });

  it("compares two files only once the pairing is stated, and drops the result when it changes", async () => {
    mocked.compareLots.mockResolvedValueOnce(paired).mockRejectedValueOnce(new ApiError({ path: "/c", status: 400, detail: "1 lots have no lot id. Compare by acquisition date instead." }));
    renderScreen(`?stageId=${STAGE_ID}&compareStageId=${OTHER_ID}`);
    const pairing = await screen.findByLabelText("Pair lots by");
    expect(mocked.compareLots).not.toHaveBeenCalled();
    fireEvent.change(pairing, { target: { value: "AcquisitionDate" } });
    expect(await screen.findByRole("table", { name: "Lot by lot" })).toHaveTextContent("Jan 5, 2024 (short)");
    fireEvent.change(pairing, { target: { value: "LotId" } });
    expect(await screen.findByText(/Compare by acquisition date instead/)).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Comparison result" })).not.toBeInTheDocument();
  });

  it("never shows a late tie-out against the snapshot chosen before it", async () => {
    let finish: (report: api.LotTieOutReport) => void = () => undefined;
    mocked.tieOutLots.mockReturnValueOnce(new Promise((resolve) => { finish = resolve; }))
      .mockResolvedValueOnce({ ...tieOut({ note: "second" }), identityBasis: "SecurityMasterAsOf" });
    renderScreen(`?stageId=${STAGE_ID}&holdingsStageId=${HOLDINGS_ID}`);
    await waitFor(() => expect(mocked.tieOutLots).toHaveBeenCalledTimes(1));
    fireEvent.change(screen.getAllByLabelText("Match instruments by")[0], { target: { value: "SecurityMasterAsOf" } });
    expect(await screen.findByText("second")).toBeInTheDocument();
    await act(async () => finish(tieOut({ note: "first" })));
    expect(screen.queryByText("first")).not.toBeInTheDocument();
  });

  it.each([
    { lotStageId: OTHER_ID }, { holdingsStageId: OTHER_ID }, { accountId: "77-1" }, { asOfDate: "2026-11-30" },
    { identityBasis: "SecurityMasterAsOf" }, { lines: [], status: "Reconciled" }, { lines: tieOut({ lots: 1 }).lines },
    { status: "Reconciled" }
  ] satisfies Partial<api.LotTieOutReport>[])("withholds an incomplete or unrequested tie-out (case %#)", async change => {
    mocked.tieOutLots.mockResolvedValueOnce({ ...tieOut(), ...change }).mockResolvedValueOnce(tieOut());
    renderScreen(`?stageId=${STAGE_ID}&holdingsStageId=${HOLDINGS_ID}`);
    expect(await screen.findByText(/could not verify the tie-out/)).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Tie-out result" })).not.toBeInTheDocument();
    expect(screen.getByLabelText("Stage summary")).toHaveTextContent("ACCT-001");
    await act(async () => { fireEvent.click(screen.getByRole("button", { name: "Try again" })); });
    expect(screen.getByRole("region", { name: "Tie-out result" })).toHaveTextContent("Not compared");
    expect(mocked.tieOutLots).toHaveBeenCalledTimes(2);
    expect(mocked.stageLotFile).not.toHaveBeenCalled();
  });

  it.each([
    { sourceStageId: OTHER_ID, destinationStageId: STAGE_ID }, { matchBasis: "LotId" },
    { lines: [], status: "Reconciled" }, { lines: comparison.lines }, { asOfDate: "2025-10-13" },
    { identityBasis: "SecurityMasterAsOfOrCurrent" }, { status: "Reconciled" }, { matchedLines: 2 }
  ] satisfies Partial<api.LotComparisonReport>[])("refuses partial, reversed and stale file comparisons (case %#)", async change => {
    mocked.compareLots.mockResolvedValueOnce({ ...paired, ...change }).mockResolvedValueOnce(paired);
    renderScreen(`?stageId=${STAGE_ID}&compareStageId=${OTHER_ID}&matchBasis=AcquisitionDate`);
    expect(await screen.findByText(/could not verify the comparison/)).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Comparison result" })).not.toBeInTheDocument();
    expect(screen.getByLabelText("Other lot file")).toHaveValue(OTHER_ID);
    await act(async () => { fireEvent.click(screen.getByRole("button", { name: "Try again" })); });
    expect(screen.getByRole("region", { name: "Comparison result" })).toHaveTextContent("Different units.");
    expect(mocked.compareLots).toHaveBeenCalledTimes(2);
    expect(mocked.stageLotFile).not.toHaveBeenCalled();
  });

  it("uses the pinned stage for the summary, comparison, tie-out and download after opening another file", async () => {
    mocked.getLotStage.mockImplementation(async stageId => lotStage({ stageId, accountId: stageId === STAGE_ID ? "ACCT-001" : "77-1" }));
    mocked.tieOutLots.mockResolvedValue(tieOut());
    mocked.compareLots.mockResolvedValue(paired);
    mocked.downloadLotStage.mockResolvedValue(new Blob(["fixture"]));
    const pin = `?stageId=${STAGE_ID}&holdingsStageId=${HOLDINGS_ID}&compareStageId=${OTHER_ID}&matchBasis=AcquisitionDate`;
    renderWithRouter(<><Link to={pin}>Pinned file</Link><Link to="?">Clear link</Link><PortfolioTaxLotsScreen /></>,
      { initialEntries: [`/portfolio/tax-lots${pin}`] });
    expect(await screen.findByRole("region", { name: "Comparison result" })).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: /Open stage other\.csv/ }));
    await waitFor(() => expect(screen.getByLabelText("Stage summary")).toHaveTextContent("77-1"));
    expect(screen.queryByRole("region", { name: "Comparison result" })).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Tie-out result" })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("link", { name: "Pinned file" }));
    await waitFor(() => expect(screen.getByLabelText("Stage summary")).toHaveTextContent("ACCT-001"));
    expect(await screen.findByRole("region", { name: "Comparison result" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Tie-out result" })).toBeInTheDocument();
    expect(mocked.compareLots.mock.calls.map(([query]) => query.sourceStageId)).toEqual([STAGE_ID, STAGE_ID]);
    expect(mocked.tieOutLots.mock.calls.map(([query]) => query.lotStageId)).toEqual([STAGE_ID, STAGE_ID]);
    expect(mocked.getLotStage.mock.calls.map(([id]) => id)).toEqual([STAGE_ID, OTHER_ID, STAGE_ID]);
    fireEvent.click(screen.getByRole("button", { name: "Download lots CSV" }));
    expect(mocked.downloadLotStage).toHaveBeenCalledWith(STAGE_ID, "csv", expect.objectContaining({ signal: expect.any(AbortSignal) }));
    fireEvent.click(screen.getByRole("link", { name: "Clear link" }));
    await waitFor(() => expect(screen.queryByLabelText("Stage summary")).not.toBeInTheDocument());
    expect(screen.queryByRole("button", { name: "Download lots CSV" })).not.toBeInTheDocument();
    expect(mocked.stageLotFile).not.toHaveBeenCalled();
  });

  it("aborts an obsolete stage read and ignores its completion after a second navigation", async () => {
    let finish!: (stage: api.LotExchangeStage) => void;
    mocked.getLotStage.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }))
      .mockResolvedValueOnce(lotStage({ stageId: OTHER_ID, accountId: "77-1" }));
    renderWithRouter(<><Link to={`?stageId=${OTHER_ID}`}>Another file</Link><PortfolioTaxLotsScreen /></>,
      { initialEntries: [`/portfolio/tax-lots?stageId=${STAGE_ID}`] });
    const first = mocked.getLotStage.mock.calls[0][1]?.signal;
    fireEvent.click(screen.getByRole("link", { name: "Another file" }));
    expect(await screen.findByLabelText("Stage summary")).toHaveTextContent("77-1");
    expect(first?.aborted).toBe(true);
    await act(async () => finish(lotStage()));
    expect(screen.getByLabelText("Stage summary")).toHaveTextContent("77-1");
  });

  it("preserves a failed pin for retry without displaying or downloading the last file", async () => {
    mocked.getLotStage.mockResolvedValueOnce(lotStage())
      .mockRejectedValueOnce(new ApiError({ path: "/s", status: 503 }))
      .mockResolvedValueOnce(lotStage({ stageId: OTHER_ID, accountId: "77-1" }));
    renderWithRouter(<><Link to={`?stageId=${OTHER_ID}`}>Another file</Link><PortfolioTaxLotsScreen /></>,
      { initialEntries: [`/portfolio/tax-lots?stageId=${STAGE_ID}`] });
    expect(await screen.findByLabelText("Stage summary")).toHaveTextContent("ACCT-001");
    fireEvent.click(screen.getByRole("link", { name: "Another file" }));
    expect(await screen.findByText("Could not open the staged file")).toBeInTheDocument();
    expect(screen.queryByLabelText("Stage summary")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Download lots XLSX" })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Retry opening file" }));
    expect(await screen.findByLabelText("Stage summary")).toHaveTextContent("77-1");
    expect(mocked.getLotStage.mock.calls.map(([id]) => id)).toEqual([STAGE_ID, OTHER_ID, OTHER_ID]);
    expect(mocked.stageLotFile).not.toHaveBeenCalled();
  });

  it("discards a pending download when the active file changes", async () => {
    const click = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
    const blob = vi.spyOn(URL, "createObjectURL").mockReturnValue("blob:test");
    let finish!: (file: Blob) => void;
    mocked.downloadLotStage.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    try {
      renderWithRouter(<><Link to="?">Clear file</Link><PortfolioTaxLotsScreen /></>,
        { initialEntries: [`/portfolio/tax-lots?stageId=${STAGE_ID}`] });
      fireEvent.click(await screen.findByRole("button", { name: "Download lots XLSX" }));
      const signal = mocked.downloadLotStage.mock.calls[0][2]?.signal;
      expect(screen.getByRole("button", { name: "Download lots CSV" })).toBeDisabled();
      fireEvent.click(screen.getByRole("link", { name: "Clear file" }));
      await waitFor(() => expect(screen.queryByLabelText("Stage summary")).not.toBeInTheDocument());
      await act(async () => finish(new Blob(["stale"])));
      expect(signal?.aborted).toBe(true);
      expect(blob).not.toHaveBeenCalled();
      expect(click).not.toHaveBeenCalled();
    } finally {
      click.mockRestore();
      blob.mockRestore();
    }
  });

  it("keeps a failed export in context and retries against the displayed account", async () => {
    mocked.downloadLotStage.mockRejectedValueOnce(new ApiError({ path: "/s", status: 503 }))
      .mockRejectedValueOnce(new ApiError({ path: "/s", status: 403 }));
    renderScreen(`?stageId=${STAGE_ID}`);
    const action = await screen.findByRole("button", { name: "Download lots CSV" });
    fireEvent.click(action);
    expect(await screen.findByText("Could not download the export")).toBeInTheDocument();
    expect(screen.getByLabelText("Stage summary")).toHaveTextContent("ACCT-001");
    expect(action).toBeEnabled();
    fireEvent.click(action);
    expect(await screen.findByText(/You cannot download the export/)).toBeInTheDocument();
    expect(mocked.downloadLotStage.mock.calls.map(([id]) => id)).toEqual([STAGE_ID, STAGE_ID]);
    expect(mocked.getLotStage).toHaveBeenCalledTimes(1);
  });

  it("does not let a late staging result navigate away from a pinned file or submit again", async () => {
    let finish!: (stage: api.LotExchangeStage) => void;
    mocked.stageLotFile.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    renderWithRouter(<><Link to={`?stageId=${STAGE_ID}`}>Pinned file</Link><PortfolioTaxLotsScreen /></>,
      { initialEntries: [`/portfolio/tax-lots?profileId=${api.CANONICAL_LOT_PROFILE_ID}`] });
    fireEvent.change(await screen.findByLabelText("Lot file"), { target: { files: [new File(["x"], "lots.csv")] } });
    await waitFor(() => expect(screen.getByRole("button", { name: "Stage file" })).toBeEnabled());
    fireEvent.click(screen.getByRole("button", { name: "Stage file" }));
    fireEvent.click(screen.getByRole("link", { name: "Pinned file" }));
    expect(await screen.findByLabelText("Stage summary")).toHaveTextContent("ACCT-001");
    await act(async () => finish(lotStage({ stageId: OTHER_ID, accountId: "77-1" })));
    expect(mocked.stageLotFile.mock.calls[0][2]?.signal?.aborted).toBe(true);
    expect(screen.getByLabelText("Stage summary")).toHaveTextContent("ACCT-001");
    expect(mocked.stageLotFile).toHaveBeenCalledTimes(1);
    expect(mocked.getLotStage).toHaveBeenCalledTimes(1);
  });

  it.each([`stageId=${STAGE_ID}&stageId=${OTHER_ID}`, "stageId=bad", "stageId=", `stageId=${STAGE_ID}&compareStageId=x`])(
    "refuses ambiguous or invalid retained file links without selecting a default: %s", async search => {
      renderScreen("?" + search);
      expect(await screen.findByText("Check the retained file link")).toBeInTheDocument();
      expect(mocked.getLotStage).not.toHaveBeenCalled();
      expect(mocked.downloadLotStage).not.toHaveBeenCalled();
      expect(screen.queryByLabelText("Stage summary")).not.toBeInTheDocument();
    });

  it.each([
    lotStage({ stageId: OTHER_ID }), lotStage({ stageHash: "" }),
    lotStage({ rows: [] }), lotStage({ accountId: null }),
    lotStage({ rows: [lotStage().rows[0], null as unknown as api.StagedLot] }),
    lotStage({ controlTotals: { ...lotStage().controlTotals, lots: 1 } }),
    lotStage({ controlTotals: { ...lotStage().controlTotals, instruments: [] } }),
    lotStage({ controlTotals: { ...lotStage().controlTotals, currencies: [] } }),
    lotStage({ rows: lotStage().rows.map(row => ({ ...row, accountId: "OTHER" })) }),
    lotStage({ rows: lotStage().rows.map(row => ({ ...row, asOfDate: "2026-11-30" })) }),
    lotStage({ rows: lotStage().rows.map(row => ({ ...row, disposition: "Rejected" })) }),
    lotStage({ diagnostics: [{ rowNumber: 3, field: "quantity", code: "ZeroQuantity", severity: "Blocking", message: "No units." }] })
  ])(
    "refuses an incomplete or different retained file (case %#)", async response => {
      mocked.getLotStage.mockResolvedValueOnce(response);
      mocked.tieOutLots.mockResolvedValue(tieOut());
      renderScreen(`?stageId=${STAGE_ID}&holdingsStageId=${HOLDINGS_ID}`);
      expect(await screen.findByText(/did not return the complete selected file/)).toBeInTheDocument();
      expect(screen.queryByLabelText("Stage summary")).not.toBeInTheDocument();
      expect(screen.queryByRole("button", { name: "Download lots CSV" })).not.toBeInTheDocument();
      expect(mocked.tieOutLots).not.toHaveBeenCalled();
    });

  it.each([{ profileId: "another-broker" }, { profileRevision: 2 }])("preserves the upload for retry when the profile changed (%j)", async changed => {
    mocked.stageLotFile.mockResolvedValueOnce(lotStage(changed)).mockResolvedValueOnce(lotStage());
    mocked.getLotStage.mockResolvedValue(lotStage({ stageId: OTHER_ID, accountId: "OTHER" }));
    renderScreen(`?profileId=${api.CANONICAL_LOT_PROFILE_ID}&stageId=${OTHER_ID}`);
    expect(await screen.findByLabelText("Stage summary")).toHaveTextContent("OTHER");
    const file = new File(["x"], "lots.csv", { type: "text/csv" });
    fireEvent.change(screen.getByLabelText("Lot file"), { target: { files: [file] } });
    const upload = screen.getByRole("button", { name: "Stage file" });
    await act(async () => { fireEvent.click(upload); });
    expect(screen.getByText(/different mapping profile or revision/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Retry opening file" })).not.toBeInTheDocument();
    await act(async () => { fireEvent.click(screen.getByRole("button", { name: "Reload profiles" })); });
    expect(mocked.listLotProfiles).toHaveBeenCalledTimes(2);
    expect(screen.queryByLabelText("Stage summary")).not.toBeInTheDocument();
    expect(upload).toBeEnabled();
    expect(mocked.stageLotFile).toHaveBeenCalledTimes(1);
    await act(async () => { fireEvent.click(upload); });
    expect(mocked.stageLotFile).toHaveBeenCalledTimes(2);
    expect(screen.getByLabelText("Stage summary")).toHaveTextContent("ACCT-001");
    expect(mocked.stageLotFile).toHaveBeenLastCalledWith(api.CANONICAL_LOT_PROFILE_ID, file, expect.anything());
  });

  it("flags a preview when the browser cannot read the original decimal tokens", async () => {
    renderScreen(`?stageId=${STAGE_ID}`);
    expect(await screen.findByText(/may round quantities and costs/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Download lots CSV" })).toBeEnabled();
  });

  it("clears the summary and actions when a pinned file is outside the current permission scope", async () => {
    mocked.getLotStage.mockResolvedValueOnce(lotStage())
      .mockRejectedValueOnce(new ApiError({ path: "/s", status: 403 }));
    renderWithRouter(<><Link to={`?stageId=${OTHER_ID}`}>Restricted file</Link><PortfolioTaxLotsScreen /></>,
      { initialEntries: [`/portfolio/tax-lots?stageId=${STAGE_ID}`] });
    expect(await screen.findByLabelText("Stage summary")).toHaveTextContent("ACCT-001");
    fireEvent.click(screen.getByRole("link", { name: "Restricted file" }));
    expect(await screen.findByText(/You cannot open the staged file.*Manage fund structure/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Download lots CSV" })).not.toBeInTheDocument();
    expect(screen.queryByLabelText("Stage summary")).not.toBeInTheDocument();
    expect(mocked.downloadLotStage).not.toHaveBeenCalled();
  });

  it("keeps the active file when a mapping-profile save completes after navigation", async () => {
    let finish!: (profile: api.LotExchangeProfileRecord) => void;
    mocked.saveLotProfile.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    mocked.getLotStage.mockImplementation(async id => lotStage({ stageId: id, accountId: id === OTHER_ID ? "77-1" : "ACCT-001" }));
    renderWithRouter(<><Link to={`?stageId=${OTHER_ID}`}>Pinned file</Link><PortfolioTaxLotsScreen /></>,
      { initialEntries: [`/portfolio/tax-lots?stageId=${STAGE_ID}`] });
    fireEvent.click(await screen.findByRole("button", { name: "New profile" }));
    fireEvent.change(screen.getByLabelText("Profile id"), { target: { value: "new-profile" } });
    fireEvent.click(screen.getByRole("button", { name: "Save profile" }));
    fireEvent.click(screen.getByRole("link", { name: "Pinned file" }));
    await waitFor(() => expect(screen.getByLabelText("Stage summary")).toHaveTextContent("77-1"));
    await act(async () => finish(record("new-profile", "custodian")));
    await waitFor(() => expect(screen.getByLabelText("Profile")).toHaveValue("new-profile"));
    expect(screen.getByLabelText("Stage summary")).toHaveTextContent("77-1");
    expect(mocked.getLotStage.mock.calls.map(([id]) => id)).toEqual([STAGE_ID, OTHER_ID]);
  });

  it("offers no comparison for a blocked file and says what to do", async () => {
    mocked.getLotStage.mockResolvedValue(lotStage({ status: "Blocked", diagnostics: [{ rowNumber: 3, field: "quantity", code: "ZeroQuantity", severity: "Blocking", message: "An open lot holds units." }] }));
    renderScreen(`?stageId=${STAGE_ID}`);
    expect(await screen.findByText("This file cannot be compared yet")).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Stage diagnostics" })).toHaveTextContent("An open lot holds units.");
    expect(screen.queryByLabelText("Holdings snapshot")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Download lots CSV" })).toBeDisabled();
  });

  it("does not leave the previous file on screen when the next one cannot be opened", async () => {
    mocked.getLotStage.mockResolvedValueOnce(lotStage())
      .mockResolvedValueOnce(lotStage({ stageId: OTHER_ID, sourceFileName: "other.csv", accountId: "77-1" }))
      .mockRejectedValueOnce(new ApiError({ path: "/s", status: 422, detail: "The retained stage failed its content-hash check." }));
    renderScreen(`?stageId=${STAGE_ID}`);
    expect(await screen.findByLabelText("Stage summary")).toHaveTextContent("ACCT-001");
    fireEvent.click(await screen.findByRole("button", { name: /Open stage other\.csv/ }));
    await waitFor(() => expect(screen.getByLabelText("Stage summary")).toHaveTextContent("77-1"));
    fireEvent.click(await screen.findByRole("button", { name: /Open stage lots\.csv/ }));
    expect(await screen.findByText(/failed its content-hash check/)).toBeInTheDocument();
    expect(screen.queryByLabelText("Stage summary")).not.toBeInTheDocument();
  });

  it("saves a profile, keeps the entries when refused, and names a missing permission", async () => {
    mocked.saveLotProfile.mockRejectedValueOnce(new ApiError({ path: "/p", status: 400, detail: "Map cost_per_unit, cost_total or both." })).mockResolvedValueOnce(record("custodian-lots", "custodian"));
    renderScreen();
    fireEvent.click(await screen.findByRole("button", { name: "New profile" }));
    fireEvent.change(screen.getByLabelText("Profile id"), { target: { value: "custodian-lots" } });
    fireEvent.change(screen.getByLabelText("Open quantity (required)"), { target: { value: "Units" } });
    fireEvent.change(screen.getByLabelText("Currency: same value for the whole file"), { target: { value: "USD" } });
    fireEvent.click(screen.getByRole("button", { name: "Save profile" }));
    expect(await screen.findByText(/Map cost_per_unit/)).toBeInTheDocument();
    expect(mocked.saveLotProfile.mock.calls[0][0]).toMatchObject({ profileId: "custodian-lots", columns: { quantity: "Units" }, constants: { currency: "USD" } });
    expect(screen.getByLabelText("Open quantity (required)")).toHaveValue("Units");
    fireEvent.click(screen.getByRole("button", { name: "Save profile" }));
    await waitFor(() => expect(screen.getByLabelText("Profile")).toHaveValue("custodian-lots"));
  });

  it("explains a missing permission", async () => {
    mocked.listLotProfiles.mockRejectedValue(new ApiError({ path: "/p", status: 403 }));
    renderScreen();
    expect(await screen.findByText(/You cannot load the mapping profiles.*Manage fund structure/)).toBeInTheDocument();
  });
});

describe("tax-lot presentation", () => {
  it("keeps what the source did not state visible", () => {
    const rows = buildLotStageView(lotStage()).rows;
    expect(rows[0]).toMatchObject({ lotLabel: "0007", holdingLabel: "At acquisition", unitCostLabel: "Not stated", totalCostLabel: "100.00 USD" });
    expect(rows[1]).toMatchObject({ lotLabel: "Not stated", acquiredLabel: "Unknown", holdingLabel: "Unknown", totalCostLabel: "Not stated" });
    expect(buildLotStageView(lotStage()).instruments[0].acquiredLabel).toBe("Jan 5, 2024; 1 lot unknown");
  });

  it("renders all stated digits for totals, lot rows and differences, including zero short cost", () => {
    const file = lotStage();
    const quantity = "12345678.1234567890";
    const cost = "81720.9999999999999999";
    const difference = "0.0000000000000000000000000001";
    const view = buildLotStageView({ ...file, rows: [{ ...file.rows[0], quantity, costTotal: cost }],
      controlTotals: { ...file.controlTotals, instruments: [{ ...file.controlTotals.instruments[0], quantity,
        knownLongCost: cost, knownShortCost: "0.00000", unknownCostLots: 0 }] } });
    expect(view.rows[0].quantityLabel).toBe("12,345,678.1234567890");
    expect(view.rows[0].totalCostLabel).toBe("81,720.9999999999999999 USD");
    expect(view.instruments[0].costLabel).toBe("81,720.9999999999999999 USD");
    expect(buildTieOutView(tieOut({ costDifference: difference })).lines[0].costDifferenceLabel).toBe("+" + difference + " USD");
    expect(buildTieOutView(tieOut({ quantityDifference: "-" + difference })).lines[0].quantityDifferenceLabel).toBe("-" + difference);
    expect(buildComparisonView({ ...comparison, lines: [{ ...comparison.lines[0], sourceCost: cost }] }).lines[0].sourceCostLabel)
      .toBe("81,720.9999999999999999 USD");
  });

  it("shows a rounding difference even when the cost matched, and one-sided lots as none", () => {
    const view = buildTieOutView(tieOut({ holdingQuantity: 11, quantityDifference: 0, quantityStatus: "Matched", lotCost: 350, holdingCost: 350.1, costDifference: 0.1, costStatus: "Matched" }, "Reconciled"));
    expect(view.lines[0]).toMatchObject({ costDifferenceLabel: "+0.10 USD", costStatus: { label: "Matched" } });
    expect(buildTieOutView(tieOut({ quantityStatus: "Matched" }, "NotComparable")).summary).toBe("Units agree, but some costs cannot be compared.");
    expect(buildTieOutView(tieOut({ quantityStatus: "NotComparable" }, "NotComparable")).summary).toBe("Some instruments cannot be compared.");
    expect(buildTieOutView(tieOut({ quantityDifference: 1e-18 })).lines[0].quantityDifferenceLabel).toBe("+0.000000000000000001");
    expect(buildComparisonView(comparison).summary).toBe("1 of 1 line could not be shown to match.");
    expect(buildComparisonView(comparison).lines[0]).toMatchObject({ countLabel: "1 / 0", destinationQuantityLabel: "None", destinationCostLabel: "None" });
  });

  it("offers only files the server would accept", () => {
    const stage = lotStage();
    expect(snapshotsForLots([snapshot({ asOfDate: "2026-12-09" }), snapshot({ asOfDate: "2026-12-09", accountId: "OTHER" }), snapshot({ asOfDate: "2026-12-09", status: "Blocked" }), snapshot()], stage)).toHaveLength(1);
    expect(lotFilesToCompare([stage, lotStage({ stageId: OTHER_ID, accountId: "77-1" }), lotStage({ stageId: "x", asOfDate: "2026-12-08" })], stage).map((s) => s.stageId)).toEqual([OTHER_ID]);
  });

  it("builds the server's routes and ignores link values it does not know", () => {
    expect(lotExchangeStageUploadEndpoint("p", "a b.csv")).toBe("/api/portfolio/lot-exchange/stages?profileId=p&fileName=a+b.csv");
    expect(lotExchangeStageExportEndpoint("s", "rejections")).toBe("/api/portfolio/lot-exchange/stages/s/rejections.csv");
    expect(lotExchangeTieOutEndpoint({ lotStageId: "l", holdingsStageId: "h", identityBasis: "SecurityMasterAsOf" })).toBe("/api/portfolio/lot-exchange/tie-outs?lotStageId=l&holdingsStageId=h&identityBasis=SecurityMasterAsOf");
    expect(lotExchangeComparisonEndpoint({ sourceStageId: "l", destinationStageId: "h", matchBasis: "LotId", identityBasis: "SourceIdentifiers" }))
      .toBe("/api/portfolio/lot-exchange/comparisons?sourceStageId=l&destinationStageId=h&matchBasis=LotId&identityBasis=SourceIdentifiers");
    expect(readLotUrlState(new URLSearchParams("matchBasis=Guess&identityBasis=Guess&stageId=s"))).toMatchObject({ matchBasis: null, identityBasis: null, stageId: "s" });
    expect(cleanLotProfile({ ...EMPTY_LOT_PROFILE, profileId: " p ", columns: { quantity: " U ", lot_id: " " } })).toMatchObject({ profileId: "p", columns: { quantity: "U" } });
  });
});
