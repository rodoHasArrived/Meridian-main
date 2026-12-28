// @vitest-environment jsdom
import { render } from "@testing-library/react";
import { CouponReview, couponDifferences, summarizeCoupons, unresolvedCoupons } from "./coupon-review";

const coupon = {
  obligationKey: "b", flowType: "Coupon", dueDate: "2026-11-18", currency: "USD",
  evidenceComplete: true, status: "Reconciled", expectedAmount: "30.00",
  receivedAmount: "30", postedAmount: "30.0", remainingAmount: "0"
};
const run = { items: [coupon], asOfDate: coupon.dueDate, coverage: ["Holdings", "Projections", "Receipts", "Postings"].map(area => ({ area, isComplete: true })) };

describe("retained coupon review", () => {
  it("keeps shortfalls and excesses separate across currencies and preserves scale", () => {
    expect(summarizeCoupons([
      { ...coupon, receivedAmount: "20" }, { ...coupon, receivedAmount: "40" },
      { ...coupon, receivedAmount: "0.001", currency: "CAD" },
      { ...coupon, receivedAmount: "unknown", currency: "CAD" }
    ])).toEqual([
      ["CAD", { count: 2, short: "29.999", excess: "0", unknown: 1 }],
      ["USD", { count: 2, short: "10.00", excess: "10.00", unknown: 0 }]
    ]);
  });

  it("keeps due exceptions in stable order without changing the retained observation", () => {
    const due = { ...coupon, status: "Disputed" };
    const a = { ...due, obligationKey: "a" };
    const older = { ...due, obligationKey: "c", dueDate: "2026-10-18" };
    const items = Object.freeze([due, { ...due, flowType: "Dividend" }, a, older, { ...due, dueDate: "2026-11-19" }]);
    expect(unresolvedCoupons({ ...run, items })).toEqual([older, a, due]);
    expect(unresolvedCoupons(run)).toEqual([]);
  });

  it("does not hide conflicting or incomplete reconciliations", () => {
    for (const coverage of [[], run.coverage.slice(0, 3), [{ area: "Receipts", isComplete: false }]]) {
      expect(unresolvedCoupons({ ...run, coverage })).toEqual([coupon]);
    }
    for (const patch of [{ evidenceComplete: false }, { postedAmount: "29" }, { remainingAmount: "2" },
      { receivedAmount: "31", postedAmount: "31" }, { postedAmount: "unknown" }]) {
      expect(unresolvedCoupons({ ...run, items: [{ ...coupon, ...patch }] })).toHaveLength(1);
    }
  });

  it("retains signed excess and sub-cent values beyond safe integers", () => {
    expect(couponDifferences({ ...coupon, expectedAmount: "9007199254740993.01",
      receivedAmount: "9007199254740993.012", postedAmount: "9007199254740993" }))
      .toEqual({ collection: "-0.002", posting: "0.012", balanced: false });
    expect(couponDifferences({ ...coupon, expectedAmount: "-10", receivedAmount: "-0.25", postedAmount: "0" }))
      .toMatchObject({ collection: "-9.75", posting: "-0.25" });
  });

  it("A9/A10 queue boundary keeps collection separate from a journal reversal and reopens the prior observation", () => {
    const original = Object.freeze({ ...coupon, receivedAmount: "18", postedAmount: "18", remainingAmount: "12" });
    const view = render(<CouponReview row={original} />);
    expect(view.getByText(/Expected less received 12.00 USD · Received less posted 0 USD/)).toBeTruthy();
    view.rerender(<CouponReview row={{ ...original, postedAmount: "0" }} />);
    expect(view.getByText(/Received less posted 18 USD/)).toBeTruthy();
    view.rerender(<CouponReview row={{ ...original, expectedAmount: "28", currency: "CAD" }} />);
    expect(view.getByText(/Expected less received 10 CAD/)).toBeTruthy();
    expect(view.queryByText(/USD/)).toBeNull();
    view.rerender(<CouponReview row={original} />);
    expect(view.getByText(/Received less posted 0 USD/)).toBeTruthy();
    expect(view.getByText(/unverified/)).toBeTruthy();
    view.unmount();
  });
});
