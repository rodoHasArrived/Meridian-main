// @vitest-environment node
import { describe, expect, it } from "vitest";
import { resolveDevFixture } from "@/lib/dev-fixtures";
import { CASH_LADDER_SOURCE_ORDER } from "@/screens/cash-ladder-screen.view-model";
import type { ClosePeriodPlan } from "@/types";
import type { PortfolioCashLadder } from "@/types/portfolio-cash-ladder.types";

const route = "/api/portfolio/cash-ladder";

describe("cash ladder dev fixture", () => {
  it("carries opening cash through contiguous buckets to a figure its contributions explain", () => {
    const ladder = resolveDevFixture<PortfolioCashLadder>(route)!;
    let cash = ladder.openingCash;
    let covered = 0;
    ladder.buckets.forEach((bucket, index) => {
      const rows = ladder.contributions.filter((row) => row.dueDate >= bucket.bucketStart && row.dueDate <= bucket.bucketEnd);
      covered += rows.length;
      cash += rows.reduce((total, row) => total + row.baseAmount, 0);
      expect(bucket.cumulativeCash).toBe(cash);
      expect(bucket.inflows + bucket.outflows).toBe(bucket.netFlow);
      expect(bucket.sources.reduce((total, source) => total + source.amount, 0)).toBe(bucket.netFlow);
      if (index > 0) {
        expect(Date.parse(bucket.bucketStart) - Date.parse(ladder.buckets[index - 1].bucketEnd)).toBe(86_400_000);
      }
    });
    expect(covered).toBe(ladder.contributions.length);
    expect(ladder.contributions.every((row) => (CASH_LADDER_SOURCE_ORDER as readonly string[]).includes(row.sourceLane))).toBe(true);
  });

  it("states the liquidity trough and breach its daily flows produce", () => {
    const ladder = resolveDevFixture<PortfolioCashLadder>(route)!;
    let cash = ladder.openingCash;
    const days = [...ladder.contributions].sort((a, b) => a.dueDate.localeCompare(b.dueDate))
      .map((row) => ({ date: row.dueDate, cash: (cash += row.baseAmount) }));
    const trough = days.reduce((low, day) => (day.cash < low.cash ? day : low));
    const breach = days.findIndex((day) => day.cash < ladder.minimumCashThreshold);

    expect(ladder.liquidity).toMatchObject({
      minimumCash: String(trough.cash),
      minimumCashDate: trough.date,
      additionalFundingRequired: String(ladder.minimumCashThreshold - trough.cash),
      firstBreachDate: days[breach].date,
      firstRecoveryDate: days.slice(breach).find((day) => day.cash >= ladder.minimumCashThreshold)?.date
    });
    expect(ladder.buckets.some((bucket) => bucket.breachesMinimumBalance)).toBe(true);
  });

  it("answers only the query the sample was built for", () => {
    expect(resolveDevFixture(`${route}?scenario=base`)).toBeDefined();
    expect(resolveDevFixture(`${route}?scenario=rates-up-100`)).toBeUndefined();
    expect(resolveDevFixture(`${route}?minimumCash=5`)).toBeUndefined();
    expect(resolveDevFixture(`${route}?fundAccountId=account-1`)).toBeUndefined();
  });
});

describe("close period plan dev fixture", () => {
  const plans = "/api/ledger/close-management/period-plan";

  it("answers the sample workflow by id and leaves other workflows unsupported", () => {
    const workflowId = "79f1f386-0bb1-4aef-9a85-fb9d6de8e1f6";
    expect(resolveDevFixture<ClosePeriodPlan>(`${plans}/${workflowId}`)?.workflowId).toBe(workflowId);
    expect(resolveDevFixture(`${plans}/00000000-0000-0000-0000-000000000001`)).toBeUndefined();
  });
});
