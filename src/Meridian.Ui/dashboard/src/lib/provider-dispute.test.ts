// @vitest-environment node
import { describeProviderDispute, providerDisputeBadge } from "./provider-dispute";
import type { ProviderDispute } from "@/lib/api/execution-workflows.api";

const dispute: ProviderDispute = {
  symbol: "SPY", field: "Price", provider1: "alpaca", provider2: "polygon", magnitudeBasisPoints: 125.5, tolerancePercent: 0.5,
  assetClass: "Equity", observedAt: "2026-12-01T15:29:57Z", asOf: "2026-12-01T15:30:00Z", windowSeconds: 60, disagreementCount: 1
};

it("labels the blotter cell with the magnitude", () => {
  expect(providerDisputeBadge(dispute)).toBe("Disputed · 125.5 bps");
});

it("describes the pair, field, tolerance and time, and says the order was not held", () => {
  const text = describeProviderDispute(dispute);
  expect(text).toContain("alpaca and polygon disagreed on the trade price by 125.5 bps");
  expect(text).toContain("(Equity tolerance 0.5%)");
  expect(text).toContain("15:29:57");
  expect(text).toContain("the order was not held");
  expect(text).not.toContain("disagreements in the prior");
});

it("mentions repeated disagreements and falls back safely on unknown values", () => {
  const text = describeProviderDispute({ ...dispute, field: "AskPrice", assetClass: null, disagreementCount: 3,
    magnitudeBasisPoints: Number.NaN, observedAt: "not a time" });
  expect(text).toContain("on the ask by an unknown amount (tolerance 0.5%) at an unknown time; 3 disagreements in the prior 60s.");
});
