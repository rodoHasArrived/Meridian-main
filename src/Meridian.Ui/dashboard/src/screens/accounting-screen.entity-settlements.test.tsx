import { fireEvent, screen, waitFor } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { renderWithRouter } from "@/test/render";
import { getEntityOperation, postEntityOperation } from "@/lib/api/entity-operations.api";
import type { EntityOperationScope } from "@/types/entity-operations";
import type { IntercompanyBalanceConfirmation } from "@/types/intercompany-confirmations";
import type { IntercompanySettlementInstruction } from "@/types/intercompany-settlements";
import { EntitySettlements } from "./accounting-screen.entity-settlements";

vi.mock("@/lib/api/entity-operations.api", async () => ({ ...await vi.importActual<typeof import("@/lib/api/entity-operations.api")>("@/lib/api/entity-operations.api"), getEntityOperation: vi.fn(), postEntityOperation: vi.fn() }));

const book = { ledgerBookId: "lender-book", fundProfileId: "lender-fund", fundStructureNodeId: "lender", fundStructureNodeKind: "Entity", displayName: "Lender book", baseCurrency: "USD", createdAt: "2026-01-01", updatedAt: "2026-01-01", accountingBasis: "Primary" as const, accountingPolicyId: "primary", accountingPolicyVersion: "v1" };
const scope: EntityOperationScope = { book, books: [book], capabilities: { canManageAgreements: false, canManageLedger: true, canManageLifecycle: false, canViewLedger: true }, graph: null };
const side = (bookId: string, amount: string) => ({ entityId: bookId.replace("-book", ""), ledgerBookId: bookId, transactionCurrency: "USD", transactionSignedBalance: amount, functionalCurrency: "USD", functionalSignedBalance: amount, scheduleContentHash: "hash", journalEntryIds: ["journal-1"] });
const confirmed: IntercompanyBalanceConfirmation = {
  confirmationId: "confirmation-1", tenantId: "tenant-a", companyId: "company-a", accountingArrangementId: "loan-profile", intercompanyAgreementId: "loan-agreement",
  asOf: "2026-06-30", version: 3, status: "Confirmed", partyOne: side("lender-book", "1000000.00"), partyTwo: side("borrower-book", "-1000000.00"),
  netTransactionBalance: "0.00", balanceDigest: "digest-1", events: []
};
const instruction = (status: IntercompanySettlementInstruction["status"], version = 1): IntercompanySettlementInstruction => ({
  instructionId: "settlement-1", tenantId: "tenant-a", companyId: "company-a", accountingArrangementId: "loan-profile", intercompanyAgreementId: "loan-agreement",
  confirmationId: "confirmation-1", confirmationVersion: 3, confirmationBalanceDigest: "digest-1", asOf: "2026-06-30", settlementDate: "2026-07-03",
  currency: "USD", amount: "400000.00", confirmedAmount: "1000000.00", version, status,
  partyOne: { entityId: "lender", ledgerBookId: "lender-book", role: "Receivable", confirmedSignedBalance: "1000000.00", confirmedSideDigest: "one", offsetAccountNodeId: "a-cash" },
  partyTwo: { entityId: "borrower", ledgerBookId: "borrower-book", role: "Payable", confirmedSignedBalance: "-1000000.00", confirmedSideDigest: "two", offsetAccountNodeId: "b-cash" },
  events: [{ eventId: "e-1", requestId: "r-1", action: "Propose", party: null, actor: "treasury", recordedAt: "2026-07-02T09:00:00Z", reason: null }]
});

let current: IntercompanySettlementInstruction[] = [];

beforeEach(() => {
  vi.clearAllMocks();
  current = [];
  vi.mocked(getEntityOperation).mockImplementation(async () => current);
});

