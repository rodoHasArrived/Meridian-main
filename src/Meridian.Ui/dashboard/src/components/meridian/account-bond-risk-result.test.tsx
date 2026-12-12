import { render, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import type { BondPortfolioRiskRequest, BondPortfolioRiskResult } from "@/types/bond-workflow.types";
import { AccountBondRiskResult } from "./account-bond-risk-result";

const request: BondPortfolioRiskRequest = {
  context: { asOf: "2026-11-12T00:00:00Z", settlementDate: "2026-11-12", knownAt: "2026-11-12T12:00:00Z" },
  parallelShiftBps: "100", spreadWideningBps: "100", includeCombinedRateSpread: true, runId: "joint-synthetic"
};

function fixture(): BondPortfolioRiskResult {
  return {
    scope: { tenantId: "tenant", companyId: "company", accountId: "account", bookId: "book", baseCurrency: "USD" },
    context: request.context, runId: request.runId, holdingsBatchId: "accepted-batch", holdingsContentHash: "retained-input-hash",
    isComplete: false, issues: ["One source holding cannot be modeled."], buckets: [],
    positions: [{
      securityId: "usd-security", issuer: "Synthetic USD issuer", currency: "USD", maturity: "2028-11-12", signedOriginalFace: "1000",
      presentValue: "9007199254740993.123456789", dv01: "-1", cs01: "-1",
      scenarios: [{ scenario: "rates-and-spreads-up", presentValue: "9007199254740893.123456789", change: "-100" }],
      issues: [], rateSpreadAttribution: { rateEffect: "-60", spreadEffect: "-50", interactionEffect: "10", combinedChange: "-100" }
    }, {
      securityId: "eur-security", issuer: "Synthetic EUR issuer", currency: "EUR", maturity: "2028-11-12", signedOriginalFace: "1000",
      presentValue: "1000", dv01: "-0.1", cs01: "-0.1",
      scenarios: [{ scenario: "rates-and-spreads-up", presentValue: "990", change: "-10" }],
      issues: [], rateSpreadAttribution: { rateEffect: "-6", spreadEffect: "-5", interactionEffect: "1", combinedChange: "-10" }
    }],
    scenarioAnalysis: {
      methodologyVersion: "joint-risk-v1", limitations: ["Instantaneous full revaluation; no future trading or financing is assumed."],
      unmodeledHoldings: [{ securityId: null, identifier: "UNMAPPED-CAD", currency: "CAD", reason: "Canonical identity is unavailable." }],
      summaries: [
        { scenario: "rates-and-spreads-up", currency: "USD", positions: 1, coveredPositions: 1, knownBaselinePresentValue: "9007199254740993.123456789", knownPresentValue: "9007199254740893.123456789", knownChange: "-100", isComplete: false, rateSpreadAttribution: { rateEffect: "-60", spreadEffect: "-50", interactionEffect: "10", combinedChange: "-100" } },
        { scenario: "rates-and-spreads-up", currency: "EUR", positions: 1, coveredPositions: 1, knownBaselinePresentValue: "1000", knownPresentValue: "990", knownChange: "-10", isComplete: false, rateSpreadAttribution: { rateEffect: "-6", spreadEffect: "-5", interactionEffect: "1", combinedChange: "-10" } },
        { scenario: "rates-and-spreads-up", currency: "CAD", positions: 0, coveredPositions: 0, knownBaselinePresentValue: null, knownPresentValue: null, knownChange: null, isComplete: false, rateSpreadAttribution: null }
      ]
    }
  };
}

describe("AccountBondRiskResult", () => {
  it("keeps exact native totals and incomplete source holdings visible without constructing a cross-currency total", () => {
    render(<AccountBondRiskResult result={fixture()} request={request} />);
    const values = screen.getByRole("table", { name: "Native currency scenario values" });
    const rows = within(values).getAllByRole("row");
    const usd = rows.find(row => row.textContent?.includes("USD"))!;
    const eur = rows.find(row => row.textContent?.includes("EUR"))!;
    const cad = rows.find(row => row.textContent?.includes("CAD"))!;
    expect(usd).toHaveTextContent("9,007,199,254,740,993.123456789");
    expect(usd).toHaveTextContent("9,007,199,254,740,893.123456789");
    expect(eur).toHaveTextContent("1,000"); expect(eur).toHaveTextContent("990");
    expect(cad).toHaveTextContent("0 / 0 · Partial");
    expect(within(cad).getAllByText("Unavailable")).toHaveLength(3);
    expect(within(values).queryByText(/total/i)).not.toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Unmodeled account holdings" })).toHaveTextContent("UNMAPPED-CAD · CAD · Security identity unavailable");
    expect(screen.getByText(/Partial calculation coverage/)).toBeInTheDocument();
  });

  it("shows supplied attribution per currency and per position with an explicit nonlinear residual", () => {
    render(<AccountBondRiskResult result={fixture()} request={request} />);
    const table = screen.getByRole("table", { name: "Rate spread and interaction attribution" });
    const usd = within(table).getAllByRole("row").find(row => row.textContent?.includes("USD"))!;
    expect(within(usd).getByText("-60")).toBeInTheDocument();
    expect(within(usd).getByText("-50")).toBeInTheDocument();
    expect(within(usd).getByText("10")).toBeInTheDocument();
    expect(within(usd).getByText("-100")).toBeInTheDocument();
    expect(screen.getByText(/The residual is not a causal allocation/)).toBeInTheDocument();
    expect(screen.getByText("Attribution (USD): rate -60 · spread -50 · interaction residual 10 · combined -100")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Scenario methodology limitations" })).toHaveTextContent("Instantaneous full revaluation");
  });

  it("distinguishes a measured zero from unavailable scenario amounts and attribution", () => {
    const result = fixture();
    result.scenarioAnalysis!.summaries[0] = { ...result.scenarioAnalysis!.summaries[0], knownBaselinePresentValue: "0", knownPresentValue: "0", knownChange: "0", rateSpreadAttribution: { rateEffect: "0", spreadEffect: "0", interactionEffect: "0", combinedChange: "0" } };
    result.positions[0].rateSpreadAttribution = null;
    render(<AccountBondRiskResult result={result} request={request} />);
    const usd = within(screen.getByRole("table", { name: "Native currency scenario values" })).getAllByRole("row").find(row => row.textContent?.includes("USD"))!;
    expect(within(usd).getAllByText("0")).toHaveLength(3);
    expect(within(usd).queryByText("Unavailable")).not.toBeInTheDocument();
    expect(screen.getByText("Combined rate/spread attribution: Unavailable")).toBeInTheDocument();
  });

  it("does not invent aggregate results for legacy or opt-out runs", () => {
    const result = fixture(); delete result.scenarioAnalysis;
    const legacyRequest = { ...request }; delete legacyRequest.includeCombinedRateSpread;
    render(<AccountBondRiskResult result={result} request={legacyRequest} />);
    expect(screen.queryByRole("table", { name: "Native currency scenario values" })).not.toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Rate spread and interaction attribution" })).not.toBeInTheDocument();
    expect(screen.getByText(/This result has no retained scenario comparison or attribution/)).toBeInTheDocument();
    expect(screen.getByText(/Earlier position results remain available below/)).toBeInTheDocument();
  });
});
