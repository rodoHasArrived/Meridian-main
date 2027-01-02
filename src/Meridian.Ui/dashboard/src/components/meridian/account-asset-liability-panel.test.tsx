import { FundingBreachEvidence } from "./funding-breach-evidence";
import { fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { AccountAssetLiabilityPanel } from "./account-asset-liability-panel";
import type { AssetLiabilityAnalysisResult } from "@/types/asset-liability.types";

const profile = { profileId: "synthetic", name: "Synthetic obligations", version: "v1", source: "synthetic fixture", assumptions: [], flows: [
  { flowId: "jan", paymentDate: "2027-01-20", currency: "USD", amount: "50000", basis: "Contractual", category: "Scheduled payment" }
] };
const result: AssetLiabilityAnalysisResult = {
  runId: "alm-1", methodologyVersion: "alm-analysis-v1", scope: { tenantId: "t", companyId: "c", accountId: "account", bookId: "book", baseCurrency: "USD" },
  context: { asOf: "2027-01-01T00:00:00Z", settlementDate: "2027-01-01", knownAt: "2027-01-01T00:00:00Z" }, analysisStart: "2027-01-01", horizonEnd: "2027-02-28",
  holdingsBatchId: "batch", holdingsContentHash: "hash", liabilityProfileId: "synthetic", liabilityProfileVersion: "v1", liabilityProfileContentSha256: "abc",
  liabilityDiscount: null, assets: [], liabilities: [],
  ladders: [{ currency: "USD", openingLiquidity: "10000", firstShortfallBucketEnd: "2027-01-31", largestShortfall: "20000", closingLiquidity: "20000", liabilityFlowsBeyondHorizon: 0, isComplete: true, issues: [], buckets: [
    { start: "2027-01-01", end: "2027-01-31", assetContractualReceipts: "20000", assetForecastReceipts: "0", knownLiabilityPayments: "50000", unavailableLiabilityFlows: 0, netFlow: "-30000", closingLiquidity: "-20000", belowMinimum: true },
    { start: "2027-02-01", end: "2027-02-28", assetContractualReceipts: "80000", assetForecastReceipts: "0", knownLiabilityPayments: "40000", unavailableLiabilityFlows: 0, netFlow: "40000", closingLiquidity: "20000", belowMinimum: false }
  ] }],
  economicPositions: [{ currency: "USD", assetValue: null, liabilityValue: null, surplus: null, fundingRatio: null, assetDv01: null, liabilityDv01: null, netDv01: null, assetDuration: null, liabilityDuration: null, durationGap: null, firstOrderSurplusChange: null, scenarios: [], isComplete: false, issues: [] }],
  immunization: [{ currency: "USD", condition: "Every interim payment funded", status: "NotMet", detail: "Liquidity first falls below the reserve in the bucket ending 2027-01-31." }],
  limitations: ["Economic values are modeled present values; they are not book values."], issues: ["No liability discount basis was selected."], isComplete: false, generatedAt: "2027-01-01T00:00:00Z"
};

afterEach(() => vi.unstubAllGlobals());

describe("AccountAssetLiabilityPanel", () => {
  it("posts the exact borrower definition and displays the projected liability components", async () => {
    const rawDefinition = '{"templateId":"fixed-rate-bullet","perspective":"Borrower","principal":100000.0000000000123456789}';
    const fetch = vi.fn<typeof globalThis.fetch>(async () => new Response(JSON.stringify({
      ...result,
      arrangementLiability: { definitionHash: "definition-hash", profile: {
        ...profile, flows: [{ ...profile.flows[0], basis: "Projected", category: "Fee", amount: "1000" }]
      } }
    }), { headers: { "Content-Type": "application/json" } }));
    vi.stubGlobal("fetch", fetch);

    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" />);
    fireEvent.change(screen.getByLabelText("Liability source"), { target: { value: "arrangement" } });
    fireEvent.change(screen.getByLabelText("Arrangement definition JSON"), { target: { value: rawDefinition } });
    fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: "2027-02-28" } });
    fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));

    await screen.findByText("Projected borrower payments");
    expect(fetch).toHaveBeenCalledWith("/api/ledger/books/book/accounts/account/asset-liability", expect.objectContaining({
      body: expect.stringContaining(`"arrangementDefinition":${rawDefinition}`)
    }));
    expect(fetch.mock.calls[0][1]?.body).toContain('"liabilities":null');
    expect(screen.getByText("Fee")).toBeTruthy();
    expect(screen.getByText(/Definition definition-hash/)).toBeTruthy();
  });

  it("sends the supplied profile with an explicit flat discount assumption and shows the interim shortfall", async () => {
    const analyze = vi.fn(async () => result);
    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" analyze={analyze} />);
    fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: JSON.stringify(profile) } });
    fireEvent.change(screen.getByLabelText(/Settled opening liquidity JSON/), { target: { value: '[{"currency":"USD","amount":10000.000000000000000001,"source":"statement"}]' } });
    fireEvent.change(screen.getByLabelText("Or flat annual rate assumption"), { target: { value: "0.04" } });
    fireEvent.change(screen.getByLabelText("Assumption currency"), { target: { value: "usd" } });
    fireEvent.change(screen.getByLabelText("Assumption label"), { target: { value: "Synthetic 4% liability rate" } });
    fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: "2027-02-28" } });
    fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));
    await screen.findByRole("region", { name: "Asset-liability analysis result" });
    expect(analyze).toHaveBeenCalledWith("book", "account", expect.objectContaining({
      openingLiquidity: [{ currency: "USD", amount: "10000.000000000000000001", source: "statement" }],
      liabilities: profile, horizonEnd: "2027-02-28", buckets: "Monthly",
      liabilityDiscount: { flatAnnualEffectiveRate: "0.04", currency: "USD", assumptionLabel: "Synthetic 4% liability rate" },
      context: expect.objectContaining({ asOf: "2027-01-01T00:00:00Z", settlementDate: "2027-01-01" })
    }), expect.any(Object));
    expect(screen.getByText(/first shortfall in bucket ending 2027-01-31/)).toBeTruthy();
    expect(screen.getByText("Not met")).toBeTruthy();
    expect(screen.getByText(/unavailable values are not treated as zero/)).toBeTruthy();
  });

  it("shows the dated reserve breach even when the bucket closes above reserve", async () => {
    const ladder = result.ladders[0];
    const recovered = {
      ...ladder, firstShortfallDate: "2027-01-20", largestShortfall: "40000", closingLiquidity: "10000",
      buckets: [{ ...ladder.buckets[0], assetContractualReceipts: "50000", netFlow: "0", closingLiquidity: "10000", belowMinimum: false }]
    };
    const analyze = vi.fn(async () => ({ ...result, methodologyVersion: "alm-analysis-v2", ladders: [recovered] }));
    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" analyze={analyze} />);
    fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: JSON.stringify(profile) } });
    fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: "2027-01-31" } });
    fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));
    const caption = await screen.findByText(/first end-of-day shortfall on 2027-01-20/);
    expect(caption.textContent).toContain("largest known modeled shortfall 40,000 USD");
    expect(screen.getByText(/First reported close at or above reserve after breach: 2027-01-31/)).toBeTruthy();
    expect(caption.textContent).toContain("Same-day receipts and payments are netted");
  });

  it("sends key-rate tenors and a reinvestment assumption and shows both beside the contractual ladder", async () => {
    const ladder = result.ladders[0];
    const v3 = {
      ...result, methodologyVersion: "alm-analysis-v3",
      economicPositions: [{ ...result.economicPositions[0], keyRates: [
        { tenor: "2Y", date: "2029-01-01", assetDv01: "300", liabilityDv01: "0", netDv01: "300" },
        { tenor: "10Y", date: "2037-01-01", assetDv01: "0", liabilityDv01: "600", netDv01: "-600" }
      ] }],
      ladders: [{
        ...ladder,
        buckets: ladder.buckets.map((b, index) => ({ ...b, reinvestmentIncome: index === 0 ? "0" : "5", reinvestedClosingLiquidity: index === 0 ? "-20000" : "20005" })),
        reinvestment: { label: "Synthetic 3% assumption", annualEffectiveRate: "0.03", reinvestmentIncome: "5", closingLiquidity: "20005", firstShortfallDate: "2027-01-20", largestShortfall: "20000", fundingDependsOnReinvestment: false }
      }]
    };
    const analyze = vi.fn(async () => v3);
    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" analyze={analyze} />);
    fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: JSON.stringify(profile) } });
    fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: "2027-02-28" } });
    fireEvent.change(screen.getByLabelText("Key-rate tenors (years)"), { target: { value: "2, 10" } });
    fireEvent.change(screen.getByLabelText(/Optional reinvestment assumptions JSON/), { target: { value: '[{"currency":"USD","annualEffectiveRate":"0.03","label":"Synthetic 3% assumption"}]' } });
    fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));
    await screen.findByRole("region", { name: "Asset-liability analysis result" });
    expect(analyze).toHaveBeenCalledWith("book", "account", expect.objectContaining({
      keyRateTenorsYears: [2, 10],
      reinvestment: [{ currency: "USD", annualEffectiveRate: "0.03", label: "Synthetic 3% assumption" }]
    }), expect.any(Object));
    expect(screen.getByText(/Key-rate DV01 profile/)).toBeTruthy();
    expect(screen.getByText("10Y")).toBeTruthy();
    expect(screen.getByText("-600")).toBeTruthy();
    expect(screen.getByText("Closing with reinvestment")).toBeTruthy();
    expect(screen.getByText(/Hypothetical reinvestment at 0.03 \(Synthetic 3% assumption\)/).textContent).toContain("First shortfall on this path 2027-01-20");
  });

  it("rejects malformed key-rate tenors before calling the server", async () => {
    const analyze = vi.fn(async () => result);
    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" analyze={analyze} />);
    fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: JSON.stringify(profile) } });
    fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: "2027-02-28" } });
    fireEvent.change(screen.getByLabelText("Key-rate tenors (years)"), { target: { value: "2y, 10" } });
    fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));
    expect((await screen.findByRole("alert")).textContent).toContain("whole years");
    expect(analyze).not.toHaveBeenCalled();
  });

  it("refuses an ambiguous discount basis before calling the server", async () => {
    const analyze = vi.fn(async () => result);
    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" analyze={analyze} />);
    fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: JSON.stringify(profile) } });
    fireEvent.change(screen.getByLabelText("Liability discount curve ID"), { target: { value: "curve" } });
    fireEvent.change(screen.getByLabelText("Retained curve version ID"), { target: { value: "version" } });
    fireEvent.change(screen.getByLabelText("Or flat annual rate assumption"), { target: { value: "0.04" } });
    fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: "2027-02-28" } });
    fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));
    expect((await screen.findByRole("alert")).textContent).toContain("not both");
    expect(analyze).not.toHaveBeenCalled();
  });

  it("lists retained runs, reopens one and compares it with another", async () => {
    const list = vi.fn(async () => [{ runId: "alm-1", generatedAt: "2027-01-01T00:00:00Z", analysisStart: "2027-01-01", liabilityProfileId: "synthetic", liabilityProfileVersion: "v1", liabilityProfileContentSha256: "abc", isComplete: true, currencies: [{ currency: "USD", surplus: "200000", fundingRatio: "1.2", netDv01: "-200", firstShortfallBucketEnd: null, largestShortfall: null }] }]);
    const load = vi.fn(async () => ({ request: { context: result.context } as never, result: {
      ...result, ladders: [{ ...result.ladders[0], firstShortfallDate: "2027-01-20" }],
      fundingStresses: [{
        methodologyVersion: "alm-funding-stress-v1", definition: { name: "late", assetReceiptDelayDays: 10 }, notes: [],
        currencies: [{ currency: "USD", isComplete: true, closingLiquidity: "20000", closingLiquidityChange: "0",
          firstShortfallDate: "2027-01-20", largestShortfall: "40000", newShortfall: false, receiptsRemoved: 0,
          receiptsPushedBeyondHorizon: 0, liabilityFlowsStressed: 0, issues: [], movements: [
            { scenario: "late", currency: "USD", flowId: "asset:0:0", securityId: "note", basis: "Contractual",
              paymentDate: "2027-01-15", originalEffectiveDate: "2027-01-15", stressedEffectiveDate: "2027-01-25",
              originalAmount: "20000", stressedAmount: "20000", reason: "Receipt delayed" },
            { scenario: "late", currency: "USD", flowId: "jan", securityId: null, basis: "Contractual",
              paymentDate: "2027-01-20", originalEffectiveDate: "2027-01-20", stressedEffectiveDate: "2027-01-20",
              originalAmount: "-50000", stressedAmount: "-50000", reason: "Unchanged payment" }
          ] }]
      }],
      liabilities: [{ ...profile.flows[0], basis: "Contractual" as const, discountFactor: null, presentValue: null, issue: null }]
    } }));
    const compare = vi.fn(async () => ({ baseRunId: "alm-1", compareRunId: "alm-2", holdingsChanged: false, liabilityProfileChanged: true, discountBasisChanged: false, economicDateChanged: false, currencies: [{ currency: "USD", surplusBase: "200000", surplusCompare: "150000", surplusChange: "-50000", fundingRatioBase: "1.2", fundingRatioCompare: "1.14", netDv01Base: null, netDv01Compare: null, largestShortfallBase: null, largestShortfallCompare: null }], notes: ["Liability profile synthetic was revised (v1 → v2); the earlier run keeps its original projection."] }));
    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" list={list} load={load} compare={compare} />);
    fireEvent.click(screen.getByRole("button", { name: "Load retained analyses" }));
    await screen.findByRole("region", { name: "Retained asset-liability analyses" });
    fireEvent.click(screen.getByRole("button", { name: "Open" }));
    await screen.findByRole("region", { name: "Asset-liability analysis result" });
    fireEvent.click(screen.getByText("late · USD stress movements (2)"));
    const table = await screen.findByRole("table", { name: "late · USD stress movements" });
    expect(table.textContent).toContain("asset:0:0 note");
    expect(table.textContent).toContain("2027-01-15 · 20,000");
    expect(table.textContent).toContain("2027-01-25 · 20,000");
    expect(screen.getByText("Cash change through 2027-01-20 · -20,000 USD")).toBeTruthy();
    expect(table.textContent).toContain("Missing at first breach on 2027-01-20");
    expect(table.textContent).toContain("-50,000");
    fireEvent.click(screen.getByText("Investigate USD shortfall on 2027-01-20"));
    expect(screen.getByText(/jan · Contractual · 50,000/)).toBeTruthy();
    expect(screen.getByText(/First reported close at or above reserve after breach: 2027-02-28/).textContent).toContain("20,000 USD");
    const controls = within(screen.getByRole("region", { name: "Retained liability totals" }));
    expect(controls.getByText(/Period ending 2027-02-28 differs/)).toBeTruthy();
    expect(controls.getAllByText("1 · 50000")).toHaveLength(2);
    expect(load).toHaveBeenCalledWith("book", "account", "alm-1", expect.any(Object));
    fireEvent.change(screen.getByLabelText("Compare with retained run ID"), { target: { value: "alm-2" } });
    fireEvent.click(screen.getByRole("button", { name: "Compare retained runs" }));
    const region = await screen.findByRole("region", { name: "Asset-liability run comparison" });
    expect(compare).toHaveBeenCalledWith("book", "account", "alm-1", "alm-2", expect.any(Object));
    expect(region.textContent).toContain("liability profile yes");
    expect(region.textContent).toContain("largest shortfall No amount reported → No amount reported");
    expect(region.textContent).toContain("keeps its original projection");
  });
  it("sends declared funding stresses and shows a new shortfall beside the unchanged base ladder", async () => {
    const stressed: AssetLiabilityAnalysisResult = { ...result,
      ladders: [{ ...result.ladders[0], firstShortfallBucketEnd: null, largestShortfall: null,
        openingLiquidity: "50", closingLiquidity: "50", buckets: [] }],
      fundingStresses: [{
      methodologyVersion: "alm-funding-stress-v1",
      definition: { name: "withdrawal surge", projectedLiabilityIncreasePercent: "50", assetReceiptDelayDays: 10 },
      currencies: [{ currency: "USD", isComplete: true, closingLiquidity: "-50", firstShortfallDate: "2027-01-31", largestShortfall: "50", closingLiquidityChange: "-100", newShortfall: true, receiptsRemoved: 0, receiptsPushedBeyondHorizon: 1, liabilityFlowsStressed: 1, issues: [] }],
      notes: ["Security 5555 is not an accepted holding; its default changes nothing."]
    }] };
    const analyze = vi.fn(async () => stressed);
    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" analyze={analyze} />);
    fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: JSON.stringify(profile) } });
    fireEvent.change(screen.getByLabelText(/Settled opening liquidity JSON/), { target: { value: '[{"currency":"USD","amount":"10000","source":"statement"}]' } });
    fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: "2027-02-28" } });
    fireEvent.change(screen.getByLabelText(/Optional funding stresses JSON/), { target: { value: '[{"name":"withdrawal surge","projectedLiabilityIncreasePercent":"50","assetReceiptDelayDays":10}]' } });
    fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));

    await screen.findByText("New shortfall from 2027-01-31");
    expect(screen.getByText(/Movement evidence unavailable for this run/)).toBeTruthy();
    expect(analyze).toHaveBeenCalledWith("book", "account", expect.objectContaining({
      fundingStresses: [{ name: "withdrawal surge", projectedLiabilityIncreasePercent: "50", assetReceiptDelayDays: 10 }]
    }), expect.anything());
    expect(screen.getByText("projected liabilities +50% · receipts 10 days late")).toBeTruthy();
    expect(screen.getByText("Base reserve met")).toBeTruthy();
    expect(screen.getByText("1 liability · 0 receipts removed · 1 past horizon")).toBeTruthy();
    expect(screen.getByText(/withdrawal surge: Security 5555 is not an accepted holding/)).toBeTruthy();
    expect(screen.getByRole("table", { name: "USD funding ladder" })).toBeTruthy();
  });

  it.each([
    ["2027-01-20", "Earlier shortfall from 2027-01-10"],
    [undefined, "Short from 2027-01-10"]
  ])("reopens delayed receipts against the same currency with base date %s", async (firstShortfallDate, outcome) => {
    // USD opens at 10k. A 20k receipt moves from Jan 5 to Jan 15.
    // Payments of 15k and 35k on Jan 10 and 20 leave the same Jan and Feb closes.
    const usd = { ...result.ladders[0], firstShortfallDate };
    const eur = { ...usd, currency: "EUR", isComplete: false, closingLiquidity: null,
      firstShortfallDate: firstShortfallDate ? "2027-01-12" : null,
      firstShortfallBucketEnd: firstShortfallDate ? "2027-01-31" : null, largestShortfall: firstShortfallDate ? "5000" : null,
      buckets: [], issues: ["Missing benefit amount"] };
    const stress = { currency: "USD", isComplete: true, firstShortfallDate: "2027-01-10",
      largestShortfall: "20000", closingLiquidity: "20000", closingLiquidityChange: "0",
      newShortfall: false, receiptsRemoved: 0, receiptsPushedBeyondHorizon: 0, liabilityFlowsStressed: 0, issues: [] };
    const saved = { ...result, ladders: [eur, usd], fundingStresses: [{
      methodologyVersion: "delay-v1", definition: { name: "Delay", assetReceiptDelayDays: 10 },
      currencies: [stress, { ...stress, currency: "EUR", isComplete: false, closingLiquidity: null,
        closingLiquidityChange: null, newShortfall: null, largestShortfall: firstShortfallDate ? "15000" : null, firstShortfallDate: firstShortfallDate ? "2027-01-10" : null, issues: ["Later payments unknown"] }],
      notes: []
    }] };
    const analyze = vi.fn();
    const list = async () => [{ ...result, currencies: [] }];
    const load = async () => ({ request: { context: result.context } as never, result: saved });
    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" list={list} load={load} analyze={analyze} />);
    fireEvent.click(screen.getByRole("button", { name: "Load retained analyses" }));
    fireEvent.click(await screen.findByRole("button", { name: "Open" }));
    const table = within(await screen.findByRole("table", { name: "Funding stresses" }));
    const dollar = table.getByRole("row", { name: /USD/ });
    expect(dollar.textContent).toContain(firstShortfallDate ? "Base short from 2027-01-20" : "Base short in bucket ending 2027-01-31");
    expect(dollar.textContent).toContain(outcome);
    expect(dollar.textContent).not.toContain(firstShortfallDate ? "New shortfall" : "Earlier shortfall");
    expect(dollar.textContent).toContain("delay-v1");
    expect(within(dollar).getByText("0")).toBeTruthy();
    const euro = table.getByRole("row", { name: /EUR/ });
    expect(euro.textContent).toContain(firstShortfallDate ? "Base incomplete · known shortfall from 2027-01-12" : "Base incomplete");
    expect(euro.textContent).toContain("Base · Missing benefit amount");
    expect(euro.textContent).toContain("Stress · Later payments unknown");
    expect(within(euro).getAllByText(firstShortfallDate ? "Stress 15,000 (known only)" : "Stress Not available")).toHaveLength(firstShortfallDate ? 1 : 2);
    expect(euro.textContent).toContain(firstShortfallDate ? "Incomplete · known shortfall" : "Incomplete");
    expect(euro.textContent).not.toContain("None");
    expect(analyze).not.toHaveBeenCalled();
  });

  it("refuses malformed funding stress JSON before calling the service", async () => {
    const analyze = vi.fn(async () => result);
    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" analyze={analyze} />);
    fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: JSON.stringify(profile) } });
    fireEvent.change(screen.getByLabelText(/Settled opening liquidity JSON/), { target: { value: "[]" } });
    fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: "2027-02-28" } });
    fireEvent.change(screen.getByLabelText(/Optional funding stresses JSON/), { target: { value: "{not json" } });
    fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));

    expect(await screen.findByText("Funding stresses must be valid JSON.")).toBeTruthy();
    expect(analyze).not.toHaveBeenCalled();
  });
});

