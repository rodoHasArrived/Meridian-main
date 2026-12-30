import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { AccountAlternativesPanel } from "./account-alternatives-panel";
import type {
  AssetLiabilityAlternativesResult, AssetLiabilityAnalysisRequest, AssetLiabilityAnalysisResult, AssetLiabilityDedicationRequest, AssetLiabilityDedicationResult
} from "@/types/asset-liability.types";

const base = {
  scope: { accountId: "account", bookId: "book" },
  runId: "base-1", analysisStart: "2026-01-01", liabilityProfileId: "synthetic", liabilityProfileVersion: "v1", liabilityProfileContentSha256: "abc",
  assets: [{ securityId: "bond-a", currency: "USD", signedOriginalFace: "1000", presentValue: "1000", dv01: "0.2", hasEmbeddedOptionality: true, isCurveDiscounted: true, issues: [] }]
} as unknown as AssetLiabilityAnalysisResult;
const measures = { fundingHeadroom: "50", settledCash: "500", surplusIncludingCash: "225", fundingRatioIncludingCash: "1.17", netDv01: "-0.18", largestNetKeyRateDv01: "0.3", durationGap: "-1", closingLiquidity: "100", firstShortfallDate: null, largestShortfall: "0" };
const evaluated: AssetLiabilityAlternativesResult = {
  runId: "alternatives-1", methodologyVersion: "alm-alternatives-v2", analysisMethodologyVersion: "alm-analysis-v5",
  scope: { tenantId: "t", companyId: "c", accountId: "account", bookId: "book", baseCurrency: "USD" }, baseRunId: "base-1", baseGeneratedAt: "2026-01-01T00:00:00Z",
  analysisStart: "2026-01-01", horizonEnd: "2030-01-01", holdingsBatchId: "batch", holdingsContentHash: "hash", liabilityProfileId: "synthetic", liabilityProfileVersion: "v1",
  liabilityProfileContentSha256: "abc", limitations: ["Alternatives are hypothetical."], generatedAt: "2026-01-01T00:00:00Z",
  alternatives: [{
    definition: { name: "Extend", trades: [] }, status: "Evaluated", isComplete: true, exercises: [], economicPositions: [], ladders: [], immunization: [], issues: [], notes: [],
    trades: [{ securityId: "bond-a", currency: "USD", faceBefore: "1000", faceAfter: "0", accruedInterest: "0", dirtyConsideration: "1000", transactionCost: "0", cashChange: "1000" }],
    currencies: [{
      currency: "USD", base: measures, alternative: { ...measures, fundingHeadroom: "-152.5", settledCash: "300", netDv01: "0.05", firstShortfallDate: "2027-01-01", largestShortfall: "152" },
      effects: [
        { measure: "FundingShortfall", direction: "Worsened", change: "152" }, { measure: "FundingHeadroom", direction: "Worsened", change: "-202.5" }, { measure: "SurplusIncludingCash", direction: "Unchanged", change: "0" },
        { measure: "ParallelRateExposure", direction: "Improved", change: "-0.13" }, { measure: "KeyRateExposure", direction: "Unavailable", change: null }
      ]
    }],
    checkChanges: [{ currency: "USD", condition: "Every interim payment funded", base: "Met", alternative: "NotMet", detail: "End-of-day liquidity first falls below the reserve on 2027-01-01." }]
  }]
};
const loadBase = () => vi.fn(async () => ({ request: {} as AssetLiabilityAnalysisRequest, result: base }));

async function openBase() {
  fireEvent.change(screen.getByLabelText("Base analysis run ID"), { target: { value: "base-1" } });
  fireEvent.click(screen.getByRole("button", { name: "Open base run" }));
  await screen.findByRole("table", { name: "Base run holdings" });
}
function add(kind: string, fields: Record<string, string>) {
  fireEvent.change(screen.getByLabelText("Change"), { target: { value: kind } });
  for (const [label, value] of Object.entries(fields)) fireEvent.change(screen.getByLabelText(label), { target: { value } });
  fireEvent.click(screen.getByRole("button", { name: "Add change" }));
}

