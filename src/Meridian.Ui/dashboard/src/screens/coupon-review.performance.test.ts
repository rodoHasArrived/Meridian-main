// @vitest-environment node
import { unresolvedCoupons } from "./coupon-review";

it.runIf(process.env.MERIDIAN_COUPON_BENCH === "1")("AC-P1 retained array scan and ordering", () => {
  for (const size of [1000, 10000]) {
    const items = Array.from({ length: size }, (_, i) => ({
      obligationKey: String(size - i).padStart(6, "0"), dueDate: "2026-11-18",
      currency: "USD", status: i % 2 ? "Reconciled" : "Due", evidenceComplete: true,
      expectedAmount: "30", receivedAmount: i % 2 ? "30" : "0",
      postedAmount: i % 2 ? "30" : "0", remainingAmount: i % 2 ? "0" : "30", flowType: "Coupon"
    }));
    const run = { items, asOfDate: "2026-11-18", coverage: ["Holdings", "Projections", "Receipts", "Postings"].map(area => ({ area, isComplete: true })) };
    const expected = items.filter((_, i) => i % 2 === 0).reverse().map(item => item.obligationKey);
    const times: number[] = [];
    for (let i = 0; i <= 20; i++) {
      const start = performance.now();
      const rows = unresolvedCoupons(run);
      times.push(performance.now() - start);
      expect(rows.map(row => row.obligationKey)).toEqual(expected);
      for (const page of [25, 100]) {
        for (const offset of [0, expected.length - page]) {
          expect(rows.slice(offset, offset + page).map(row => row.obligationKey)).toEqual(expected.slice(offset, offset + page));
        }
      }
    }
    const first = times.shift();
    times.sort((a, b) => a - b);
    console.log({ size, first, medianMs: (times[9] + times[10]) / 2, p95Ms: times[18], maxRSSKiB: process.resourceUsage().maxRSS });
  }
}, 30000);
