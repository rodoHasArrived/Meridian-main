import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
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
  return {
    stageId: STAGE_ID, stageHash: "5ea1", profileId: api.CANONICAL_LOT_PROFILE_ID, profileRevision: 1, sourceSystem: "meridian", sourceFileName: "lots.csv", accountId: "ACCT-001",
    asOfDate: "2026-12-09", stagedBy: "ops", stagedAtUtc: "2026-12-10T10:00:00Z", status: "Ready", unmappedColumns: [], diagnostics: [],
    rows: [
      { rowNumber: 2, disposition: "Accepted", instrumentIdType: "TICKER", instrumentId: "AAPL", lotId: "0007", acquisitionDate: "2024-01-05", holdingPeriodStart: null, quantity: 10, costPerUnit: null, costTotal: 100, currency: "USD" },
      { rowNumber: 3, disposition: "Accepted", instrumentIdType: "TICKER", instrumentId: "AAPL", lotId: null, acquisitionDate: null, holdingPeriodStart: null, quantity: 1, costPerUnit: null, costTotal: null, currency: "USD" }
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
    lotsLabel: "l", holdingsLabel: "h", accountId: "ACCT-001", asOfDate: "2026-12-09", status, notes: ["Units must agree exactly."], identities: [],
    lines: [{
      instrumentKey: "TICKER:AAPL:USD", lots: 2, lotQuantity: 11, holdingQuantity: 12, quantityDifference: 1, quantityStatus: "Break",
      lotCost: null, holdingCost: null, costDifference: null, costStatus: "NotComparable", unknownDateLots: 1, note: "The open lots do not add up.", ...overrides
    }]
  };
}

const comparison: api.LotComparisonReport = {
  sourceLabel: "s", destinationLabel: "d", asOfDate: "2026-12-09", matchBasis: "AcquisitionDate", status: "Breaks", matchedLines: 0, notes: [], identities: [],
  lines: [{
    instrumentKey: "TICKER:AAPL:USD", lot: "2024-01-05 (short)", sourceLots: 1, destinationLots: 0, sourceQuantity: -10, destinationQuantity: null, quantityDifference: null,
    sourceCost: 100, destinationCost: null, costDifference: null, status: "Break", note: "Only the source lists this."
  }]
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
  it("stages a file, then ties it to a snapshot of the same account and date", async () => {
    mocked.stageLotFile.mockResolvedValue(lotStage());
    mocked.tieOutLots.mockResolvedValue(tieOut());
    renderScreen();
    fireEvent.change(await screen.findByLabelText("Profile"), { target: { value: api.CANONICAL_LOT_PROFILE_ID } });
    const file = new File(["x"], "lots.csv", { type: "text/csv" });
    fireEvent.change(screen.getByLabelText("Lot file"), { target: { files: [file] } });
    fireEvent.click(screen.getByRole("button", { name: "Stage file" }));
    expect(await screen.findByRole("table", { name: "Lots by instrument" })).toHaveTextContent("100.00 USD; 1 lot unknown");
    expect(mocked.stageLotFile).toHaveBeenCalledWith(api.CANONICAL_LOT_PROFILE_ID, file, expect.anything());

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
    mocked.compareLots.mockResolvedValueOnce(comparison).mockRejectedValueOnce(new ApiError({ path: "/c", status: 400, detail: "1 lots have no lot id. Compare by acquisition date instead." }));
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
    mocked.tieOutLots.mockReturnValueOnce(new Promise((resolve) => { finish = resolve; })).mockResolvedValueOnce(tieOut({ note: "second" }));
    renderScreen(`?stageId=${STAGE_ID}&holdingsStageId=${HOLDINGS_ID}`);
    await waitFor(() => expect(mocked.tieOutLots).toHaveBeenCalledTimes(1));
    fireEvent.change(screen.getAllByLabelText("Match instruments by")[0], { target: { value: "SecurityMasterAsOf" } });
    expect(await screen.findByText("second")).toBeInTheDocument();
    await act(async () => finish(tieOut({ note: "first" })));
    expect(screen.queryByText("first")).not.toBeInTheDocument();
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
    renderScreen(`?stageId=${STAGE_ID}`);
    fireEvent.click(await screen.findByRole("button", { name: /Open stage other\.csv/ }));
    expect(await screen.findByLabelText("Stage summary")).toBeInTheDocument();
    mocked.getLotStage.mockRejectedValue(new ApiError({ path: "/s", status: 422, detail: "The retained stage failed its content-hash check." }));
    fireEvent.click(await screen.findByRole("button", { name: /Open stage other\.csv/ }));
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
    expect(rows[1]).toMatchObject({ lotLabel: "Not stated", acquiredLabel: "Unknown", totalCostLabel: "Not stated" });
    expect(buildLotStageView(lotStage()).instruments[0].acquiredLabel).toBe("Jan 5, 2024; 1 lot unknown");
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
