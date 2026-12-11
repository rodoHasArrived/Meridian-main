import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import { renderWithRouter } from "@/test/render";
import { ApiError } from "@/lib/api-errors";
import { OptionsScreen } from "./options-screen";
import type { OptionQuoteDto, OptionsChainResponse, OptionsSummaryResponse } from "@/types/options-chain.types";

const mocks = vi.hoisted(() => ({ summary: vi.fn(), tracked: vi.fn(), expirations: vi.fn(), chain: vi.fn(), refresh: vi.fn(), screen: vi.fn() }));
vi.mock("@/lib/api/options-chain.api", () => ({ getOptionsSummary: mocks.summary, getTrackedOptionUnderlyings: mocks.tracked,
  getOptionExpirations: mocks.expirations, getOptionChain: mocks.chain, refreshOptionChain: mocks.refresh }));
vi.mock("@/lib/api/option-visualization.api", () => ({ screenOptions: mocks.screen, listOptionAssessments: vi.fn().mockResolvedValue([]),
  previewOptionAssessment: vi.fn(), acceptOptionAssessment: vi.fn(), optionAssessmentSourceUrl: () => "/source" }));

const configured: OptionsSummaryResponse = { trackedContracts: 4, trackedChains: 1, trackedUnderlyings: 1, contractsWithGreeks: 2,
  contractsWithOpenInterest: 2, providerAvailable: true, timestamp: "2026-12-08T15:00:00Z", providerId: "alpaca-options",
  providerDisplayName: "Alpaca Options", providerMode: "Configured", isFallbackProvider: false, providerStatusMessage: "Alpaca Options is configured." };
const quote = (right: "Call" | "Put", strike: number, delta: number | null): OptionQuoteDto => ({ symbol: `XYZ${right[0]}${strike}`, underlyingSymbol: "XYZ",
  strike, right, expiration: "2027-01-15", style: "American", bidPrice: 2.5, bidSize: 10, askPrice: 2.6, askSize: 12, lastPrice: null,
  midPrice: 2.55, spread: 0.1, underlyingPrice: 100, impliedVolatility: 0.31, delta, gamma: 0.02, theta: -0.04, vega: 0.11,
  openInterest: 1200, volume: 300, isInTheMoney: right === "Call" ? strike < 100 : strike > 100, moneyness: 1, notionalValue: null,
  sequenceNumber: 1, source: "alpaca-options", timestamp: "2026-12-08T15:00:00Z" });
const chain: OptionsChainResponse = { underlyingSymbol: "XYZ", underlyingPrice: 100, expiration: "2027-01-15", daysToExpiration: 38,
  instrumentType: "EquityOption", atTheMoneyStrike: 100, putCallVolumeRatio: 0.8, putCallOpenInterestRatio: null,
  calls: [quote("Call", 95, 0.62), quote("Call", 105, null)], puts: [quote("Put", 95, -0.38)], totalContracts: 3, timestamp: "2026-12-08T15:00:00Z" };