describe("FundingBreachEvidence", () => {
  const ladder = { ...result.ladders[0], firstShortfallDate: result.analysisStart };
  it("shows each retained episode and never substitutes a period close for recovery", () => {
    const first = { breachDate: "2027-01-03", worstShortfall: "1200", worstShortfallDate: "2027-01-04",
      status: "Recovered" as const, recoveryDate: "2027-01-05" };
    const second = { breachDate: "2027-01-10", worstShortfall: "25", worstShortfallDate: "2027-01-10",
      status: "Indeterminate" as const, recoveryDate: null };
    const { rerender } = render(<FundingBreachEvidence result={result} ladder={{ ...ladder,
      isComplete: false, firstShortfallDate: first.breachDate, reserveBreachEpisodes: [first, second] }} />);
    expect(screen.getAllByText(/Investigate USD shortfall/)).toHaveLength(2);
    expect(screen.getByText(/Worst known shortfall 1,200 USD on 2027-01-04/).textContent).toContain("Recovered to or above reserve on 2027-01-05");
    expect(screen.getByText(/Payments and signed asset flows through 2027-01-05/)).toBeTruthy();
    expect(screen.getByText(/Recovery indeterminate/)).toBeTruthy();
    expect(screen.queryByText(/First reported close/)).toBeNull();
    rerender(<FundingBreachEvidence result={result} ladder={{ ...ladder, firstShortfallDate: second.breachDate,
      reserveBreachEpisodes: [{ ...second, status: "Open" }] }} />);
    expect(screen.getByText(/Open at the end of the horizon/)).toBeTruthy();
  });

  it("rolls overdue obligations to start and excludes opening-day, foreign and later-period receipts", () => {
    const flow = { securityId: "bond", paymentDate: "2027-01-15", currency: "USD", interest: "-3", principal: "0", isForecast: true };
    const payment = { flowId: "prior", paymentDate: "2026-12-30", currency: "USD", basis: "Projected" as const,
      amount: "50000", discountFactor: null, presentValue: null, issue: null };
    const { container } = render(<FundingBreachEvidence ladder={ladder} result={{
      ...result, liabilities: [payment, { ...payment, currency: "EUR", flowId: "foreign" }],
      assets: [{ securityId: "bond", currency: "USD", presentValue: null, dv01: null,
        hasEmbeddedOptionality: true, isCurveDiscounted: false, issues: [], cashFlows: [
          flow, { ...flow, paymentDate: result.analysisStart }, { ...flow, currency: "EUR" },
          { ...flow, paymentDate: "2027-02-01" }
        ] }]
    }} />);
    expect(container.querySelectorAll("li")).toHaveLength(2);
    expect(container.textContent).toContain("prior · Projected · 50,000 · overdue from 2026-12-30");
    expect(container.textContent).toContain("After breach · bond · Forecast · interest -3");
    expect(container.textContent).toContain("Exercise can change");
  });

  it("does not infer recovery from rounded or unavailable balances or hypothetical income", () => {
    render(<FundingBreachEvidence result={result} ladder={{ ...ladder, isComplete: false, closingLiquidity: null,
      buckets: [{ ...ladder.buckets[0], closingLiquidity: "0", belowMinimum: true },
        { ...ladder.buckets[1], closingLiquidity: null, reinvestedClosingLiquidity: "20000" }] }} />);
    expect(screen.getByText(/Return to reserve unknown/)).toBeTruthy();
  });

  it("distinguishes legacy bucket-only evidence from a dated breach still below reserve", () => {
    const { rerender } = render(<FundingBreachEvidence result={result} ladder={result.ladders[0]} />);
    expect(screen.getByText(/Daily attribution is unavailable/)).toBeTruthy();
    rerender(<FundingBreachEvidence result={result} ladder={{ ...ladder, buckets: [ladder.buckets[0]] }} />);
    expect(screen.getByText(/No reported close at or above reserve/)).toBeTruthy();
  });
});

