import { MemoryRouter } from "react-router-dom";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import type { ManualJournalEntryDraft, ManualJournalEntryWorkbench, ReconciliationBreakQueueItem } from "@/types";
import { CaseAdjustment, CaseFinancialImpact } from "./reconciliation-case-adjustment";
import { prepareReconciliationAdjustment } from "@/lib/api/reconciliation-adjustment.api";
import { getManualJournalEntryWorkbench } from "@/lib/api/accounting-workspace.api";

vi.mock("@/lib/api/reconciliation-adjustment.api", () => ({ prepareReconciliationAdjustment: vi.fn() }));
vi.mock("@/lib/api/accounting-workspace.api", () => ({ getManualJournalEntryWorkbench: vi.fn() }));

const item: ReconciliationBreakQueueItem = {
  breakId: "cash:1", category: "CashMismatch", sourceType: "statement", reason: "Cash difference",
  runId: "run-1", strategyName: "Cash review", status: "InReview", version: 7,
  fundProfileId: "fund-1", ledgerBookId: "book-1", accountingPeriodId: "period-1", fundAccountId: "cash-1",
  asOfDate: "2026-05-31", variance: 500, varianceExact: "500.00001",
  measures: [{ kind: "Value", expected: 120000, actual: 120500, variance: 500, varianceExact: "500.00001", unit: "USD", tolerance: 1 }],
  permittedCommands: [{ action: "PrepareAdjustment", enabled: true, disabledReason: null }],
  assignedTo: null, reviewedBy: null, reviewedAt: null, resolvedBy: null, resolvedAt: null, resolutionNote: null,
  detectedAt: "2026-05-31T12:00:00Z", lastUpdatedAt: "2026-05-31T12:00:00Z"
};