describe("OptionsChainPanel", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mocks.summary.mockResolvedValue(configured);
    mocks.tracked.mockResolvedValue({ underlyings: ["XYZ"], count: 1, timestamp: "2026-12-08T15:00:00Z" });
    mocks.expirations.mockResolvedValue({ underlyingSymbol: "XYZ", expirations: ["2026-12-18", "2027-01-15"], count: 2, timestamp: "" });
    mocks.chain.mockResolvedValue(chain);
  });

  it("walks underlying → expiration → chain with greeks, provenance and explicit missing values", async () => {
    const user = userEvent.setup();
    const { container } = renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options"] });
    expect(await screen.findByText(/Provider: Alpaca Options \(Configured\)/)).toBeInTheDocument();
    expect(mocks.chain).not.toHaveBeenCalled();

    await user.type(screen.getByLabelText("Chain underlying"), "xyz");
    await user.click(screen.getByRole("button", { name: "Load expirations" }));
    expect(mocks.expirations).toHaveBeenCalledWith("XYZ", expect.anything());
    await user.selectOptions(await screen.findByLabelText("Expiration"), "2027-01-15");
    await user.click(screen.getByRole("button", { name: "Load chain" }));

    expect(mocks.chain).toHaveBeenCalledWith("XYZ", "2027-01-15", 10, expect.anything());
    const calls = await screen.findByRole("table", { name: "XYZ 2027-01-15 calls" });
    expect(within(calls).getByText("XYZC95 · ITM")).toBeInTheDocument();
    expect(within(calls).getByText("0.62")).toBeInTheDocument();
    expect(within(calls).getAllByText("Not available").length).toBeGreaterThan(0);
    const loaded = screen.getByRole("region", { name: "Loaded option chain" });
    const quoteSources = within(loaded).getByText("Quote sources").closest("div")!;
    expect(within(quoteSources).getByText("alpaca-options")).toBeInTheDocument();
    const observed = within(loaded).getByText("Reported timestamp (source time unverified)").closest("div")!;
    expect(within(observed).getByText("2026-12-08T15:00:00Z")).toBeInTheDocument();
    const results = await axe(container);
    expect(results.violations.map(violation => ({ id: violation.id, targets: violation.nodes.map(node => node.target) }))).toEqual([]);
  });

  it("restores the chain selection from the URL without loading a chain", async () => {
    renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options&chainSymbol=XYZ&chainExpiration=2027-01-15"] });
    expect(await screen.findByLabelText("Chain underlying")).toHaveValue("XYZ");
    await screen.findByText(/Provider: Alpaca Options/);
    expect(mocks.chain).not.toHaveBeenCalled();
    expect(mocks.refresh).not.toHaveBeenCalled();
  });

  it.each([
    null, "{", JSON.stringify({ extensions: { outcome: "Empty" } }),
    JSON.stringify({ type: "https://meridian.io/errors/options-acquisition", extensions: { outcome: "Empty", underlyingSymbol: "OTHER", expiration: "2027-01-15", strikeRange: 10 } }),
    JSON.stringify({ type: "https://meridian.io/errors/options-acquisition", extensions: { outcome: "Empty", underlyingSymbol: "XYZ", expiration: "2027-01-15", strikeRange: 2 } })
  ])("keeps the loaded chain when a 404 does not prove completed-empty acquisition for this request (%s)", async responseBody => {
    const user = userEvent.setup();
    mocks.refresh.mockRejectedValue(new ApiError({ path: "/api/options/refresh", status: 404, responseBody }));
    renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options&chainSymbol=XYZ&chainExpiration=2027-01-15"] });
    await user.click(await screen.findByRole("button", { name: "Load expirations" }));
    await user.click(await screen.findByRole("button", { name: "Load chain" }));
    await screen.findByRole("table", { name: "XYZ 2027-01-15 calls" });
    await user.click(screen.getByRole("button", { name: "Refresh from provider" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(/No chain is available for XYZ expiring 2027-01-15/);
    expect(screen.getByRole("table", { name: "XYZ 2027-01-15 calls" })).toBeInTheDocument();
    expect(screen.queryByText("No contracts returned")).not.toBeInTheDocument();
  });

  it.each(["Load chain", "Refresh from provider"])("clears the previous chain when %s establishes completed-empty acquisition", async button => {
    const user = userEvent.setup();
    renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options&chainSymbol=XYZ&chainExpiration=2027-01-15"] });
    await user.click(await screen.findByRole("button", { name: "Load expirations" }));
    await user.click(await screen.findByRole("button", { name: "Load chain" }));
    await screen.findByRole("table", { name: "XYZ 2027-01-15 calls" });
    const empty = new ApiError({ path: "/api/options/refresh", status: 404, responseBody: JSON.stringify({
      type: "https://meridian.io/errors/options-acquisition", extensions: { outcome: "Empty", underlyingSymbol: "XYZ", expiration: "2027-01-15", strikeRange: 10 }
    }) });
    (button === "Load chain" ? mocks.chain : mocks.refresh).mockRejectedValueOnce(empty);

    await user.click(screen.getByRole("button", { name: button }));

    expect(await screen.findByText("No contracts returned")).toBeInTheDocument();
    expect(screen.getByText(/completed the requested chain acquisition for XYZ expiring 2027-01-15/)).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "XYZ 2027-01-15 calls" })).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Loaded option chain" })).not.toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(screen.queryByText(/provider has no credentials|credentials or coverage may be missing/)).not.toBeInTheDocument();
  });

  it.each(["indicative", "opra"] as const)("shows %s feed, independent observations and date-only open interest", async feed => {
    const user = userEvent.setup();
    const provenance = { providerId: "alpaca", environment: "Paper", feedLabel: `${feed} options; IEX underlying`,
      entitlementLabel: `Requested ${feed} feed accepted; scope not reported`, dataSemantics: "Independent observations",
      requests: 1, responsesWithData: 1, unavailable: 0, emptyResponses: 0, staleResponses: 1, staleResponsesAccepted: 1, replayEvents: 0 };
    const receipt = "2026-12-10T15:30:00Z";
    const underlying = { sourceTimestamp: "2026-12-10T14:59:58Z", timestampNanoseconds: null, timeframe: "REAL-TIME", feed: "iex",
      receiptTimestamp: "2026-12-10T15:29:58Z" };
    const observed = { ...quote("Call", 95, null), impliedVolatility: null, volume: null, openInterest: 0,
      multiplier: 10, currency: "USD", instrumentType: "EquityOption", style: "European",
      observation: { receiptTimestamp: receipt, provenance,
        quote: { sourceTimestamp: "2026-12-10T15:00:00.1234567Z", timestampNanoseconds: "1797001200123456789",
          sourceTimestampText: "2026-12-10T15:00:00.123456789Z", timeframe: feed === "indicative" ? "INDICATIVE" : "REAL-TIME", feed },
        trade: { sourceTimestamp: "2026-12-10T14:45:00Z", timestampNanoseconds: null, timeframe: "DELAYED", feed },
        underlying, isIndicative: feed === "indicative", isDelayed: true,
        openInterestSourceDate: "2026-12-09", contractReceiptTimestamp: "2026-12-10T15:29:59Z",
        contractNativeId: "contract-001", underlyingNativeId: "asset-001", deliverables: [{ type: "equity", symbol: "XYZ", assetId: "asset-001",
          amount: 10, allocationPercentage: 100, settlementType: "physical", settlementMethod: "regular", delayedSettlement: false }] } };
    mocks.chain.mockResolvedValue({ ...chain, timestamp: "2026-12-10T15:00:00.1234567Z", calls: [observed], puts: [], totalContracts: 1,
      observation: { receiptTimestamp: receipt, provenance, referencePages: 1, snapshotPages: 2, underlying, requestedStrikeRange: 10 } });
    renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options&chainSymbol=XYZ&chainExpiration=2027-01-15"] });
    await user.click(await screen.findByRole("button", { name: "Load expirations" }));
    await user.click(await screen.findByRole("button", { name: "Load chain" }));

    const loaded = await screen.findByRole("region", { name: "Loaded option chain" });
    expect(within(loaded).getByText("Collection received").nextSibling).toHaveTextContent(receipt);
    expect(within(loaded).getByText("Earliest quote observed").nextSibling).toHaveTextContent("2026-12-10T15:00:00.1234567Z");
    expect(within(loaded).getByText(/independently timed observations/)).toBeInTheDocument();
    await user.click(screen.getByLabelText("Observation evidence for XYZC95"));
    const details = screen.getByLabelText("Observation evidence for XYZC95").closest("details")!;
    expect(within(details).getByText("2026-12-10T15:00:00.123456789Z")).toBeInTheDocument();
    expect(within(details).getByText("1797001200123456789")).toBeInTheDocument();
    expect(within(details).getByText("2026-12-10T14:45:00Z")).toBeInTheDocument();
    expect(within(details).getByText("2026-12-09")).toBeInTheDocument();
    expect(within(details).getByText("Quote age at receipt (whole seconds)").nextSibling).toHaveTextContent("1799 seconds");
    expect(within(details).getByText("Trade age at receipt (whole seconds)").nextSibling).toHaveTextContent("2700 seconds");
    expect(within(details).getByText("Underlying age at receipt (whole seconds)").nextSibling).toHaveTextContent("1800 seconds");
    expect(within(details).getByText("Underlying received").nextSibling).toHaveTextContent("2026-12-10T15:29:58Z");
    expect(within(details).getByText("Deliverables").nextSibling).toHaveTextContent("10 XYZ (equity; 100% allocation; physical / regular; delayed settlement: false)");
    expect(within(details).getByText("Price multiplier").nextSibling).toHaveTextContent("10");
    expect(within(details).getByText("European")).toBeInTheDocument();
    expect(within(details).getByText(provenance.entitlementLabel)).toBeInTheDocument();
    const calls = screen.getByRole("table", { name: "XYZ 2027-01-15 calls" });
    expect(within(calls).getByText("0 / Not available")).toBeInTheDocument();
  });

  it.each([
    ["Incomplete", "The options provider could not establish complete chain coverage. No partial chain was accepted."],
    ["Unavailable", "The configured options providers could not supply a usable chain. This does not establish an empty option population."]
  ])("keeps the previous chain visible when refresh reports %s acquisition", async (outcome, detail) => {
    const user = userEvent.setup();
    mocks.refresh.mockRejectedValue(new ApiError({ path: "/api/options/refresh", status: 503,
      detail, responseBody: JSON.stringify({ type: "https://meridian.io/errors/options-acquisition", extensions: { outcome } }) }));
    renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options&chainSymbol=XYZ&chainExpiration=2027-01-15"] });
    await user.click(await screen.findByRole("button", { name: "Load expirations" }));
    await user.click(await screen.findByRole("button", { name: "Load chain" }));
    await screen.findByRole("table", { name: "XYZ 2027-01-15 calls" });
    await user.click(screen.getByRole("button", { name: "Refresh from provider" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(detail);
    expect(screen.getByRole("table", { name: "XYZ 2027-01-15 calls" })).toBeInTheDocument();
    expect(screen.queryByText("No contracts returned")).not.toBeInTheDocument();
  });

  it("labels a synthetic fallback provider and disables refresh when no provider is configured", async () => {
    mocks.summary.mockResolvedValueOnce({ ...configured, providerId: "synthetic", providerDisplayName: "Synthetic Options", providerMode: "Fallback", isFallbackProvider: true, providerStatusMessage: "Synthetic Options fallback is active." });
    const { unmount } = renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options"] });
    expect(await screen.findByText("Fallback provider: Synthetic Options")).toBeInTheDocument();
    expect(screen.getByText(/not market observations/)).toBeInTheDocument();
    unmount();

    const user = userEvent.setup();
    mocks.summary.mockResolvedValueOnce({ ...configured, providerAvailable: false, providerId: null, providerDisplayName: null, providerMode: "Unavailable", providerStatusMessage: "No options provider configured." });
    renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options&chainSymbol=XYZ"] });
    expect(await screen.findByText("No options provider configured")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Load expirations" }));
    expect(await screen.findByRole("button", { name: "Refresh from provider" })).toBeDisabled();
  });

  it("explains an unavailable options service instead of offering a chain", async () => {
    mocks.summary.mockRejectedValue(new ApiError({ path: "/api/options/summary", status: 503 }));
    renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options&chainSymbol=XYZ"] });
    expect(await screen.findByText("Options data unavailable")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Load expirations" })).toBeDisabled();
  });

  it("does not claim an underlying has no options when the provider returns no expirations", async () => {
    const user = userEvent.setup();
    mocks.expirations.mockResolvedValue({ underlyingSymbol: "XYZ", expirations: [], count: 0, timestamp: "" });
    renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options&chainSymbol=XYZ"] });
    await screen.findByText(/Provider: Alpaca Options/);
    await user.click(screen.getByRole("button", { name: "Load expirations" }));
    expect(await screen.findByText("No expirations reported")).toBeInTheDocument();
    expect(screen.getByText(/does not prove the underlying has no listed options/)).toBeInTheDocument();
    expect(screen.getByText(/completed the expiration listing for XYZ and returned no expirations/)).toBeInTheDocument();
    expect(screen.queryByText(/credentials or coverage may be missing/)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Load chain" })).not.toBeInTheDocument();
  });

  it("shows incomplete expiration acquisition as failure instead of an empty listing", async () => {
    const user = userEvent.setup();
    mocks.expirations.mockRejectedValue(new ApiError({ path: "/api/options/expirations/XYZ", status: 503,
      detail: "The options provider could not establish complete expiration listing coverage. No partial expiration listing was accepted." }));
    renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options&chainSymbol=XYZ"] });
    await screen.findByText(/Provider: Alpaca Options/);
    await user.click(screen.getByRole("button", { name: "Load expirations" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("No partial expiration listing was accepted.");
    expect(screen.queryByText("No expirations reported")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Load chain" })).not.toBeInTheDocument();
  });

  it("hands the inspected underlying to the screening criteria", async () => {
    const user = userEvent.setup();
    renderWithRouter(<OptionsScreen />, { initialEntries: ["/data/quotes?view=options&chainSymbol=XYZ&chainExpiration=2027-01-15"] });
    await user.click(await screen.findByRole("button", { name: "Load expirations" }));
    await user.click(await screen.findByRole("button", { name: "Load chain" }));
    await user.click(await screen.findByRole("button", { name: "Screen XYZ contracts" }));
    await waitFor(() => expect(screen.getByLabelText("Underlying")).toHaveValue("XYZ"));
    expect(screen.getByLabelText("Strikes each side of ATM", { selector: "#option-screening-criteria input" })).toHaveValue(10);
    expect(mocks.screen).not.toHaveBeenCalled();
  });
});
