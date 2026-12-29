import type { PortfolioCashLadder, PortfolioCashLadderContribution } from "@/types/portfolio-cash-ladder.types";
import { PORTFOLIO_API_ENDPOINTS } from "../workstation-endpoints";
import { apiRoutePattern, readFixtureSearchParams, type DynamicFixturePattern } from "./fixture-resolver";

// One synthetic portfolio-wide base projection for layout and state review. The shape is the
// shared PortfolioCashLadderDto contract. Every bucket is summed from the contributions below, so
// the chart, table and liquidity panel cannot disagree. It is not evidence of a projection run.

const asOfDate = "2026-04-28";
const horizonDays = 90;
const bucketDays = 7;
const openingCash = 420_000;
const minimumCashThreshold = 150_000;
const dayMilliseconds = 86_400_000;

function addDays(date: string, days: number): string {
  return new Date(Date.parse(`${date}T00:00:00Z`) + days * dayMilliseconds).toISOString().slice(0, 10);
}

function contribution(
  row: Pick<PortfolioCashLadderContribution, "securityId" | "displayName" | "assetClass" | "flowType" | "sourceLane" | "dueDate" | "amount"> &
    Partial<PortfolioCashLadderContribution>
): PortfolioCashLadderContribution {
  return {
    projectionRunId: null,
    projectionEngineVersion: null,
    termsVersionId: null,
    termsHash: null,
    sourceDomain: "Sample fixture",
    sourceEntityId: null,
    currency: "USD",
    baseAmount: row.amount,
    scenarioAdjustment: null,
    ...row
  };
}

const contributions: PortfolioCashLadderContribution[] = [
  contribution({ securityId: "sample-note-a", displayName: "Sample Note A 4.80% 2028", assetClass: "Bond", flowType: "Coupon", sourceLane: "Coupons & interest", dueDate: "2026-05-15", amount: 24_000 }),
  contribution({ securityId: "sample-fund-fee", displayName: "Sample administration fee", assetClass: "Fund", flowType: "Fee", sourceLane: "Fees", dueDate: "2026-05-29", amount: -12_500 }),
  contribution({ securityId: "sample-redemption", displayName: "Sample investor redemption", assetClass: "Fund", flowType: "Redemption", sourceLane: "Capital activity", dueDate: "2026-06-10", amount: -310_000 }),
  contribution({ securityId: "sample-equity", displayName: "Sample equity dividend", assetClass: "Equity", flowType: "Dividend", sourceLane: "Dividends & distributions", dueDate: "2026-06-18", amount: 8_600 }),
  contribution({ securityId: "sample-bill", displayName: "Sample Bill 2026-06-30", assetClass: "TreasuryBill", flowType: "Maturity", sourceLane: "Maturities & principal", dueDate: "2026-06-30", amount: 250_000 }),
  contribution({ securityId: "sample-note-b", displayName: "Sample Note B 5.10% 2030", assetClass: "Bond", flowType: "Coupon", sourceLane: "Coupons & interest", dueDate: "2026-07-15", amount: 38_250 })
];

function sum(rows: PortfolioCashLadderContribution[]): number {
  return rows.reduce((total, row) => total + row.baseAmount, 0);
}

function buildBuckets(): PortfolioCashLadder["buckets"] {
  const horizonEnd = addDays(asOfDate, horizonDays);
  const buckets: PortfolioCashLadder["buckets"] = [];
  let cash = openingCash;
  for (let start = asOfDate; start <= horizonEnd; start = addDays(start, bucketDays)) {
    const last = addDays(start, bucketDays - 1);
    const end = last < horizonEnd ? last : horizonEnd;
    const rows = contributions.filter((row) => row.dueDate >= start && row.dueDate <= end);
    // At most one flow falls in a bucket, so the closing balance is also its daily minimum.
    cash += sum(rows);
    buckets.push({
      bucketStart: start,
      bucketEnd: end,
      label: `${start} to ${end}`,
      inflows: sum(rows.filter((row) => row.baseAmount > 0)),
      outflows: sum(rows.filter((row) => row.baseAmount < 0)),
      netFlow: sum(rows),
      cumulativeCash: cash,
      breachesMinimumBalance: cash < minimumCashThreshold || (buckets.at(-1)?.cumulativeCash ?? openingCash) < minimumCashThreshold,
      sources: rows.map((row) => ({ source: row.sourceLane, amount: row.baseAmount, flowCount: 1 }))
    });
  }
  return buckets;
}

const liquidity = {
  minimumCash: "121500",
  minimumCashDate: "2026-06-10",
  minimumAtOpening: false,
  additionalFundingRequired: "28500"
};

export const fixturePortfolioCashLadder: PortfolioCashLadder = {
  engineVersion: "sample-fixture",
  asOfDate,
  horizonDays,
  baseCurrency: "USD",
  scenarioId: "base",
  openingCash,
  minimumCashThreshold,
  buckets: buildBuckets(),
  contributions,
  // Only the scenario this sample answers is offered; stress scenarios need the projection engine.
  availableScenarios: [
    {
      scenarioId: "base",
      displayName: "Base projection",
      description: "Synthetic sample flows with no stress applied.",
      modeledEffects: ["Sample flows exactly as listed."],
      assumptions: ["All sample amounts are in USD."]
    }
  ],
  assumptions: ["Synthetic fixture values for layout review; no projection engine ran."],
  warnings: [],
  generatedAt: "2026-04-28T18:15:00Z",
  securitiesEvaluated: contributions.length,
  securitiesWithFlows: contributions.length,
  isDecisionReady: true,
  blockingReasons: [],
  blocker: null,
  liquidity: { ...liquidity, firstBreachDate: "2026-06-10", firstRecoveryDate: "2026-06-30" },
  liquidityEpisodes: [
    { ...liquidity, startDate: "2026-06-10", startsAtOpening: false, recoveryDate: "2026-06-30" }
  ]
};

export const cashLadderFixturePatterns: DynamicFixturePattern[] = [
  {
    pattern: apiRoutePattern(PORTFOLIO_API_ENDPOINTS.cashLadder),
    resolve: (_cleanPath, path) => {
      // An account, scenario or threshold the sample was not built for stays unsupported rather
      // than being answered with figures that ignore the request.
      const query = readFixtureSearchParams(path);
      const supported = [...query].every(([name, value]) =>
        (name === "scenario" && value === "base") || (name === "horizonDays" && value === String(horizonDays)));
      return supported ? fixturePortfolioCashLadder : undefined;
    }
  }
];
