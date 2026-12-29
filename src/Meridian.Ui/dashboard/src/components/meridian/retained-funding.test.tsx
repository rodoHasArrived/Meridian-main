import { fireEvent, render, screen, within } from "@testing-library/react";
import { expect, it } from "vitest";
import type { AlmCurrencyLadder } from "@/types/asset-liability.types";
import { RetainedFunding } from "./retained-funding";

const ladder: AlmCurrencyLadder = {
  currency: "USD", openingLiquidity: "5", buckets: [], firstShortfallBucketEnd: "2027-01-31",
  largestShortfall: "7", closingLiquidity: "11", liabilityFlowsBeyondHorizon: 0, isComplete: true, issues: [],
  retainedFunding: {
    currency: "USD", minimumReserve: "10", requiredFunding: "7", assumptions: "No repayment through the horizon.",
    observations: [
      { date: "2027-01-01", reserveRelativeBalance: "-5", increment: "5", requiredToDate: "5" },
      { date: "2027-01-02", reserveRelativeBalance: "3", increment: "0", requiredToDate: "5" },
      { date: "2027-01-03", reserveRelativeBalance: "-7", increment: "2", requiredToDate: "7" }
    ],
    receipts: [{ paymentDate: "2027-01-02", securityId: "bond-a", isForecast: false, amount: "8",
      requiredWithoutReceipt: "15", additionalRequirement: "8" }]
  }
};

it("shows increments, the retained balance and isolated receipt dependence", async () => {
  render(<RetainedFunding row={ladder} scenario="Base" />);
  fireEvent.click(screen.getByText("Base · USD retained funding · 7 required"));
  const path = within(await screen.findByRole("table", { name: "Base · USD retained funding" }));
  expect(path.getByText("2027-01-03").closest("tr")?.textContent).toContain("-727");
  expect(screen.getByText("bond-a").closest("tr")?.textContent).toContain("15");
  expect(screen.getByText(/No repayment through the horizon/)).toBeTruthy();
});

it("withholds mismatched or incomplete funding evidence", () => {
  const { rerender } = render(<RetainedFunding row={{ ...ladder, currency: "EUR" }} scenario="Base" />);
  expect(screen.queryByText(/retained funding/)).toBeNull();
  rerender(<RetainedFunding row={{ ...ladder, isComplete: false }} scenario="Base" />);
  expect(screen.queryByText(/retained funding/)).toBeNull();
});