describe("AccountAlternativesPanel", () => {
  it("groups signed changes by name and shows what improves beside what worsens", async () => {
    const evaluate = vi.fn(async (_book: string, _account: string, request: { runId?: string }) => ({ ...evaluated, runId: request.runId! }));
    render(<AccountAlternativesPanel bookId="book" accountId="account" evaluate={evaluate} loadBase={loadBase()} />);
    await openBase();
    fireEvent.change(screen.getByLabelText("Alternative name"), { target: { value: "Extend" } });
    add("Sell", { "Security ID": "bond-a", "Original face": "1000", "Assumed clean price per 100": "100" });
    add("Buy", { "Security ID": "bond-b", "Original face": "1200", "Assumed clean price per 100": "99.5", "Transaction cost": "3" });
    add("New money", { Amount: "250", "Source of the money": "Sponsor" });
    add("Call", { "Security ID": "bond-c", "Assumed exercise date": "2028-01-01" });
    fireEvent.click(screen.getByRole("button", { name: "Evaluate alternatives" }));

    const table = await screen.findByRole("table", { name: "Extend USD comparison" });
    const headroom = within(table).getByText("Funding headroom above the reserve").closest("tr")!;
    expect(headroom.textContent).toContain("50");
    expect(headroom.textContent).toContain("-152.5");
    expect(evaluate).toHaveBeenCalledWith("book", "account", expect.objectContaining({
      baseRunId: "base-1",
      alternatives: [{
        name: "Extend",
        trades: [{ securityId: "bond-a", faceChange: "-1000", cleanPricePer100: "100" }, { securityId: "bond-b", faceChange: "1200", cleanPricePer100: "99.5", transactionCost: "3" }],
        contributions: [{ currency: "USD", amount: "250", source: "Sponsor" }],
        exercises: [{ securityId: "bond-c", kind: "Call", exerciseDate: "2028-01-01" }]
      }]
    }), expect.anything());
    expect(within(table).getByText("Largest funding shortfall").closest("tr")?.textContent).toContain("Worsened");
    expect(within(table).getByText(/Net DV01/).closest("tr")?.textContent).toContain("Improved");
    expect(within(table).getByText("Largest net key-rate DV01").closest("tr")?.textContent).toContain("Not available");
    expect(within(screen.getByRole("table", { name: "Extend changed checks" })).getByText("Not met")).toBeTruthy();
  });

  it("shows why an alternative is unavailable without any measures", async () => {
    const evaluate = vi.fn(async (_book: string, _account: string, request: { runId?: string }) => ({ ...evaluated, runId: request.runId!, alternatives: [{ ...evaluated.alternatives[0], status: "Unavailable" as const, isComplete: false, currencies: [], trades: [], checkChanges: [], issues: ["Declared call dates are 2028-01-01."] }] }));
    render(<AccountAlternativesPanel bookId="book" accountId="account" evaluate={evaluate} loadBase={loadBase()} />);
    await openBase();
    add("Call", { "Security ID": "bond-a", "Assumed exercise date": "2027-01-01" });
    fireEvent.click(screen.getByRole("button", { name: "Evaluate alternatives" }));

    expect(await screen.findByText("Declared call dates are 2028-01-01.")).toBeTruthy();
    expect(screen.queryByRole("table", { name: "Extend USD comparison" })).toBeNull();
  });

  it("imports a dedicated funding proposal only when it was solved for the same liabilities", async () => {
    const proposal = { scope: evaluated.scope, runId: "p1", status: "Proposed", analysisStart: "2026-01-01", liabilityProfileContentSha256: "abc", currency: "USD", newMoney: "350", purchases: [{ securityId: "bond-b", issuer: null, face: "432.69", cost: "430", costShare: "1" }] } as unknown as AssetLiabilityDedicationResult;
    const request = { candidates: [{ securityId: "bond-b", cleanPricePer100: "99" }] } as unknown as AssetLiabilityDedicationRequest;
    const loadProposal = vi.fn().mockResolvedValueOnce({ request, result: { ...proposal, liabilityProfileContentSha256: "other" } }).mockResolvedValue({ request, result: proposal });
    render(<AccountAlternativesPanel bookId="book" accountId="account" loadBase={loadBase()} loadProposal={loadProposal} />);
    await openBase();
    fireEvent.change(screen.getByLabelText("Dedicated funding proposal ID"), { target: { value: "p1" } });
    fireEvent.click(screen.getByRole("button", { name: "Add proposal purchases" }));
    expect((await screen.findByRole("alert")).textContent).toContain("another date or liability profile");

    fireEvent.click(screen.getByRole("button", { name: "Add proposal purchases" }));
    const declared = screen.getByRole("table", { name: "Declared changes" });
    expect(await within(declared).findByText("432.69 face of bond-b at 99")).toBeTruthy();
    expect(within(declared).getByText("350 USD from Dedicated funding proposal p1")).toBeTruthy();
  });

  it("clears a reopened evaluation when a new one fails and retries under the same run identity", async () => {
    const evaluate = vi.fn().mockRejectedValue(new Error("Connection lost."));
    render(<AccountAlternativesPanel bookId="book" accountId="account" evaluate={evaluate} loadBase={loadBase()}
      list={vi.fn(async () => [{ runId: "alternatives-1", generatedAt: "2026-01-01T00:00:00Z", baseRunId: "base-1", analysisStart: "2026-01-01", alternatives: ["Extend"] }])}
      load={vi.fn(async () => ({ request: { baseRunId: "base-1", alternatives: [] }, result: evaluated }))} />);
    await openBase();
    add("Sell", { "Security ID": "bond-a", "Original face": "5", "Assumed clean price per 100": "100" });
    fireEvent.click(screen.getByRole("button", { name: "Load retained evaluations" }));
    fireEvent.click(await screen.findByRole("button", { name: "Open" }));
    await screen.findByRole("table", { name: "Extend USD comparison" });

    fireEvent.click(screen.getByRole("button", { name: "Evaluate alternatives" }));
    await screen.findByRole("alert");
    expect(screen.queryByRole("table", { name: "Extend USD comparison" })).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Evaluate alternatives" }));
    await vi.waitFor(() => expect(evaluate).toHaveBeenCalledTimes(2));
    expect(evaluate.mock.calls[1][2].runId).toBe(evaluate.mock.calls[0][2].runId);
  });

  it("rejects a non-positive face before anything is sent", async () => {
    const evaluate = vi.fn(async (_book: string, _account: string, request: { runId?: string }) => ({ ...evaluated, runId: request.runId! }));
    render(<AccountAlternativesPanel bookId="book" accountId="account" evaluate={evaluate} loadBase={loadBase()} />);
    await openBase();
    add("Sell", { "Security ID": "bond-a", "Original face": "-5", "Assumed clean price per 100": "100" });

    expect((await screen.findByRole("alert")).textContent).toContain("Face must be a positive decimal number.");
    expect(evaluate).not.toHaveBeenCalled();
  });
});

