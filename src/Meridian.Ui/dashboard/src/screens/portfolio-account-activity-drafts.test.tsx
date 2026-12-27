import { fireEvent, render, screen, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api/account-activity.api";
import { ApiError } from "@/lib/api-errors";
import * as ledger from "@/lib/ledger-reports-api";
import { JournalDraftSection } from "@/screens/portfolio-account-activity-drafts";

vi.mock("@/lib/api/account-activity.api", async (load) => ({
  ...await load<typeof import("@/lib/api/account-activity.api")>(), previewActivityJournalDrafts: vi.fn(), acceptActivityJournalDrafts: vi.fn()
}));
vi.mock("@/lib/ledger-reports-api", () => ({ getLedgerBooks: vi.fn() }));
const mocked = vi.mocked(api);

function draftPreview(held: number, unaccounted = 0): api.ActivityDraftPreview {
  return {
    fingerprint: "f1", unmappedAccounts: [], exclusionsCsv: "", draftsToReview: [],
    control: {
      observations: 1 + held + unaccounted, superseded: 0, cancelled: 0, outsideWindow: 0, held, new: 1, alreadyDrafted: 0, correction: 0, invalid: 0,
      unaccounted, excluded: held, isBalanced: unaccounted === 0,
      currencies: [{ currency: "USD", effective: 899, outsideWindow: 0, held: -101, new: 1000, alreadyDrafted: 0, correction: 0, invalid: 0, unaccounted: 0 }]
    },
    rows: [
      { sourceTransactionId: "T-1", sourceRevision: 1, accountingDate: "2026-12-01", currency: "USD", netCashAmount: 1000, instrumentId: null, securityId: null, corporateActionId: null, state: "New", findings: [] },
      { sourceTransactionId: "T-6", sourceRevision: 1, accountingDate: "2026-12-14", currency: "USD", netCashAmount: -101, instrumentId: "EXAMPLE", securityId: null, corporateActionId: null, state: "Held", findings: [{ code: "ChargesNotStated", message: "The source states no fees." }] }
    ]
  };
}

async function fillAndPreview() {
  render(<JournalDraftSection sourceSystem="custodian" accountId="ACCT-001" />);
  await screen.findByRole("option", { name: "Main book" });
  expect(screen.getByRole("button", { name: "Preview drafts" })).toBeDisabled();
  fireEvent.change(screen.getByLabelText("Book to draft in"), { target: { value: "book-1" } });
  fireEvent.change(screen.getByLabelText("Legal entity id"), { target: { value: "entity-1" } });
  fireEvent.change(screen.getByLabelText("Accounting date"), { target: { value: "TradeDate" } });
  fireEvent.change(screen.getByLabelText("Cash"), { target: { value: " Assets:Cash " } });
  fireEvent.click(screen.getByRole("button", { name: "Preview drafts" }));
}

describe("JournalDraftSection", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(ledger.getLedgerBooks).mockResolvedValue([{ ledgerBookId: "book-1", fundProfileId: "fund-1", displayName: "Main book", accountingBasis: "Primary" } as never]);
  });

  it("creates drafts only from the reviewed preview and only after exclusions are accepted", async () => {
    mocked.previewActivityJournalDrafts.mockResolvedValue(draftPreview(1));
    mocked.acceptActivityJournalDrafts.mockResolvedValue({ fingerprint: "f1", control: draftPreview(1).control, drafts: { createdDrafts: [{ externalJournalId: "T-1" }] } });
    await fillAndPreview();

    const review = await screen.findByRole("region", { name: "Draft preview" });
    expect(within(review).getByRole("table", { name: "Draft transactions" })).toHaveTextContent("The source states no fees.");
    const create = within(review).getByRole("button", { name: "Create 1 draft" });
    expect(create).toBeDisabled();
    fireEvent.click(within(review).getByRole("checkbox"));
    fireEvent.click(create);

    expect(await screen.findByText("Created 1 journal draft")).toBeInTheDocument();
    const request = expect.objectContaining({ sourceSystem: "custodian", accountId: "ACCT-001", fundProfileId: "fund-1", ledgerBookId: "book-1", dateBasis: "TradeDate", accountPaths: { cash: "Assets:Cash" } });
    expect(mocked.acceptActivityJournalDrafts).toHaveBeenCalledWith({ preview: request, expectedFingerprint: "f1", acceptExclusions: true });
    expect(screen.queryByRole("region", { name: "Draft preview" })).not.toBeInTheDocument();
  });

  it("offers no drafts when a transaction is unaccounted for", async () => {
    mocked.previewActivityJournalDrafts.mockResolvedValue(draftPreview(0, 1));
    await fillAndPreview();
    expect(await screen.findByRole("button", { name: "Create 1 draft" })).toBeDisabled();
  });

  it("drops the review when an input changes or the server refuses it", async () => {
    mocked.previewActivityJournalDrafts.mockResolvedValue(draftPreview(0));
    mocked.acceptActivityJournalDrafts.mockRejectedValue(new ApiError({ path: "/accept", status: 409, detail: "Preview again before accepting." }));
    await fillAndPreview();
    fireEvent.click(await screen.findByRole("button", { name: "Create 1 draft" }));
    expect(await screen.findByText("Preview again before accepting.")).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Draft preview" })).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Preview drafts" }));
    await screen.findByRole("region", { name: "Draft preview" });
    fireEvent.change(screen.getByLabelText("To (optional)"), { target: { value: "2026-12-31" } });
    expect(screen.queryByRole("region", { name: "Draft preview" })).not.toBeInTheDocument();
  });
});