describe("Retained funding timeline", () => {
  const payment = { flowId: "jan", paymentDate: "2027-01-20", currency: "USD", basis: "Contractual" as const,
    amount: "50000", discountFactor: null, presentValue: null, issue: null };
  const feb = { ...payment, flowId: "feb", paymentDate: "2027-02-01", amount: "40000" };
  const receipt = { securityId: "note", paymentDate: "2027-02-15", currency: "USD", interest: "0", principal: "80000", isForecast: false };
  const saved = { ...result, liabilities: [feb, { ...feb, flowId: "foreign", currency: "EUR" }, payment],
    assets: [{ securityId: "note", currency: "USD", presentValue: null, dv01: null, hasEmbeddedOptionality: false,
      isCurveDiscounted: false, issues: [], cashFlows: [receipt, { ...receipt, paymentDate: payment.paymentDate, principal: "20000" }] }] };
  const episode = { breachDate: payment.paymentDate, worstShortfallDate: feb.paymentDate, worstShortfall: "60000",
    recoveryDate: receipt.paymentDate, status: "Recovered" as const };
  const ladder = { ...result.ladders[0], firstShortfallDate: payment.paymentDate, largestShortfall: "60000", reserveBreachEpisodes: [episode] };

  it("traces the January gap through the February low and recovery in date order", () => {
    const { container } = render(<FundingBreachEvidence ladder={ladder} result={{ ...saved,
      liabilities: [...saved.liabilities, { ...feb, flowId: "later", paymentDate: "2027-02-16" }] }} />);
    expect(container.textContent).toContain("Worst known shortfall 60,000 USD on 2027-02-01");
    expect(Array.from(container.querySelectorAll("li"), row => row.textContent)).toEqual([
      "2027-01-20 · Payment · jan · Contractual · 50,000",
      "2027-01-20 · Asset · Same day · note · Contractual · interest 0 · principal 20,000",
      "2027-02-01 · Payment · feb · Contractual · 40,000",
      "2027-02-15 · Asset · After breach · note · Contractual · interest 0 · principal 80,000"
    ]);
  });

  it("stops at an unknown payment and excludes later receipts", () => {
    const { container } = render(<FundingBreachEvidence ladder={{ ...ladder, isComplete: false,
      reserveBreachEpisodes: [{ ...episode, status: "Indeterminate", worstShortfallDate: payment.paymentDate, worstShortfall: "20000", recoveryDate: null }] }}
      result={{ ...saved, liabilities: [payment, { ...feb, amount: null }] }} />);
    expect(container.textContent).toContain("feb · Contractual · Amount unavailable");
    expect(container.textContent).not.toContain("80,000");
  });

  it("includes horizon-day payments for an open breach but nothing beyond", () => {
    const { container } = render(<FundingBreachEvidence ladder={{ ...ladder,
      reserveBreachEpisodes: [{ ...episode, status: "Open", recoveryDate: null }] }}
      result={{ ...saved, assets: [], liabilities: [payment, { ...feb, paymentDate: result.horizonEnd },
        { ...feb, flowId: "march", paymentDate: "2027-03-01" }] }} />);
    expect(container.textContent).toContain("2027-02-28 · Payment · feb");
    expect(container.textContent).not.toContain("march");
  });
});
