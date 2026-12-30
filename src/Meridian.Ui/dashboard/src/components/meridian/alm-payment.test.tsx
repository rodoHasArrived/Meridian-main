import { fireEvent, render, screen, within } from "@testing-library/react";
import { expect, it, vi } from "vitest";
import { comparePayment, paymentEvidence } from "@/lib/alm-payment";
import type { AssetLiabilityAnalysisResult } from "@/types/asset-liability.types";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { PaymentTiming } from "./alm-payment";
import { AccountAssetLiabilityPanel } from "./account-asset-liability-panel";

const day = (n: number) => "2027-01-0" + n;
function funding(balances: string[]) {
  return { currency: "USD", minimumReserve: "10000", requiredFunding: "0", receipts: [], assumptions: "Synthetic",
    observations: balances.map((reserveRelativeBalance, index) =>
      ({ date: day(index + 1), reserveRelativeBalance, increment: "0", requiredToDate: "0" })) };
}
const run: AssetLiabilityAnalysisResult = {
  runId: "demo", methodologyVersion: "alm-analysis-v1",
  scope: { tenantId: "t", companyId: "c", accountId: "a", bookId: "b", baseCurrency: "USD" },
  context: { asOf: day(1) + "T00:00:00Z", knownAt: day(1) + "T00:00:00Z" },
  analysisStart: day(1), horizonEnd: day(7), holdingsBatchId: "batch", holdingsContentHash: "hash",
  liabilityProfileId: "p", liabilityProfileVersion: "1", liabilityProfileContentSha256: "profile",
  liabilityDiscount: null, assets: [{
    currency: "USD", securityId: "note", presentValue: null, dv01: null, isCurveDiscounted: false,
    hasEmbeddedOptionality: false, issues: [], cashFlows: [2, 4].map(n => ({ currency: "USD", securityId: "note",
      paymentDate: day(n), interest: "0", principal: n === 2 ? "50000" : "30000", isForecast: false }))
  }], liabilities: [3, 5].map(n => ({ flowId: String(n), paymentDate: day(n), amount: n === 3 ? "70000" : "20000",
    currency: "USD", basis: "Contractual", discountFactor: null, presentValue: null, issue: null })), economicPositions: [], immunization: [],
  limitations: [], issues: [], isComplete: true, generatedAt: day(1) + "T00:00:00Z",
  ladders: [{ currency: "USD", openingLiquidity: "100000", buckets: [], firstShortfallDate: null,
    firstShortfallBucketEnd: null, largestShortfall: null, closingLiquidity: "90000", liabilityFlowsBeyondHorizon: 0,
    isComplete: true, issues: [], retainedFunding: funding(["90000", "140000", "70000", "100000", "80000"]) }],
  fundingStresses: [{ definition: { name: "Late", assetReceiptDelayDays: 2 }, methodologyVersion: "v1", notes: [],
    currencies: [{ currency: "USD", isComplete: true, closingLiquidity: "90000", firstShortfallDate: null,
      largestShortfall: null, closingLiquidityChange: "0", newShortfall: false, receiptsRemoved: 0,
      receiptsPushedBeyondHorizon: 0, liabilityFlowsStressed: 0, issues: [],
      movements: [2, 3, 4, 5].map(n => {
        const receipt = n % 2 === 0;
        const value = ["50000", "-70000", "30000", "-20000"][n - 2];
        return { flowId: String(n), securityId: receipt ? "note" : null, scenario: "Late", currency: "USD",
          paymentDate: day(n), originalEffectiveDate: day(n), stressedEffectiveDate: day(receipt ? n + 2 : n),
          originalAmount: value, stressedAmount: value, basis: "Contractual", reason: receipt ? "Delay" : "Unchanged" };
      }),
      retainedFunding: funding(["90000", "90000", "20000", "70000", "50000", "80000"]) }] }]
};

// No movement on day two after delay.
run.fundingStresses![0].currencies[0].retainedFunding!.observations.splice(1, 1);

it("tests the payment in the account workflow without posting or rerunning, then clears on edits", async () => {
  const analyze = vi.fn(async () => run);
  const original = structuredClone(run);
  render(<AccountAssetLiabilityPanel bookId="b" accountId="a" asOf={day(1)} analyze={analyze} />);
  fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: JSON.stringify({
    profileId: "p", name: "Synthetic", version: "1", source: "fixture", assumptions: [], flows: []
  }) } });
  fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: day(7) } });
  fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));
  const panel = await screen.findByRole("region", { name: "USD payment timing" });
  fireEvent.change(within(panel).getByLabelText("Payment amount (USD)"), { target: { value: "60000" } });
  expect(panel).toHaveTextContent("Split scenario · 20000 USD on 2027-01-01 and 40000 USD on 2027-01-06");
  expect(panel).toHaveTextContent("Late on 2027-01-03");
  expect(panel).toHaveTextContent("0 → 40000");
  fireEvent.change(within(panel).getByLabelText("Proposed settlement (USD)"), { target: { value: day(6) } });
  expect(panel).toHaveTextContent("Maximum on 2027-01-06 across these paths · 80000 USD");
  expect(panel).not.toHaveTextContent("Split scenario");
  expect(analyze).toHaveBeenCalledTimes(1);
  expect(run).toEqual(original);
  fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: day(8) } });
  expect(panel).not.toBeInTheDocument();
});

