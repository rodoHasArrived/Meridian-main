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

  it("explains a delivery refused for pence and offers no retry", async () => {
    const refused = { ...staged, currency: "GBP", status: "Conflict" as const, failureCode: "MinorCurrencyUnit" };
    render(<StatementPublicationHistory accountId="bank" service={{ list: vi.fn().mockResolvedValue([refused]), retry: vi.fn() }} />);
    fireEvent.click(screen.getByText("Load bank statement history"));
    fireEvent.click(await screen.findByText("Conflict"));
    expect(screen.getByText(/minor unit such as pence, so nothing was published/)).toBeInTheDocument();
    expect(screen.queryByText(/Another delivery claims/)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Retry publication" })).not.toBeInTheDocument();
  });

  it.each([{ ...staged, accountId: "other" }, { ...staged, counts: { ...staged.counts, received: 5 } }])(
    "withholds foreign or incomplete history", async run => {
      render(<StatementPublicationHistory accountId="bank" service={{ list: vi.fn().mockResolvedValue([run]), retry: vi.fn() }} />);
      fireEvent.click(screen.getByText("Load bank statement history"));
      expect(await screen.findByRole("alert")).toHaveTextContent("Statement history is unavailable");
      expect(screen.queryByText("Retryable")).not.toBeInTheDocument();
    });
});

describe("retained statement comparisons", () => {
  const prior = { ...staged, status: "Published" as const, receiptId: "prior", batchId: "original", closingBalance: "9007199254740993.10" };
  const later = { ...prior, revision: 2, runId: "later", receiptId: "corrected", batchId: "replacement",
    replacesBatchId: prior.batchId, profileVersion: 2, sourceDigest: "new-digest", closingBalance: "9007199254740993.01" };

  async function compare(other: StatementDelivery) {
    const records = [other, prior];
    const original = structuredClone(records);
    const retry = vi.fn();
    const view = render(<StatementPublicationHistory accountId="bank" service={{ list: vi.fn().mockResolvedValue(records), retry }} />);
    fireEvent.click(screen.getByText("Load bank statement history"));
    fireEvent.click(await screen.findByText(/Rev 1/));
    fireEvent.click(screen.getByRole("button", { name: "Compare revisions" }));
    fireEvent.click(screen.getByText(/Rev 2/));
    expect(records).toEqual(original);
    expect(retry).not.toHaveBeenCalled();
    return view;
  }

  it("compares retained metadata in revision order without overwriting either delivery", async () => {
    const { container, rerender } = await compare(later);
    const table = screen.getByRole("table", { name: "Retained statement metadata" });
    expect(table).toHaveTextContent("Prior · Rev 1Later · Rev 2");
    expect(table).toHaveTextContent("new-digest");
    expect(screen.getByText("Closing balance change · -0.09 USD")).toBeVisible();
    expect(screen.getByText(/Row differences unavailable/)).toBeVisible();
    expect((await axe(container)).violations).toEqual([]);
    rerender(<StatementPublicationHistory accountId="other" />);
    expect(screen.queryByText("new-digest")).not.toBeInTheDocument();
  });

  it.each([{ currency: "EUR" }, { statementDate: "2026-02-28" }, { status: "Conflict" as const }, { batchId: "original" }])(
    "refuses incompatible or unconfirmed deliveries %o", async change => {
      await compare({ ...later, ...change });
      expect(screen.getByText(/Incompatible statements/)).toBeVisible();
      expect(screen.queryByText(/Closing balance change/)).not.toBeInTheDocument();
    });

  it("never subtracts an absent balance from a retained amount", async () => {
    await compare({ ...later, closingBalance: null });
    expect(screen.getByText("Closing balance change · Not available")).toBeVisible();
  });
});
