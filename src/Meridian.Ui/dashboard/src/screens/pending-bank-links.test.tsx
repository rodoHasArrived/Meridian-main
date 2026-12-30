import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getJson, postJson } from "@/lib/api/http-client";
import type { PendingBankLink } from "@/lib/api/pending-bank-links.api";
import type { InvestmentReview } from "@/lib/api/plaid-investments.api";
import { PendingBankLinks } from "./pending-bank-links";
import { PlaidInvestmentReviews } from "./plaid-investment-review";

vi.mock("@/lib/api/http-client", () => ({ getJson: vi.fn(), postJson: vi.fn() }));

const link: PendingBankLink = {
  itemId: "bank-01", connectionId: "operating", institution: "Local Bank",
  status: "PendingMapping", linkedAt: "2026-12-25T08:00:00Z",
  accounts: [{ accountId: "checking", name: "Deposits", mask: "9912", targetName: "Operating", targetId: "acct-01" }],
  canApprove: true, canRemove: true, canRecover: false, mappingVersion: "v1"
};
const investment: InvestmentReview = {
  itemId: "inv-01", connectionId: "custody", institution: "Local Broker", accountName: "Portfolio",
  fundAccountId: "acct-02", plaidAccountId: "external-02", version: "before", canRead: true, hasCapture: false,
  brokerStatus: "No accessible observation", rows: []
};

describe("Manage scoped bank links", () => {
  beforeEach(() => vi.resetAllMocks());

  it("loads only on request and approves the displayed mapping version", async () => {
    const user = userEvent.setup();
    vi.mocked(getJson).mockResolvedValueOnce({ items: [link], attempts: [] }).mockResolvedValue({ items: [], attempts: [] });
    const changed = vi.fn().mockResolvedValue(undefined);
    const { container } = render(<PendingBankLinks onChange={changed} />);
    expect(getJson).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: "Review pending bank links" }));
    expect(getJson).toHaveBeenCalledWith("/api/plaid/pending-links", expect.objectContaining({
      allowDevelopmentFallback: false, requireCompleteResponse: true
    }));
    expect(await screen.findByRole("table", { name: /Local Bank/ })).toHaveTextContent("Operating");
    expect((await axe(container)).violations).toEqual([]);
    await user.click(screen.getByRole("button", { name: "Approve mapping" }));
    expect(postJson).toHaveBeenCalledWith("/api/plaid/items/bank-01/approve-mapping?mappingVersion=v1", {});
    expect(await screen.findByText(/No pending bank links/)).toBeInTheDocument();
    expect(changed).toHaveBeenCalledOnce();
  });

  it("requires the original item and prevents a repeat when the provider outcome is uncertain", async () => {
    const user = userEvent.setup();
    vi.mocked(getJson).mockResolvedValueOnce({ items: [link], attempts: [] }).mockResolvedValue({
      items: [{ ...link, status: "RemovalUncertain", canRemove: false, canApprove: false }],
      attempts: [{ connectionId: "savings", attemptId: "interrupted", startedAt: link.linkedAt }]
    });
    vi.mocked(postJson).mockRejectedValue(new Error("private details"));
    render(<PendingBankLinks onChange={vi.fn()} />);
    await user.click(screen.getByRole("button", { name: "Review pending bank links" }));
    await user.click(await screen.findByRole("button", { name: "Remove pending link" }));
    const confirm = screen.getByRole("button", { name: "Revoke and remove" });
    const input = screen.getByLabelText("Type the item ID to confirm removal");
    await user.type(input, "bank-0");
    expect(confirm).toBeDisabled();
    expect(postJson).not.toHaveBeenCalled();
    await user.type(input, "1");
    await user.click(confirm);
    expect(postJson).toHaveBeenCalledWith("/api/plaid/items/bank-01/remove-pending",
      { confirmItemId: "bank-01", linkedAt: link.linkedAt });
    expect(await screen.findByText(/Removal is unconfirmed/)).toBeInTheDocument();
    expect(screen.getByText("interrupted")).toBeInTheDocument();
    expect(screen.queryByText(/private details/)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Remove pending link" })).not.toBeInTheDocument();
  });

  it("supports recovery and discards stale rows on failed reload", async () => {
    const user = userEvent.setup();
    vi.mocked(getJson).mockResolvedValueOnce({ items: [{ ...link, status: "ExchangeIncomplete", canRecover: true, canApprove: false }],
      attempts: [] }).mockRejectedValue(new Error("offline"));
    render(<PendingBankLinks onChange={vi.fn()} />);
    await user.click(screen.getByRole("button", { name: "Review pending bank links" }));
    await user.click(await screen.findByRole("button", { name: "Verify with Plaid" }));
    expect(postJson).toHaveBeenCalledWith("/api/plaid/items/bank-01/recover-pending", {});
    expect(await screen.findByRole("alert")).toHaveTextContent("Cannot read");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("asks for each read, displays separate quantities and unknown currency, then confirms clearing", async () => {
    const user = userEvent.setup();
    vi.mocked(getJson).mockResolvedValueOnce([investment]).mockResolvedValueOnce([{
      ...investment, version: "after", readAt: link.linkedAt, hasCapture: true, broker: "Broker",
      brokerStatus: "Stale broker observation", rows: [{
        classification: "Currency not reported", plaid: { securityId: "AAA-id", symbol: "AAA", quantity: "0" },
        brokerSymbol: "AAA", brokerQuantity: "0.00000001", brokerCurrency: "CAD"
      }]
    }]).mockResolvedValue([investment]);
    const { container } = render(<PlaidInvestmentReviews onChange={vi.fn()} />);
    await user.click(screen.getByRole("button", { name: "Review investment holdings" }));
    await user.click(await screen.findByRole("button", { name: "Review access" }));
    expect(screen.getByRole("button", { name: "Read and retain holdings" })).toBeDisabled();
    expect(postJson).not.toHaveBeenCalled();
    await user.click(screen.getByRole("checkbox", { name: /consent/ }));
    await user.click(screen.getByRole("button", { name: "Read and retain holdings" }));
    expect(postJson).toHaveBeenCalledWith("/api/plaid/items/inv-01/investment-review", { confirm: true, version: "before" });
    const table = await screen.findByRole("table", { name: "Portfolio holdings comparison" });
    expect(within(table).getByText("0.00000001")).toBeInTheDocument();
    expect(table).toHaveTextContent("Currency unknown");
    expect(table).not.toHaveTextContent("USD");
    expect(screen.getByText("Stale broker observation")).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
    await user.click(screen.getByRole("button", { name: "Clear investment mapping" }));
    expect(screen.getByRole("button", { name: "Clear mapping" })).toBeDisabled();
    await user.click(screen.getByRole("checkbox"));
    await user.click(screen.getByRole("button", { name: "Clear mapping" }));
    expect(postJson).toHaveBeenLastCalledWith("/api/plaid/items/inv-01/forget-investment-review",
      { confirm: true, version: "after" });
    await waitFor(() => expect(screen.queryByRole("table")).not.toBeInTheDocument());
  });
});