describe("case adjusting journal", () => {
  const proposal = {
    fingerprint: "proposal", category: "Bank fee", rule: "bank-class-fee-v1", statementLineId: "line", bankLineId: "bank",
    accountingDate: "2026-05-15", amount: "9007199254740992.123456", currency: "USD", cashSide: "Credit" as const,
    cashAccountPath: "Assets:Cash", offsetAccountPaths: ["Expenses:Bank fees", "Expenses:Other"], chartVersion: "v3"
  };

  it("saves the reviewed bank proposal with its fingerprint and chosen offset, never an amount", async () => {
    const user = userEvent.setup();
    const linked = { ...item, version: 8 };
    vi.mocked(prepareReconciliationAdjustment).mockReset().mockResolvedValue({
      draft: { reconciliationBreakId: "cash:1", fundProfileId: "fund-1", ledgerBookId: "book-1" } as ManualJournalEntryDraft,
      break: linked, draftAlreadyExisted: false
    });
    const updated = vi.fn();
    render(<CaseAdjustment item={{ ...item, bankProposal: proposal, varianceExact: "0" }} onUpdated={updated} disabled={false} />);
    const form = screen.getByRole("form", { name: "Suggested bank journal" });
    expect(form).toHaveTextContent("Credit 9,007,199,254,740,992.123456 USD");
    expect(form).toHaveTextContent("Debit 9,007,199,254,740,992.123456 USD");
    expect(form).toHaveTextContent("Assets:Cash");
    const save = screen.getByRole("button", { name: "Save linked draft" });
    await user.type(screen.getByLabelText("Adjustment rationale"), "Monthly fee");
    expect(save).toBeDisabled();
    await user.selectOptions(screen.getByLabelText("Offset account"), "Expenses:Bank fees");
    await user.click(save);
    expect(prepareReconciliationAdjustment).toHaveBeenCalledExactlyOnceWith({
      breakId: "cash:1", expectedVersion: 7, accountingDate: "2026-05-15", periodId: "period-1", currency: "USD",
      debitAccountPath: "Expenses:Bank fees", creditAccountPath: "Assets:Cash", reason: "Monthly fee", proposalFingerprint: "proposal"
    });
    expect(updated).toHaveBeenCalledWith(linked);
  });

  it("saves a transfer from the receiving side against the journal the sending case owns", async () => {
    const user = userEvent.setup();
    const linked = { ...item, version: 8 };
    const draft = { reconciliationBreakId: "cash:2", fundProfileId: "fund-1", ledgerBookId: "book-1",
      bankMovement: { counterpart: { reconciliationBreakId: "cash:1" } } } as ManualJournalEntryDraft;
    vi.mocked(prepareReconciliationAdjustment).mockReset().mockResolvedValue({ draft, break: linked, draftAlreadyExisted: false });
    const updated = vi.fn();
    const transfer = { ...proposal, category: "Transfer", amount: "100", cashSide: "Debit" as const, offsetAccountPaths: ["Assets:Cash"],
      counterpart: { breakId: "cash:2", financialAccountId: "account-2", accountName: "Operating account", externalTransactionId: "out-1" } };
    const view = render(<CaseAdjustment item={{ ...item, bankProposal: transfer }} onUpdated={updated} disabled={false} />);
    const form = screen.getByRole("form", { name: "Suggested bank journal" });
    expect(form).toHaveTextContent("From Operating account · bank transaction out-1");
    expect(form).toHaveTextContent("Assets:Cash · this account");
    expect(form).toHaveTextContent("Assets:Cash · Operating account");
    expect(screen.queryByLabelText("Offset account")).not.toBeInTheDocument();
    await user.type(screen.getByLabelText("Adjustment rationale"), "Reviewed");
    await user.click(screen.getByRole("button", { name: "Save linked draft" }));
    expect(prepareReconciliationAdjustment).toHaveBeenCalledWith(expect.objectContaining({
      breakId: "cash:1", debitAccountPath: "Assets:Cash", creditAccountPath: "Assets:Cash", proposalFingerprint: "proposal" }));
    await waitFor(() => expect(updated).toHaveBeenCalledWith(linked));

    vi.mocked(prepareReconciliationAdjustment).mockResolvedValue({ break: linked, draftAlreadyExisted: false,
      draft: { ...draft, bankMovement: { counterpart: { reconciliationBreakId: "cash:3" } } } });
    view.rerender(<CaseAdjustment item={{ ...item, bankProposal: { ...transfer, fingerprint: "again" } }} onUpdated={updated} disabled={false} />);
    await user.type(screen.getByLabelText("Adjustment rationale"), "Reviewed");
    await user.click(screen.getByRole("button", { name: "Save linked draft" }));
    expect(await screen.findByRole("alert")).toBeVisible();
    expect(updated).toHaveBeenCalledOnce();
  });

  it("offers the open items again once the linked journal is rejected", () => {
    const linked = { ...item, evidenceLinks: ["manual-journal://fund-1/journal-1"], bankProposal: { ...proposal, category: "Deposit", settlements: [
      { kind: "Capital call", id: "one", reference: "call-1", party: "investor-a", dueDate: "2026-05-31", openAmount: "100", offsetAccountPath: "Assets:Calls" }] } };
    const review = { journalEntryId: "journal-1", status: "Rejected" as const, periodId: null, lines: [], projectedCashResidual: null, currency: "USD", blockedReason: null };
    const { rerender } = render(<CaseAdjustment item={{ ...linked, adjustmentReview: review }} onUpdated={vi.fn()} disabled={false} />, { wrapper: MemoryRouter });
    expect(screen.getByRole("link", { name: /Rejected/ })).toBeVisible();
    expect(screen.getByLabelText("Capital call")).toHaveValue("");
    rerender(<CaseAdjustment item={{ ...linked, adjustmentReview: { ...review, status: "Submitted" } }} onUpdated={vi.fn()} disabled={false} />);
    expect(screen.queryByLabelText("Capital call")).toBeNull();
  });

  it("saves a deposit only against the capital call the reviewer selects", async () => {
    const user = userEvent.setup();
    const linked = { ...item, version: 8 };
    vi.mocked(prepareReconciliationAdjustment).mockReset().mockResolvedValue({ break: linked, draftAlreadyExisted: false,
      draft: { reconciliationBreakId: "cash:1", fundProfileId: "fund-1", ledgerBookId: "book-1" } as ManualJournalEntryDraft });
    const call = { kind: "Capital call", reference: "call-1", dueDate: "2026-05-31" };
    const deposit = { ...proposal, category: "Deposit", cashSide: "Debit" as const, offsetAccountPaths: ["Assets:Calls A"],
      settlements: [{ ...call, id: "a", party: "investor-a", openAmount: "100", offsetAccountPath: "Assets:Calls A" }] };
    render(<CaseAdjustment item={{ ...item, bankProposal: deposit }} onUpdated={vi.fn()} disabled={false} />);
    const save = screen.getByRole("button", { name: "Save linked draft" });
    await user.type(screen.getByLabelText("Adjustment rationale"), "Wire reference");
    expect(screen.getByLabelText("Capital call")).toHaveValue("");
    expect(save).toBeDisabled();
    await user.selectOptions(screen.getByLabelText("Capital call"), screen.getByRole("option", { name: /call-1 · investor-a · due .* open/ }));
    await user.click(save);
    expect(prepareReconciliationAdjustment).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({
      debitAccountPath: "Assets:Cash", creditAccountPath: "Assets:Calls A", settlementId: "a", proposalFingerprint: "proposal" }));
  });

  it("saves a payment only against the accrual the reviewer selects", async () => {
    const user = userEvent.setup();
    vi.mocked(prepareReconciliationAdjustment).mockReset().mockResolvedValue({ break: { ...item, version: 8 }, draftAlreadyExisted: false,
      draft: { reconciliationBreakId: "cash:1", fundProfileId: "fund-1", ledgerBookId: "book-1" } as ManualJournalEntryDraft });
    const payment = { ...proposal, category: "Payment", offsetAccountPaths: ["Liabilities:Accrued"], settlements: [{ kind: "Payable", id: "payable:1",
      reference: "Audit fee April", party: "Accrued Expenses Payable", dueDate: "2026-04-30", openAmount: "100", offsetAccountPath: "Liabilities:Accrued" }] };
    render(<CaseAdjustment item={{ ...item, bankProposal: payment }} onUpdated={vi.fn()} disabled={false} />);
    await user.type(screen.getByLabelText("Adjustment rationale"), "Invoice");
    expect(screen.getByRole("button", { name: "Save linked draft" })).toBeDisabled();
    expect(screen.getByText(/records no new expense/)).toBeVisible();
    await user.selectOptions(screen.getByLabelText("Accrued payable"), screen.getByRole("option", { name: /Audit fee April · .* · accrued .* open/ }));
    await user.click(screen.getByRole("button", { name: "Save linked draft" }));
    expect(prepareReconciliationAdjustment).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({
      debitAccountPath: "Liabilities:Accrued", creditAccountPath: "Assets:Cash", settlementId: "payable:1" }));
  });

  it("moves loan cash only for the activity the reviewer selects", async () => {
    const user = userEvent.setup();
    vi.mocked(prepareReconciliationAdjustment).mockReset().mockResolvedValue({ break: { ...item, version: 8 }, draftAlreadyExisted: false,
      draft: { reconciliationBreakId: "cash:1", fundProfileId: "fund-1", ledgerBookId: "book-1" } as ManualJournalEntryDraft });
    const loan = { kind: "Loan", id: "loan:1", reference: "Loan principal receipt", party: "LOAN-A", dueDate: "2026-05-14", openAmount: "100", offsetAccountPath: "Assets:Cash" };
    const call = { kind: "Capital call", id: "a", reference: "call-1", party: "investor-a", dueDate: "2026-05-31", openAmount: "100", offsetAccountPath: "Assets:Calls A" };
    const deposit = { ...proposal, category: "Deposit", cashSide: "Debit" as const, offsetAccountPaths: ["Assets:Calls A", "Assets:Cash"], settlements: [call, loan] };
    const view = render(<CaseAdjustment item={{ ...item, bankProposal: deposit }} onUpdated={vi.fn()} disabled={false} />);
    await user.type(screen.getByLabelText("Adjustment rationale"), "Borrower notice");
    const choice = screen.getByLabelText("What this cash was for");
    await user.selectOptions(choice, screen.getByRole("option", { name: /call-1 · investor-a · due/ }));
    expect(screen.getByText(/evidence of receipt/)).toBeVisible();
    await user.selectOptions(choice, screen.getByRole("option", { name: /Loan principal receipt · LOAN-A · recorded .* open/ }));
    expect(screen.getByText(/Loan balances do not change/)).toBeVisible();
    expect(screen.getByText("Assets:Cash · loan cash")).toBeVisible();
    await user.click(screen.getByRole("button", { name: "Save linked draft" }));
    expect(prepareReconciliationAdjustment).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({
      debitAccountPath: "Assets:Cash", creditAccountPath: "Assets:Cash", settlementId: "loan:1" }));
    view.unmount();
    render(<CaseAdjustment item={{ ...item, bankProposal: { ...deposit, offsetAccountPaths: ["Assets:Cash"], settlements: [loan] } }} onUpdated={vi.fn()} disabled={false} />);
    expect(screen.getByLabelText("Loan activity")).toHaveValue("");
  });

  it("links a transfer journal's other case", () => {
    render(<MemoryRouter><CaseAdjustment onUpdated={vi.fn()} disabled={false} item={{ ...item, adjustmentReview: { journalEntryId: "journal",
      status: "Draft", lines: [], currency: "USD", projectedCashResidual: "0", transferBreakId: "cash:2" } }} /></MemoryRouter>);
    expect(screen.getByRole("link", { name: "case cash:2" })).toHaveAttribute("href", expect.stringContaining("reconciliationBreak=cash%3A2"));
  });

  it("debits cash for interest income, reports a refused save and drops the old choice when the proposal changes", async () => {
    const user = userEvent.setup();
    vi.mocked(prepareReconciliationAdjustment).mockReset().mockRejectedValue(new Error("The bank evidence changed."));
    const income = { ...proposal, cashSide: "Debit" as const, offsetAccountPaths: ["Income:Interest"] };
    const updated = vi.fn();
    const view = render(<CaseAdjustment item={{ ...item, bankProposal: income }} onUpdated={updated} disabled={false} />);
    expect(screen.getByLabelText("Offset account")).toHaveValue("Income:Interest");
    await user.type(screen.getByLabelText("Adjustment rationale"), "Interest");
    await user.click(screen.getByRole("button", { name: "Save linked draft" }));
    expect(await screen.findByRole("alert")).toBeVisible();
    expect(prepareReconciliationAdjustment).toHaveBeenCalledWith(expect.objectContaining({
      debitAccountPath: "Assets:Cash", creditAccountPath: "Income:Interest" }));
    expect(updated).not.toHaveBeenCalled();
    view.rerender(<CaseAdjustment item={{ ...item, bankProposal: { ...proposal, fingerprint: "newer" } }} onUpdated={updated} disabled={false} />);
    expect(screen.getByLabelText("Offset account")).toHaveValue("");
    expect(screen.getByLabelText("Adjustment rationale")).toHaveValue("");
  });

  it("prepares a linked draft without posting or serializing a rounded amount", async () => {
    const user = userEvent.setup();
    vi.mocked(getManualJournalEntryWorkbench).mockResolvedValue({
      fundProfileId: "fund-1", ledgerBookId: "book-1",
      chartOfAccounts: [{ path: "Assets:Cash" }, { path: "Liabilities:Suspense" }, { path: "Assets:Cash:Closed", isArchived: true }]
    } as ManualJournalEntryWorkbench);
    const linked = { ...item, version: 8 };
    vi.mocked(prepareReconciliationAdjustment).mockResolvedValue({
      draft: { reconciliationBreakId: "cash:1", fundProfileId: "fund-1", ledgerBookId: "book-1" } as ManualJournalEntryDraft,
      break: linked, draftAlreadyExisted: false
    });
    const updated = vi.fn();
    render(<MemoryRouter><CaseAdjustment item={item} disabled={false} onUpdated={updated} /></MemoryRouter>);
    await user.click(screen.getByRole("button", { name: "Draft adjusting journal" }));
    await waitFor(() => expect(screen.getByLabelText("Debit account")).toHaveValue("Assets:Cash"));
    expect(screen.getByLabelText("Credit account")).toHaveValue("Liabilities:Suspense");
    expect(screen.getByText("Amount 500.00001 USD")).toBeVisible();
    expect(screen.getByRole("button", { name: "Save linked draft" })).toBeDisabled();
    await user.type(screen.getByLabelText("Adjustment rationale"), "Verified variance");
    await user.click(screen.getByRole("button", { name: "Save linked draft" }));
    expect(prepareReconciliationAdjustment).toHaveBeenCalledWith({
      accountingDate: "2026-05-31", periodId: "period-1", currency: "USD", expectedVersion: 7, breakId: "cash:1",
      debitAccountPath: "Assets:Cash", creditAccountPath: "Liabilities:Suspense", reason: "Verified variance"
    });
    expect(updated).toHaveBeenCalledWith(linked);
  });

  it("shows source and projected residuals separately with a scoped posted journal link", () => {
    render(<MemoryRouter><CaseFinancialImpact item={{ ...item, adjustmentReview: {
      status: "Posted", journalEntryId: "journal-1", periodId: "period-1", currency: "USD", projectedCashResidual: "0",
      lines: [{ side: "Debit", amount: "500.00001", accountPath: "Assets:Cash", currency: "USD" },
        { side: "Credit", amount: "500.00001", accountPath: "Liabilities:Suspense", currency: "USD" }]
    } }} /></MemoryRouter>);
    expect(screen.getByText(/Fund account cash-1/)).toBeVisible();
    expect(screen.getByText(/Source residual \+500.00001 USD/)).toBeVisible();
    expect(screen.getByText(/Dr Assets:Cash 500.00001 USD/)).toBeVisible();
    expect(screen.getByText(/Cr Liabilities:Suspense 500.00001 USD/)).toBeVisible();
    expect(screen.getByText(/Projected cash residual 0.00 USD/)).toBeVisible();
    expect(screen.getByRole("link", { name: /Open adjusting journal/ })).toHaveAttribute("href",
      "/accounting/journal-entries?journalEntryId=journal-1&fundProfileId=fund-1&ledgerBookId=book-1&periodId=period-1");
  });

  it("never infers a zero residual or a posting from an unlinked decision", () => {
    render(<CaseFinancialImpact item={item} />);
    expect(screen.getByText(/No adjusting journal linked/)).toBeVisible();
    expect(screen.queryByText(/Projected cash residual/)).toBeNull();
  });
});
