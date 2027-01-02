import { expect, it } from "vitest";
import { liabilityControls } from "./alm-liability-controls";
import type { AlmCurrencyLadder, AlmLiabilityCashFlow } from "@/types/asset-liability.types";

const payment: AlmLiabilityCashFlow = { flowId: "a", category: "fee", currency: "USD", basis: "Contractual",
  paymentDate: "2026-12-31", amount: "50000" };
const feb = { ...payment, flowId: "b", amount: "40000", paymentDate: "2027-02-28" };
const bucket = { start: "2027-01-01", end: "2027-01-31", knownLiabilityPayments: "50000.00", unavailableLiabilityFlows: 0,
  assetContractualReceipts: "20000", assetForecastReceipts: "0", netFlow: "-30000", closingLiquidity: "-20000", belowMinimum: true };
const ladder: AlmCurrencyLadder = { currency: "USD", openingLiquidity: "10000", liabilityFlowsBeyondHorizon: 0,
  isComplete: true, issues: [], firstShortfallBucketEnd: bucket.end, largestShortfall: "20000", closingLiquidity: "20000",
  buckets: [bucket, { ...bucket, start: "2027-02-01", end: feb.paymentDate, knownLiabilityPayments: "40000",
    assetContractualReceipts: "80000", netFlow: "40000", closingLiquidity: "20000", belowMinimum: false }] };
const run = { analysisStart: bucket.start, horizonEnd: feb.paymentDate, ladders: [ladder] };

it("counts arrears at start and includes the horizon without sorting the source in place", () => {
  const flows = [feb, payment];
  const result = liabilityControls(flows, run);
  expect(result?.issues).toEqual([]);
  expect(result?.rows[0].included).toEqual({ count: 2, known: "90000", missing: 0 });
  expect(flows[0]).toBe(feb);
});

it("flags both periods for a shifted payment despite equal lifetime amounts", () => {
  expect(liabilityControls([payment, { ...feb, paymentDate: bucket.end }], run)?.issues).toEqual([
    expect.stringContaining(bucket.end), expect.stringContaining(feb.paymentDate)
  ]);
});

it("separates beyond-horizon unknown projections from known amounts", () => {
  const later = { ...feb, flowId: "c", paymentDate: "2027-03-01", basis: "Projected" as const, amount: null };
  const result = liabilityControls([payment, feb, later], run);
  expect(result?.rows[1].later).toEqual({ count: 1, missing: 1, known: null });
  expect(result?.issues).toEqual([expect.stringContaining("after the horizon")]);
});

it("keeps native units and full precision on import", () => {
  const rows = liabilityControls([{ ...payment, amount: "9007199254740993" }, { ...feb, amount: "0.0000000000000000000000000001" },
    { ...feb, currency: "EUR", flowId: "c", amount: "35000" }])?.rows;
  expect(rows?.map(r => r.all.known)).toEqual(["9007199254740993.0000000000000000000000000001", "35000"]);
});

it("checks missing counts even if all known amounts agree", () => {
  expect(liabilityControls([payment, feb, { ...feb, flowId: "c", amount: null }], run)?.issues).toHaveLength(1);
});

it.each([[], [ladder, ladder], [{ ...ladder, buckets: [bucket, { ...ladder.buckets[1], start: "2027-02-02" }] }]])(
  "refuses missing, ambiguous or discontinuous periods %#", (...ladders) => {
    expect(liabilityControls([payment, feb], { ...run, ladders })?.issues).toHaveLength(1);
  });

it.each([[], [payment, payment], [{ ...payment, amount: 1 }], [{ ...payment, amount: "-1" }],
  [{ ...payment, paymentDate: "2027-02-29" }]])("withholds invalid controls %#", (...flows) => {
  expect(liabilityControls(flows)).toBeNull();
});

it.each([
  ["USD", "1.005", "0", "1.01"], ["USD", "0.004", "0.004", "0.01"],
  ["JPY", "0.5", "0", "1"], ["KWD", "0.0005", "0", "0.001"]
])("rounds the %s aggregate once (%s plus %s)", (currency, first, second, expected) => {
  const rows = [{ ...payment, currency, amount: first }, { ...feb, currency, amount: second, paymentDate: bucket.end }];
  const snapshot = { ...run, horizonEnd: bucket.end, ladders: [{ ...ladder, currency,
    buckets: [{ ...bucket, knownLiabilityPayments: expected }] }] };
  expect(liabilityControls(rows, snapshot)?.issues).toEqual([]);
});

it("keeps an entirely unknown period incomplete even with zero known payments", () => {
  const result = liabilityControls([{ ...payment, amount: null }], { ...run, horizonEnd: bucket.end,
    ladders: [{ ...ladder, buckets: [{ ...bucket, knownLiabilityPayments: "0", unavailableLiabilityFlows: 1 }] }] });
  expect(result?.issues).toEqual([]);
  expect(result?.rows[0].all).toEqual({ count: 1, known: null, missing: 1 });
});
