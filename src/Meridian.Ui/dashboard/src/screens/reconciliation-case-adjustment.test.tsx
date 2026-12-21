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
  it("shows the bank proposal at exact native precision without using the aggregate variance", () => {
    const proposal = {
      fingerprint: "proposal", category: "Bank fee", rule: "bank-class-fee-v1", statementLineId: "line", bankLineId: "bank",
      accountingDate: "2026-05-15", amount: "9007199254740992.123456", currency: "USD", cashSide: "Credit" as const,
      cashAccountPath: "Assets:Cash", offsetAccountPaths: ["Expenses:Bank fees"], chartVersion: "v3"
    };
    render(<CaseAdjustment item={{ ...item, bankProposal: proposal, varianceExact: "0" }} onUpdated={vi.fn()} disabled={false} />);
    const preview = screen.getByRole("region", { name: "Suggested bank journal" });
    expect(preview).toHaveTextContent("Credit 9,007,199,254,740,992.123456 USD");
    expect(preview).toHaveTextContent("Debit 9,007,199,254,740,992.123456 USD");
    expect(preview).toHaveTextContent("Assets:Cash");
    expect(preview).toHaveTextContent("Expenses:Bank fees");
    expect(prepareReconciliationAdjustment).not.toHaveBeenCalled();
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