describe("Settlement of confirmed balances", () => {
  it("proposes an exact decimal amount against the confirmed version and digest", async () => {
    vi.mocked(postEntityOperation).mockImplementation(async () => { current = [instruction("Proposed")]; return current[0]; });
    const { container } = renderWithRouter(<EntitySettlements scope={scope} confirmations={[confirmed]} onChanged={() => {}} />);
    expect(await screen.findByText("No settlement has been proposed for this accounting profile.")).toBeVisible();
    expect(vi.mocked(getEntityOperation).mock.calls[0][0]).toBe("/api/ledger/intercompany/settlements?accountingArrangementId=loan-profile");

    fireEvent.change(screen.getByLabelText("Settlement amount"), { target: { value: "400000.00" } });
    expect(screen.getByRole("button", { name: "Propose settlement" })).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Party one offset account node"), { target: { value: "a-cash" } });
    fireEvent.click(screen.getByRole("button", { name: "Propose settlement" }));

    await waitFor(() => expect(postEntityOperation).toHaveBeenCalledWith("/api/ledger/intercompany/settlements", expect.objectContaining({
      confirmationId: "confirmation-1", expectedConfirmationVersion: 3, expectedBalanceDigest: "digest-1", amount: "400000.00", currency: "USD",
      settlementDate: "2026-06-30", partyOneOffsetAccountNodeId: "a-cash", partyTwoOffsetAccountNodeId: null, requestId: expect.any(String)
    }), expect.any(Object)));
    expect(await screen.findByText("400000.00 USD of 1000000.00")).toBeVisible();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("approves only this book's side at the version shown and reports the drafts without posting", async () => {
    current = [instruction("ApprovedByPartyTwo", 2)];
    vi.mocked(postEntityOperation).mockImplementation(async () => {
      current = [instruction("Approved", 3)];
      return { instruction: current[0], drafts: { instructionId: "settlement-1", skipped: [], drafts: [{ party: "PartyOne", ledgerBookId: "lender-book", journalEntryId: "journal-9", alreadyRetained: false }] } };
    });
    renderWithRouter(<EntitySettlements scope={scope} confirmations={[confirmed]} onChanged={() => {}} />);

    fireEvent.click(await screen.findByRole("button", { name: "Approve this book's side" }));

    await waitFor(() => expect(postEntityOperation).toHaveBeenCalledWith("/api/ledger/intercompany/settlements/settlement-1/actions",
      expect.objectContaining({ action: "Approve", party: "PartyOne", expectedVersion: 2 }), expect.any(Object)));
    expect(await screen.findByText(/Drafts in journal review: party one journal journal-9\./)).toBeVisible();
    expect(screen.getByRole("button", { name: "Approve both sides" })).toBeDisabled();
  });

  it("cancels an approved settlement only with a reason", async () => {
    current = [instruction("Approved", 3)];
    vi.mocked(postEntityOperation).mockImplementation(async () => { current = [instruction("Cancelled", 4)]; return { instruction: current[0], drafts: null }; });
    renderWithRouter(<EntitySettlements scope={scope} confirmations={[confirmed]} onChanged={() => {}} />);
    const cancel = await screen.findByRole("button", { name: "Cancel approved settlement" });
    expect(cancel).toBeDisabled();

    fireEvent.change(screen.getByLabelText("Settlement reason"), { target: { value: "Paid outside the group" } });
    fireEvent.click(cancel);

    await waitFor(() => expect(postEntityOperation).toHaveBeenCalledWith("/api/ledger/intercompany/settlements/settlement-1/actions",
      expect.objectContaining({ action: "Cancel", party: null, expectedVersion: 3, reason: "Paid outside the group" }), expect.any(Object)));
    expect(await screen.findByText(/^Cancelled/)).toBeVisible();
  });

  it("shows nothing until a balance is confirmed by both sides", () => {
    const { container } = renderWithRouter(<EntitySettlements scope={scope} confirmations={[{ ...confirmed, status: "ConfirmedByPartyOne" }]} onChanged={() => {}} />);
    expect(container).toBeEmptyDOMElement();
    expect(getEntityOperation).not.toHaveBeenCalled();
  });
});