it("floors capacity, rounds gaps up and retains sub-cent and large negative margins", () => {
  const data = structuredClone(run);
  data.fundingStresses![0].currencies[0].retainedFunding!.observations[1].reserveRelativeBalance = "19999.9999";
  const late = data.fundingStresses![0].currencies[0];
  late.movements![1].stressedAmount = "-70000.0001";
  late.movements![0].stressedAmount = "50000.0001";
  const evidence = paymentEvidence(data, "USD")!;
  const result = comparePayment(evidence, day(2), "60000")!;
  expect(result.rows[1]).toMatchObject({ breach: day(3), earliest: day(6), after: 4000001n * 10n ** 26n });
  expect(result.limit).toBe(1999999n * 10n ** 26n);
  expect(result.remainder).toBe(4000001n * 10n ** 26n);
  expect(comparePayment(evidence, day(7), "9007199254740993.01")!.rows[0].margin).toBe(-900719925466099301n * 10n ** 26n);
});

it("keeps prior funding when a proposal settles after recovery", () => {
  const data = structuredClone(run);
  const path = data.ladders[0].retainedFunding!;
  data.fundingStresses = [];
  data.liabilities.push({ ...data.liabilities[0], paymentDate: day(1), amount: "90004.999", flowId: "due" });
  data.assets[0].cashFlows![0].principal = "140004.999";
  path.requiredFunding = "5";
  path.observations[0].reserveRelativeBalance = "-4.999";
  path.observations[0].increment = "5";
  path.observations.forEach(p => { p.requiredToDate = "5"; });
  data.ladders[0].firstShortfallDate = day(1);
  const evidence = paymentEvidence(data, "USD")!;
  expect(comparePayment(evidence, day(1), "1")!.limit).toBeNull();
  expect(comparePayment(evidence, day(6), "80000")!.rows[0]).toMatchObject({ peak: 5n * 10n ** 28n,
    after: 5n * 10n ** 28n, margin: 0n, earliest: day(6), breach: null });
});

it("withholds an incomplete comparison and rejects unsupported dates and amounts", () => {
  const evidence = paymentEvidence(run, "USD")!;
  for (const input of ["", "0", "-1", "1.001", "1e2", "NaN"]) expect(comparePayment(evidence, day(1), input)).toBeNull();
  expect(comparePayment(evidence, day(8), "1")).toBeNull();
  expect(comparePayment(evidence, day(7), "80000.01")!.earliest).toBeNull();
  expect(paymentEvidence(run, "EUR")).toBeNull();
  const incomplete = structuredClone(run);
  incomplete.fundingStresses![0].currencies[0].retainedFunding!.observations.splice(1, 1);
  expect(paymentEvidence(incomplete, "USD")).toBeNull();
  for (const patch of [{ isComplete: false }, { currency: "EUR" }, { retainedFunding: null },
    { retainedFunding: { ...funding(["1"]), requiredFunding: "1" } },
    { retainedFunding: { ...funding(["1"]), minimumReserve: "0" } }]) {
    const data = structuredClone(run);
    Object.assign(data.fundingStresses![0].currencies[0], patch);
    expect(paymentEvidence(data, "USD")).toBeNull();
  }
});

it("matches an independent daily calendar enumeration for all proposed dates and whole-thousand amounts", () => {
  const evidence = paymentEvidence(run, "USD")!;
  // Closing cash in thousands before reserve, calculated from the four fixture movements.
  const paths = [[100, 150, 80, 110, 90, 90, 90], [100, 100, 30, 80, 60, 90, 90]];
  for (let start = 0; start < 7; start++) {
    for (let size = 1; size <= 101; size++) {
      const result = comparePayment(evidence, day(start + 1), String(size * 1000))!;
      const covers = (first: number, second: number, later: number) => paths.every(path =>
        path.every((cash, index) => cash - (index >= start ? first : 0) - (index >= later ? second : 0) >= 10));
      const firstDay = paths[0].findIndex((_, i) => i >= start && covers(0, size, i));
      expect(result.earliest).toBe(firstDay < 0 ? null : day(firstDay + 1));
      if (result.remainder !== null) {
        const first = Number(result.limit! / 10n ** 31n);
        expect(covers(first, size - first, firstDay)).toBe(true);
        expect(covers(first + 1, size - first - 1, firstDay)).toBe(false);
      }
    }
  }
});

it("isolates currencies and rejects a mismatched movement or stale identity", () => {
  const data = structuredClone(run);
  data.ladders.push({ ...data.ladders[0], currency: "JPY" });
  expect(paymentEvidence(data, "JPY")).toBeNull();
  expect(paymentEvidence(data, "USD")).not.toBeNull();
  data.fundingStresses![0].currencies[0].movements![0].scenario = "Other";
  expect(paymentEvidence(data, "USD")).toBeNull();
  expect(paymentEvidence({ ...run, holdingsContentHash: null }, "USD")).toBeNull();
  expect(paymentEvidence({ ...run, generatedAt: "unknown" }, "USD")).toBeNull();
});

it("formats both evidence instants in the display zone and distinguishes a missing cutoff", () => {
  const generatedAt = "2027-01-01T05:31:42.123Z";
  const knownAt = "2027-01-01T04:12:29.456Z";
  const evidence = { ...run, generatedAt, context: { ...run.context, knownAt } };
  const { rerender } = render(<PaymentTiming run={evidence} currency="USD" />);
  const inputs = screen.getByText(/Generated /);
  expect(inputs).toHaveTextContent("Generated " + formatTimestamp(generatedAt, { precision: "millisecond" }));
  expect(inputs).toHaveTextContent("Known at " + formatTimestamp(knownAt, { precision: "millisecond" }));
  expect(inputs).not.toHaveTextContent(generatedAt);
  expect(inputs).not.toHaveTextContent(knownAt);
  for (const cutoff of [null, "invalid"]) {
    rerender(<PaymentTiming run={{ ...evidence, context: { ...run.context, knownAt: cutoff } }} currency="USD" />);
    expect(inputs).toHaveTextContent("Known at " + VALUE_STATE_LABELS.unavailable);
  }
});
