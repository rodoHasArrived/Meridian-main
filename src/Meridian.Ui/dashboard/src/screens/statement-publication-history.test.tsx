import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { axe } from "jest-axe";
import { describe, expect, it, vi } from "vitest";
import { type StatementDelivery } from "@/lib/api/bank-statement-publications.api";
import { StatementPublicationHistory } from "./statement-publication-history";

const staged: StatementDelivery = {
  accountId: "bank", runId: "run", statementDate: "2026-01-31", version: 2, revision: 1,
  currency: "USD", profileId: "bank-csv-v1", profileVersion: 1, sourceDigest: "digest",
  channel: "Upload", status: "Retryable",
  counts: { received: 3, accepted: 2, duplicates: 1, quarantined: 0, excluded: 0 }
};

describe("bank statement recovery", () => {
  it("requires a reason and refreshes the receipt from the same account", async () => {
    const published = { ...staged, status: "Published" as const, version: 3, receiptId: "receipt-1", batchId: "batch-1" };
    const list = vi.fn().mockResolvedValueOnce([staged]).mockResolvedValue([published]);
    const retry = vi.fn().mockResolvedValue(published);
    const { container } = render(<StatementPublicationHistory accountId="bank" service={{ list, retry }} />);
    fireEvent.click(screen.getByText("Load bank statement history"));
    fireEvent.click(await screen.findByText("Retryable"));
    const button = screen.getByRole("button", { name: "Retry publication" });
    expect(button).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Reason for retry"), { target: { value: "Restore after outage" } });
    fireEvent.click(button);
    await waitFor(() => expect(retry).toHaveBeenCalledWith(staged, "Restore after outage", expect.any(AbortSignal)));
    expect(await screen.findByText(/receipt-1/)).toBeInTheDocument();
    expect(list).toHaveBeenCalledTimes(2);
    expect(screen.queryByRole("button", { name: "Retry publication" })).not.toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it.each([{ ...staged, accountId: "other" }, { ...staged, counts: { ...staged.counts, received: 5 } }])(
    "withholds foreign or incomplete history", async run => {
      render(<StatementPublicationHistory accountId="bank" service={{ list: vi.fn().mockResolvedValue([run]), retry: vi.fn() }} />);
      fireEvent.click(screen.getByText("Load bank statement history"));
      expect(await screen.findByRole("alert")).toHaveTextContent("Statement history is unavailable");
      expect(screen.queryByText("Retryable")).not.toBeInTheDocument();
    });
});
