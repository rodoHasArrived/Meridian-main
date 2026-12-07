import { screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { BackfillQuotaPanel } from "@/screens/data-screen.backfill-quota";
import { renderWithRouter } from "@/test/render";
import type { BackfillPreviewResult, BackfillQuotaCommitment, BackfillQuotaEstimate } from "@/types";

// Synthetic fixture: 1,000 requests/day, 700 already committed to a queued job, plan needs 500.
function preview(commitment: BackfillQuotaCommitment): BackfillPreviewResult {
  const quota: BackfillQuotaEstimate = {
    expectedRequests: 500, requestsPerWindow: 100, windowSeconds: 60, observedRemainingRequests: null,
    observedAt: null, resetAt: null, backfillRequestsPerWindow: 100, backfillRemainingRequests: null,
    reservedHeadroomPercent: 0, maxConcurrentRequests: null, estimatedDurationSeconds: 600, exceedsBudget: true,
    uncertainty: "Synthetic estimate.", quotaUnit: "requests", dailyLimit: 1000, dailyBackfillAllowance: 1000,
    observedDailyRemaining: null, queuedCommitment: commitment
  };
  return { quota, approvedAlternatives: [] } as unknown as BackfillPreviewResult;
}

const committed: BackfillQuotaCommitment = {
  period: "2026-03-10", outstandingJobCount: 1, runningJobCount: 0, committedUnits: 700, unestimatedJobCount: 0,
  dailyRemainingAfterCommitments: 300, enforced: true, wouldBeRefused: true, basis: "Synthetic basis."
};

describe("Backfill quota commitments", () => {
  it("shows the allowance committed to queued jobs and warns that an enforced plan would be refused", () => {
    renderWithRouter(<BackfillQuotaPanel preview={preview(committed)} busy={false} selectAlternative={() => undefined} />);

    expect(screen.getByText("Committed to queued jobs").nextSibling).toHaveTextContent("700 requests");
    expect(screen.getByText("Daily remaining after queued jobs").nextSibling).toHaveTextContent("300 requests");
    expect(screen.getByText(/Daily allowance enforced at submission/)).toBeVisible();
    expect(screen.getByRole("alert")).toHaveTextContent("would be refused at submission");
    expect(screen.queryByText(/queue with throttling/)).not.toBeInTheDocument();
    expect(screen.getByText(/not provider-confirmed usage/)).toBeVisible();
  });

  it("labels an incomplete commitment as a lower bound and does not warn when advisory", () => {
    renderWithRouter(<BackfillQuotaPanel preview={preview({ ...committed, unestimatedJobCount: 1, enforced: false, wouldBeRefused: false })}
      busy={false} selectAlternative={() => undefined} />);

    expect(screen.getByText("Committed to queued jobs").nextSibling).toHaveTextContent("At least 700 requests");
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(screen.getByText(/queue with throttling/)).toBeVisible();
  });
});
