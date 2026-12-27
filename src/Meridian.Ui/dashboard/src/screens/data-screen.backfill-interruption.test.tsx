import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getBackfillInterruption, resubmitInterruptedBackfill } from "@/lib/api/operations-visibility.api";
import { BackfillInterruption } from "@/screens/data-screen.backfill-interruption";
import { BackfillStorageNotice } from "@/screens/data-screen.backfill-storage";
import type { BackfillInterruptionRecovery } from "@/types/operations-visibility";

vi.mock("@/lib/api/operations-visibility.api", () => ({ getBackfillInterruption: vi.fn(), resubmitInterruptedBackfill: vi.fn() }));

const recovery = (overrides: Partial<BackfillInterruptionRecovery>): BackfillInterruptionRecovery => ({
  executionId: "job1", state: "RangesMissing", message: "The host stopped before these dates were stored.",
  ranges: [{ symbol: "SPY", from: "2024-01-17", to: "2024-01-19" }], confirmationCode: "code-1", resubmissionId: null, resubmissionStatus: null, ...overrides
});

describe("BackfillInterruption", () => {
  beforeEach(() => {
    vi.mocked(getBackfillInterruption).mockReset();
    vi.mocked(resubmitInterruptedBackfill).mockReset();
  });

  it("shows the missing dates before offering to submit exactly those", async () => {
    vi.mocked(getBackfillInterruption).mockResolvedValue(recovery({}));
    vi.mocked(resubmitInterruptedBackfill).mockResolvedValue(recovery({ state: "AlreadyResubmitted", message: "Submitted as another job.", ranges: [], confirmationCode: null, resubmissionId: "job2", resubmissionStatus: "Queued" }));
    render(<BackfillInterruption executionId="job1" />);
    expect(screen.queryByRole("button", { name: /Submit only/ })).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Show missing dates" }));
    expect(await screen.findByRole("table", { name: "Dates not stored" })).toHaveTextContent("2024-01-17");
    expect(resubmitInterruptedBackfill).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole("button", { name: "Submit only these dates (1 symbol)" }));
    expect(resubmitInterruptedBackfill).toHaveBeenCalledWith("job1", "code-1");
    expect(await screen.findByText("Job job2: Queued")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Submit only/ })).not.toBeInTheDocument();
  });

  it("offers nothing when stored coverage cannot be read", async () => {
    vi.mocked(getBackfillInterruption).mockResolvedValue(recovery({ state: "CoverageUnavailable", message: "What is missing is unknown.", ranges: [], confirmationCode: null }));
    render(<BackfillInterruption executionId="job1" />);
    await userEvent.click(screen.getByRole("button", { name: "Show missing dates" }));
    expect(await screen.findByText("What is missing is unknown.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Submit only/ })).not.toBeInTheDocument();
  });

  it("drops the reviewed dates after a refused submission", async () => {
    vi.mocked(getBackfillInterruption).mockResolvedValue(recovery({}));
    vi.mocked(resubmitInterruptedBackfill).mockRejectedValue(new Error("changed"));
    render(<BackfillInterruption executionId="job1" />);
    await userEvent.click(screen.getByRole("button", { name: "Show missing dates" }));
    await userEvent.click(await screen.findByRole("button", { name: /Submit only/ }));
    expect(await screen.findByText("The missing dates were not submitted.")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });
});

describe("BackfillStorageNotice", () => {
  const check = { freeBytes: 1, warningBelowBytes: 2, isLow: true, estimatedDaysUntilFull: null, trendSinceUtc: null, message: "1.0 GB free." };

  it("warns about low space without blocking and never reads unknown space as fine", () => {
    const { rerender } = render(<BackfillStorageNotice storage={check} />);
    expect(screen.getByRole("status")).toHaveTextContent("You can still submit");
    rerender(<BackfillStorageNotice storage={{ ...check, freeBytes: null, isLow: false, message: "Free space could not be measured." }} />);
    expect(screen.getByRole("status")).toHaveTextContent("Free space not known");
    rerender(<BackfillStorageNotice storage={{ ...check, isLow: false, message: "90 GB free." }} />);
    expect(screen.queryByRole("status")).not.toBeInTheDocument();
    expect(screen.getByText(/not estimated/)).toBeInTheDocument();
  });
});