describe("Retained stress comparisons", () => {
  it("distinguishes missing stress evidence from a funded ladder", async () => {
    const sample = { methodologyVersion: "alm-funding-stress-v1", definition: { name: "Delayed", assetReceiptDelayDays: 10, defaultedSecurityIds: ["bond-c", "bond-c"] }, currency: "USD",
      baseInitialFunding: "40", alternativeInitialFunding: "0", baseRequiredFunding: "40", alternativeRequiredFunding: "0", requiredFundingChange: "-40",
      baseClosing: "1060", alternativeClosing: "1050", baseFirstShortfall: "2027-01-01", alternativeFirstShortfall: null, isComplete: true, issues: [] };
    const evaluate = vi.fn(async (_book: string, _account: string, request: { runId?: string }) => ({ ...evaluated, runId: request.runId!, alternatives: [{ ...evaluated.alternatives[0], fundingStressComparisons: [
      sample, { ...sample, definition: { name: "Incomplete" }, alternativeClosing: null, isComplete: false, issues: ["Missing ladder"] }
    ] }] }));
    render(<AccountAlternativesPanel bookId="book" accountId="account" evaluate={evaluate} loadBase={loadBase()} />);
    await openBase();
    add("Sell", { "Security ID": "bond-a", "Original face": "100", "Assumed clean price per 100": "100" });
    fireEvent.click(screen.getByRole("button", { name: "Evaluate alternatives" }));
    const table = within(await screen.findByRole("table", { name: "Extend funding stresses" }));
    expect(table.getByText("Delayed").closest("tr")?.textContent).toContain("None");
    expect(table.getByText("Incomplete").closest("tr")?.textContent).toContain("Not available");
    expect(table.getAllByText("Alternative 0")).toHaveLength(2);
    expect(table.getByText("Alternative No top-up")).toBeTruthy();
    expect(table.getByText("Incomplete").closest("tr")?.textContent).not.toContain("Base 40");
    expect(table.getByText("Missing ladder")).toBeTruthy();
    expect(table.getByText("Shortfall avoided")).toBeTruthy();
    expect(table.getByText(/receipts 10 days late.*1 security ID/)).toBeTruthy();
    expect(table.getByText("bond-c")).toBeTruthy();
    expect(table.getByText("-10")).toBeTruthy();
    expect(table.getByText("-40")).toBeTruthy();
    expect(screen.getByRole("table", { name: "Extend maximum retained funding" }).textContent).toContain("Check funding evidence for Incomplete");
  });

  it("reopens initial and full hypothetical funding under their respective headings", async () => {
    const pair = { methodologyVersion: "alm-funding-stress-v1", definition: { name: "Delayed receipts", assetReceiptDelayDays: 10 },
      currency: "USD", baseClosing: "-140.00", alternativeClosing: "-45.00", isComplete: true, issues: [],
      baseFirstShortfall: "2027-01-01", alternativeFirstShortfall: "2027-01-01",
      baseInitialFunding: "140.01", alternativeInitialFunding: "40.01",
      baseRequiredFunding: "140.01", alternativeRequiredFunding: "45.01",
      baseFullFundingDate: "2027-01-01", alternativeFullFundingDate: "2028-01-01" };
    const evaluate = vi.fn();
    const load = async () => ({ request: { baseRunId: "base-1", alternatives: [] },
      result: { ...evaluated, horizonEnd: "2028-01-01", alternatives: [{ ...evaluated.alternatives[0], fundingStressComparisons: [pair] }] } });
    render(<AccountAlternativesPanel bookId="book" accountId="account" evaluate={evaluate} load={load}
      list={async () => [{ runId: evaluated.runId, generatedAt: evaluated.generatedAt, baseRunId: "base-1", analysisStart: evaluated.analysisStart, alternatives: ["Extend"] }]} />);
    fireEvent.click(screen.getByRole("button", { name: "Load retained evaluations" }));
    fireEvent.click(await screen.findByRole("button", { name: "Open" }));
    const table = within(await screen.findByRole("table", { name: "Extend funding stresses" }));
    const row = table.getByText("Delayed receipts").closest("tr")!;
    const cell = (name: string) => {
      const header = table.getByRole("columnheader", { name }) as HTMLTableCellElement;
      return within(row.cells[header.cellIndex]);
    };
    expect(cell("Currency").getByText("USD")).toBeTruthy();
    for (const [heading, baseValue, alternativeValue] of [
      ["First shortfall", "2027-01-01", "2027-01-01"],
      ["Initial top-up", "140.01", "40.01"],
      ["Full requirement", "140.01", "45.01"],
      ["Full amount by", "2027-01-01", "2028-01-01"]
    ]) {
      const values = cell(heading);
      expect(values.getByText(`Base ${baseValue}`)).toBeTruthy();
      expect(values.getByText(`Alternative ${alternativeValue}`)).toBeTruthy();
    }
    expect(evaluate).not.toHaveBeenCalled();
  });

  it("reopens the same stress by currency without evaluating or pooling the two closes", async () => {
    const pair = { methodologyVersion: "alm-funding-stress-v1", definition: { name: "Withdrawal", projectedLiabilityAccelerationDays: 2 },
      currency: "EUR", baseClosing: "9007199254740993.20", alternativeClosing: "9007199254740993.21",
      baseFirstShortfall: "2028-03-01", alternativeFirstShortfall: "2028-02-28", isComplete: true, issues: [] };
    const evaluate = vi.fn();
    const load = vi.fn(async () => ({ request: { baseRunId: "base-1", alternatives: [] },
      result: { ...evaluated, methodologyVersion: "alm-alternatives-v3", alternatives: [{ ...evaluated.alternatives[0],
        fundingStressComparisons: [{ ...pair, baseRequiredFunding: "100", alternativeRequiredFunding: "70", baseFullFundingDate: "2028-03-10", alternativeFullFundingDate: "2028-04-01" },
          { ...pair, definition: { name: "Delay", assetReceiptDelayDays: 5 }, baseRequiredFunding: "80", alternativeRequiredFunding: "90" },
          { ...pair, currency: "USD", baseClosing: "20", alternativeClosing: "18", alternativeFirstShortfall: "2028-03-02" }]
      }] } }));
    render(<AccountAlternativesPanel bookId="book" accountId="account" evaluate={evaluate} load={load}
      list={async () => [{ runId: evaluated.runId, generatedAt: evaluated.generatedAt, baseRunId: "base-1", analysisStart: evaluated.analysisStart, alternatives: ["Extend"] }]} />);
    fireEvent.click(screen.getByRole("button", { name: "Load retained evaluations" }));
    fireEvent.click(await screen.findByRole("button", { name: "Open" }));
    const table = within(await screen.findByRole("table", { name: "Extend funding stresses" }));
    const summary = within(screen.getByRole("table", { name: "Extend maximum retained funding" }));
    const peak = within(summary.getByText("EUR").closest("tr")!);
    expect(peak.getByText("Withdrawal").parentElement?.textContent).toContain("100");
    expect(peak.getByText("Delay").parentElement?.textContent).toContain("90");
    expect(peak.getByText("-10")).toBeTruthy();
    expect(summary.getByText("USD").closest("tr")?.textContent).toContain("Check funding evidence");
    const eur = within(table.getAllByText("EUR")[0].closest("tr")!);
    expect(eur.getByText("Base Not available")).toBeTruthy();
    expect(eur.getByText("Alternative Not available")).toBeTruthy();
    expect(eur.getByText("Base 2028-03-10")).toBeTruthy();
    expect(eur.getByText("Alternative 2028-04-01")).toBeTruthy();
    expect(table.getByText("Base Date unavailable")).toBeTruthy();
    expect(eur.getByText("2 days earlier")).toBeTruthy();
    expect(eur.getByText("0.01")).toBeTruthy();
    const usd = within(table.getByText("USD").closest("tr")!);
    expect(usd.getByText("1 day later")).toBeTruthy();
    expect(usd.getByText("-2")).toBeTruthy();
    expect(evaluate).not.toHaveBeenCalled();
  });

  it("rejects an unrelated evaluation on the same account and base", async () => {
    render(<AccountAlternativesPanel bookId="book" accountId="account" evaluate={async () => evaluated} loadBase={loadBase()} />);
    await openBase();
    add("Sell", { "Security ID": "bond-a", "Original face": "100", "Assumed clean price per 100": "100" });
    fireEvent.click(screen.getByRole("button", { name: "Evaluate alternatives" }));
    expect((await screen.findByRole("alert")).textContent).toContain("run identity");
    expect(screen.queryByRole("table", { name: "Extend USD comparison" })).toBeNull();
  });

  it("refuses a retained result belonging to a different book even when run ids collide", async () => {
    const load = vi.fn(async () => ({ request: { baseRunId: "base-1", alternatives: [] },
      result: { ...evaluated, scope: { ...evaluated.scope, bookId: "other" } } }));
    render(<AccountAlternativesPanel bookId="book" accountId="account" load={load}
      list={async () => [{ runId: evaluated.runId, generatedAt: evaluated.generatedAt, baseRunId: "base-1", analysisStart: evaluated.analysisStart, alternatives: ["Extend"] }]} />);
    fireEvent.click(screen.getByRole("button", { name: "Load retained evaluations" }));
    fireEvent.click(await screen.findByRole("button", { name: "Open" }));
    expect((await screen.findByRole("alert")).textContent).toContain("different run identity");
    expect(screen.queryByRole("table", { name: "Extend USD comparison" })).toBeNull();
  });
});
