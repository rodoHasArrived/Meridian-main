import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Route, Routes, useLocation } from "react-router-dom";
import { axe } from "jest-axe";
import { InstrumentDossierScreen } from "./instrument-dossier-screen";
import { renderWithRouter, waitForAsyncEffects } from "@/test/render";
import { getSecurityDetail, getSecurityIdentity } from "@/lib/api";
import { getSourceAgreement } from "@/lib/api/source-agreement.api";
import type { SecurityIdentityDrillIn, SecurityMasterEntry } from "@/types";
import type { SourceAgreementResponse } from "@/types/source-agreement.types";

vi.mock("@/lib/api", async () => ({ ...await vi.importActual("@/lib/api"), getSecurityDetail: vi.fn(), getSecurityIdentity: vi.fn() }));
vi.mock("@/lib/api/source-agreement.api", () => ({ getSourceAgreement: vi.fn() }));
vi.mock("@/lib/ledger-reports-api", () => ({ getLedgerBooks: vi.fn().mockResolvedValue([]), getLedgerPeriods: vi.fn().mockResolvedValue([]), getLedgerPeriodJournalEntries: vi.fn().mockResolvedValue([]) }));
vi.mock("@/screens/asset-detail-screen", () => ({ AssetDetailPanel: () => <div>Reference</div> }));

const id = "a0000000-0000-0000-0000-000000000001";
const security = { securityId: id, displayName: "Apple", status: "Active", classification: { assetClass: "Equity", primaryIdentifierKind: "Isin", primaryIdentifierValue: "US0378331005" }, economicDefinition: { currency: "USD" } } as SecurityMasterEntry;
const identity = {
  securityId: id, displayName: "Apple", assetClass: "Equity", status: "Active", version: 3, effectiveFrom: "2020-01-01", effectiveTo: null, aliases: [],
  identifiers: [
    { kind: "Isin", value: "US0378331005", isPrimary: true, validFrom: "2020-01-01", validTo: null, provider: null },
    { kind: "Ticker", value: "aapl", isPrimary: false, validFrom: "2020-01-01", validTo: null, provider: null },
    { kind: "Ticker", value: "APL-OLD", isPrimary: false, validFrom: "2001-01-01", validTo: "2019-12-31", provider: null }
  ]
} as SecurityIdentityDrillIn;

const method = { comparisonWindowSeconds: 5, gapThresholdSeconds: 60, retentionDays: 7, priceTolerancePercent: 0.5, quoteTolerancePercent: 0.5, volumeTolerancePercent: 10, volumeMode: "Alert", assetClass: "Equity", retention: "Held in memory by this host for up to 7 days and cleared when the host restarts." };
function agreement(patch: Partial<SourceAgreementResponse> = {}): SourceAgreementResponse {
  return {
    symbol: "AAPL", utcDate: "2026-12-04", eventType: "Trade", status: "disagreement-recorded",
    statusExplanation: "1 difference(s) above tolerance were recorded between providers for trade observations for AAPL on 2026-12-04 (UTC).",
    comparisonsPerformed: 5400, alertingDisagreementCount: 1, informationalDifferenceCount: 0, disagreementsReturned: 1,
    providers: [
      { provider: "Alpaca", observationCount: 1200, firstObservedAt: "2026-12-04T14:30:00Z", lastObservedAt: "2026-12-04T21:00:00Z", observedSpanSeconds: 23400, intervalsOverGapThreshold: 2 },
      { provider: "Polygon", observationCount: 1180, firstObservedAt: "2026-12-04T14:30:01Z", lastObservedAt: "2026-12-04T20:59:59Z", observedSpanSeconds: 23398, intervalsOverGapThreshold: 0 }
    ],
    disagreements: [{ observedAt: "2026-12-04T15:01:02Z", field: "Price", provider1: "Alpaca", value1: "190.0000", provider2: "Polygon", value2: "200.0000", absoluteDifference: 10, relativeDifferencePercent: 5, tolerancePercent: 0.5, assetClass: "Equity", severity: "Critical", informational: false }],
    method, comparedAt: "2026-12-04T21:05:00Z", ...patch
  };
}

function Location() { return <output aria-label="Current location">{useLocation().search}</output>; }
function renderDossier(query: string) {
  return renderWithRouter(<><Routes><Route path="/records/instrument/:id" element={<InstrumentDossierScreen />} /></Routes><Location /></>, { initialEntries: [`/records/instrument/${id}${query}`] });
}

