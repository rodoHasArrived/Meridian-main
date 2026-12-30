import { act, fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { BankBalanceReviewPanel } from "./bank-balance-review-panel";

const review = {
  accountName: "Operating cash",
  reviewDate: "2026-12-10",
  observationStatus: "Stale" as const,
  observation: { amount: "100000000000000000.012345", currency: "USD", date: "2026-12-08", source: "PlaidBalance", snapshotId: "snap-1", recordedAt: "2026-12-08T01:00:00Z" },
  statement: { amount: "100000000000000000.012344", currency: "USD", date: "2026-12-08", batchId: "batch-2", revision: 2 },
  difference: "0.000001",
  comparisonStatus: "Same-date comparison · the observation may be intraday"
};

describe("BankBalanceReviewPanel", () => {
  it("shows server-supplied amounts, stale state, and both evidence references", async () => {
    const load = vi.fn().mockResolvedValue(review);
    render(<BankBalanceReviewPanel accountId="bank-1" load={load} />);
    fireEvent.click(screen.getByRole("button", { name: "Review bank balance" }));
    expect(await screen.findByText("Balance observation · Stale")).toBeInTheDocument();
    expect(screen.getByText("100000000000000000.012345 USD")).toBeInTheDocument();
    expect(screen.getByText("100000000000000000.012344 USD")).toBeInTheDocument();
    expect(screen.getByText("0.000001 USD")).toBeInTheDocument();
    expect(screen.getByText(/Snapshot snap-1/)).toBeInTheDocument();
    expect(screen.getByText("Batch batch-2 · Revision 2")).toBeInTheDocument();
  });

  it("does not attribute a later statement review to a different selected cash read", async () => {
    const load = vi.fn().mockResolvedValue(review);
    const { rerender } = render(<BankBalanceReviewPanel accountId="bank-1" expectedSnapshotId="other" load={load} />);
    fireEvent.click(screen.getByRole("button", { name: "Review bank balance" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("could not match");
    expect(screen.queryByText(/Batch batch-2/)).not.toBeInTheDocument();
    rerender(<BankBalanceReviewPanel accountId="bank-1" expectedSnapshotId="snap-1" load={load} />);
    fireEvent.click(screen.getByRole("button", { name: "Review bank balance" }));
    expect(await screen.findByText("Batch batch-2 · Revision 2")).toBeInTheDocument();
  });

  it("drops a late response from another account and displays missing evidence", async () => {
    let complete!: (value: typeof review) => void;
    const pending = new Promise<typeof review>((resolve) => { complete = resolve; });
    const load = vi.fn().mockReturnValueOnce(pending).mockResolvedValueOnce({ ...review, observationStatus: "Missing", observation: null, difference: null });
    const { rerender } = render(<BankBalanceReviewPanel accountId="bank-1" load={load} />);
    fireEvent.click(screen.getByRole("button", { name: "Review bank balance" }));
    rerender(<BankBalanceReviewPanel accountId="bank-2" load={load} />);
    fireEvent.click(screen.getByRole("button", { name: "Review bank balance" }));
    await act(async () => complete(review));
    expect(await screen.findByText("Balance observation · Missing")).toBeInTheDocument();
    expect(screen.queryByText(/Snapshot snap-1/)).not.toBeInTheDocument();
    expect(load.mock.calls[0][1].signal.aborted).toBe(true);
  });

  it.each([
    ["2026-12-08T14:00:00Z", /Bank updated .*2026.* · Read/],
    [null, /The bank did not say when this balance was last updated · Read/]
  ])("says when the bank updated the balance, or that it did not say: %s", async (providerBalanceAt, expected) => {
    const load = vi.fn().mockResolvedValue({
      ...review,
      observationStatus: providerBalanceAt ? "Current" : "Age unknown",
      observation: { ...review.observation, providerBalanceAt, fetchedAt: "2026-12-08T15:00:00Z" }
    });
    render(<BankBalanceReviewPanel accountId="bank-1" load={load} />);
    fireEvent.click(screen.getByRole("button", { name: "Review bank balance" }));
    expect(await screen.findByText(expected)).toBeInTheDocument();
  });
});