describe("Instrument dossier source agreement", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getSecurityDetail).mockResolvedValue(security);
    vi.mocked(getSecurityIdentity).mockResolvedValue(identity);
    vi.mocked(getSourceAgreement).mockResolvedValue(agreement());
  });

  it("queries the Security Master ticker in force, restores the date from the link and shows the recorded difference against its tolerance", async () => {
    const { container } = renderDossier("?tab=sources&sourceDate=2026-12-04");
    expect(await screen.findByText("Disagreement recorded")).toBeInTheDocument();
    expect(getSourceAgreement).toHaveBeenCalledWith("AAPL", "2026-12-04", "Trade", expect.anything());
    const differences = screen.getByRole("table", { name: "Differences recorded between providers" });
    const row = within(differences).getByRole("row", { name: /15:01:02 UTC/ });
    expect(row).toHaveTextContent("Alpaca 190.0000");
    expect(row).toHaveTextContent("Polygon 200.0000");
    expect(row).toHaveTextContent("5%");
    expect(row).toHaveTextContent("0.5%");
    expect(row).toHaveTextContent("10.0×");
    expect(row).toHaveTextContent("Alert · Critical");
    expect(screen.getByText(/5,400 comparison\(s\) made/)).toBeInTheDocument();
    expect(screen.getByText(/not a count of missing data/)).toBeInTheDocument();
    expect(screen.queryByText(/recommended/i)).not.toBeInTheDocument();
    await waitForAsyncEffects();
    expect((await axe(container)).violations).toHaveLength(0);
  });

  it("shows saved differences after a restart cleared the detail, and says when some are missing", async () => {
    vi.mocked(getSourceAgreement).mockResolvedValue(agreement({
      status: "no-observations", statusExplanation: "No provider recorded trade observations.", comparisonsPerformed: 0,
      alertingDisagreementCount: 0, disagreementsReturned: 0, providers: [], disagreements: [],
      saved: { rowCount: 2, unreadableRows: 1, rows: [{ symbol: "AAPL", field: "Price", provider1: "Alpaca", provider2: "Polygon",
        firstAt: "2026-12-04T15:01:02Z", lastAt: "2026-12-04T15:01:58Z", occurrences: 412, largestAt: "2026-12-04T15:01:30Z",
        value1: "190", value2: "200", relativeDifferencePercent: 5, tolerancePercent: 0.5, severity: "Critical", informational: false }] }
    }));
    const { container } = renderDossier("?tab=sources&sourceDate=2026-12-04");
    const saved = within(await screen.findByRole("region", { name: "Saved differences" }));
    expect(saved.getByText(/newest 1 of 2 rows.*1 saved row\(s\) for this day could not be read/)).toBeInTheDocument();
    const row = saved.getByRole("row", { name: /15:01:02 UTC/ });
    expect(row).toHaveTextContent("412");
    expect(row).toHaveTextContent("Alpaca 190");
    expect(row).toHaveTextContent("5%");
    await waitForAsyncEffects();
    expect((await axe(container)).violations).toHaveLength(0);
  });

  it("explains an apparent rounded tie across midnight and clears the inspector on date change", async () => {
    const response = agreement();
    response.disagreements = [{ ...response.disagreements[0], observedAt: "2026-12-04T00:00:00Z",
      value1: "0.0000", value2: "0.0000", absoluteDifference: 0.00001, relativeDifferencePercent: 25,
      inputs: { triggerProvider: "Polygon", firstAt: "2026-12-03T23:59:59.5Z", secondAt: "2026-12-04T00:00:00Z",
        firstValue: "0.00003", secondValue: "0.00004", absoluteDifference: "0.00001", separationMilliseconds: "500" } }];
    vi.mocked(getSourceAgreement).mockResolvedValueOnce(response);
    renderDossier("?tab=sources&sourceDate=2026-12-04");
    await userEvent.selectOptions(await screen.findByLabelText("Observation inputs"), "apart");
    await userEvent.click(screen.getByRole("button", { name: /Inspect 500 ms/ }));
    const panel = screen.getByRole("region", { name: "Observation inputs" });
    expect(panel).toHaveTextContent("2026-12-03 23:59:59.5 UTC");
    expect(panel).toHaveTextContent("Verify ticker identity");
    expect(panel).toHaveTextContent("0.00003");
    expect(panel).toHaveTextContent("0.00004");
    expect(panel).toHaveTextContent("Relative 25%");
    await userEvent.clear(screen.getByLabelText("Date (UTC)"));
    expect(screen.queryByRole("region", { name: "Observation inputs" })).toBeNull();
  });

  it("keeps the question in the URL when the operator switches to quotes", async () => {
    renderDossier("?tab=sources&sourceDate=2026-12-04");
    await screen.findByText("Disagreement recorded");
    vi.mocked(getSourceAgreement).mockResolvedValue(agreement({ eventType: "Quote", status: "within-tolerance", statusExplanation: "2 providers recorded quote observations.", alertingDisagreementCount: 0, disagreementsReturned: 0, disagreements: [] }));
    await userEvent.selectOptions(screen.getByLabelText("Event type"), "Quote");
    expect(await screen.findByText("Within tolerance")).toBeInTheDocument();
    expect(within(screen.getByRole("region", { name: "Agreement outcome" })).getByText(/Agreement is not proof of correctness/)).toBeInTheDocument();
    expect(screen.getByLabelText("Current location")).toHaveTextContent("sourceEvent=Quote");
    expect(getSourceAgreement).toHaveBeenLastCalledWith("AAPL", "2026-12-04", "Quote", expect.anything());
  });

  it("refuses to guess a market-data symbol when the Security Master records no ticker in force", async () => {
    vi.mocked(getSecurityIdentity).mockResolvedValue({ ...identity, identifiers: identity.identifiers.filter(item => item.value !== "aapl") });
    renderDossier("?tab=sources");
    expect(await screen.findByText(/records no ticker in force/)).toBeInTheDocument();
    await waitForAsyncEffects();
    expect(getSourceAgreement).not.toHaveBeenCalled();
  });

  it("reports a failed read without implying agreement and retries the same question", async () => {
    vi.mocked(getSourceAgreement).mockRejectedValueOnce(new Error("Host unavailable."));
    renderDossier("?tab=sources&sourceDate=2026-12-04");
    expect(await screen.findByRole("alert")).toHaveTextContent("Nothing is inferred about agreement");
    await userEvent.click(screen.getByRole("button", { name: "Retry" }));
    await waitFor(() => expect(getSourceAgreement).toHaveBeenCalledTimes(2));
    expect(await screen.findByText("Disagreement recorded")).toBeInTheDocument();
  });

  it("discloses when only part of the recorded differences is listed", async () => {
    vi.mocked(getSourceAgreement).mockResolvedValue(agreement({ alertingDisagreementCount: 300, informationalDifferenceCount: 20, disagreementsReturned: 1 }));
    renderDossier("?tab=sources&sourceDate=2026-12-04");
    expect(await screen.findByText("Showing 1 of 320 recorded differences, alerts first and newest first. Export is unavailable for partial results.")).toBeInTheDocument();
  });

  it("keeps an expired link unresolved until the user chooses a dated ticker", async () => {
    renderDossier("?tab=sources&sourceDate=2018-04-13&sourceSymbol=AAPL");
    expect(await screen.findByText(/Ticker AAPL is unavailable/)).toBeInTheDocument();
    expect(getSourceAgreement).not.toHaveBeenCalled();
    await userEvent.selectOptions(screen.getByLabelText("Market-data ticker"), "APL-OLD");
    await waitFor(() => expect(getSourceAgreement).toHaveBeenCalledWith("APL-OLD", "2018-04-13", "Trade", expect.anything()));
    expect(screen.getByLabelText("Current location")).toHaveTextContent("sourceSymbol=APL-OLD");
  });

  it("rejects a different security identity and offers recovery", async () => {
    vi.mocked(getSecurityIdentity).mockResolvedValueOnce({ ...identity, securityId: "other" });
    renderDossier("?tab=sources&sourceDate=2026-12-04");
    await userEvent.click(await screen.findByRole("button", { name: "Retry identifiers" }));
    await screen.findByText("Disagreement recorded");
    expect(getSourceAgreement).toHaveBeenCalledTimes(1);
  });

  it.each(["2026-02-30", "2999-01-01"])("blocks invalid date %s without substituting today", async date => {
    renderDossier("?tab=sources&sourceDate=" + date);
    expect(await screen.findByRole("alert")).toHaveTextContent("Choose a valid UTC date");
    expect(getSourceAgreement).not.toHaveBeenCalled();
  });
});
