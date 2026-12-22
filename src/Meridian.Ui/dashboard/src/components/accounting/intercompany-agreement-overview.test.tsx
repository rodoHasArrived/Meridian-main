import { fireEvent, render, screen } from "@testing-library/react";
import type { ReactElement } from "react";
import { MemoryRouter } from "react-router-dom";
import { describe, expect, it, vi } from "vitest";
import { IntercompanyAgreementOverview } from "./intercompany-agreement-overview";
import type { AgreementOverview, AgreementOverviewBook, OverviewSectionStatus } from "@/types/intercompany-agreements";

const status = (state: OverviewSectionStatus["state"], totalCount = 0, reason: string | null = null, isTruncated = false): OverviewSectionStatus =>
  ({ state, totalCount, isTruncated, reason, sourceRoute: "/api/ledger/intercompany/source" });

const renderInRouter = (ui: ReactElement) => {
  const result = render(<MemoryRouter>{ui}</MemoryRouter>);
  return { ...result, rerender: (next: ReactElement) => result.rerender(<MemoryRouter>{next}</MemoryRouter>) };
};

const book: AgreementOverviewBook = {
  ledgerBookId: "book-a", fundProfileId: "fund-a", entityId: "entity-a", partyRole: "Lender", bookName: "Lender book",
  profiles: { status: status("NotPermitted", 0, "You do not have access to this section for this book."), items: [] },
  accrualSchedules: { status: status("NotApplicable", 0, "Requires access to this book's accounting profiles."), items: [] },
  proposals: { status: status("Available", 30, null, true), items: [{ source: { proposalId: "p-1", transactionId: "txn-1", effectiveDate: "2026-11-01" }, status: "Pending", recordedAt: "2026-11-01T00:00:00Z" }] },
  breaks: { status: status("Unavailable", 0, "Durable intercompany proposal delivery is unavailable."), items: [] },
  confirmations: { status: status("Empty"), items: [], findings: [] },
  workItems: { status: status("Available", 1), items: [{ caseId: "case-1", findingCode: "Expiring", severity: "Warning", message: "Ends soon", state: "Open", daysOverdue: 3 }] },
  journalCoverage: { status: status("Empty"), citedLineCount: 0 }
};

const overview: AgreementOverview = {
  header: { agreementId: "agreement-a", aggregateVersion: 2, code: "IC-1", name: "Loan", partyOneId: "entity-a", partyOneRole: "Lender",
    partyTwoId: "entity-b", partyTwoRole: "Borrower", agreementType: "Loan", currency: "USD", asOf: "2026-11-30", effectiveStatus: "Active",
    applicableVersion: 1, latestApprovedVersion: 1, pendingProposalState: "Submitted", pendingProposalAction: "Amend", daysToExpiry: 12, migrationWarnings: [] },
  upcomingDates: [{ date: "2026-12-12", kind: "Expiry", description: "Approved terms end (exclusive end date)." }],
  books: [book], booksTruncated: false, evaluatedAtUtc: "2026-11-30T12:00:00Z", diagnostics: ["Breaks for book book-a could not be read."]
};

describe("IntercompanyAgreementOverview", () => {
  it("shows each section's count or access state with its reason, and never offers a command", async () => {
    const load = vi.fn().mockResolvedValue(overview);
    renderInRouter(<IntercompanyAgreementOverview agreementId="agreement-a" asOf="2026-11-30" load={load} />);

    expect(await screen.findByRole("table", { name: "Agreement overview by ledger book" })).toBeVisible();
    expect(screen.getByText("2026-11-30").closest("p")).toHaveTextContent("Active as of 2026-11-30 · ends in 12 days · Amend proposal Submitted");
    expect(screen.getByLabelText("Profiles: No access. You do not have access to this section for this book.")).toBeVisible();
    expect(screen.getByLabelText("Accrual schedules: Not applicable. Requires access to this book's accounting profiles.")).toBeVisible();
    expect(screen.getByLabelText("Counterpart proposals: 30, more on the source screen")).toHaveTextContent("30+");
    expect(screen.getByLabelText("Aged breaks: Unavailable. Durable intercompany proposal delivery is unavailable.")).toBeVisible();
    expect(screen.getByLabelText("Confirmations: None")).toBeVisible();
    expect(screen.getByText("2026-12-12 · Expiry · Approved terms end (exclusive end date).")).toBeVisible();
    expect(screen.getByText(/Overview is read-only and advisory/)).toBeVisible();
    expect(screen.queryByRole("button", { name: /approve|post|settle|submit/i })).toBeNull();
    expect(load).toHaveBeenCalledWith("agreement-a", { asOf: "2026-11-30" }, expect.objectContaining({ signal: expect.any(AbortSignal) }));
  });

  it("expands a book to its top rows and links truncated sections to the source tab instead of an API path", async () => {
    renderInRouter(<IntercompanyAgreementOverview agreementId="agreement-a" asOf="2026-11-30" load={vi.fn().mockResolvedValue(overview)} />);

    fireEvent.click(await screen.findByRole("button", { name: "Lender · Lender book" }));

    const detail = screen.getByLabelText("Overview detail for book Lender book");
    expect(detail).toHaveTextContent("txn-1 · 2026-11-01 · Pending");
    expect(detail).toHaveTextContent("Showing the first 1 of 30. The full list is on the Counterpart proposals tab of Entity operations for this book.");
    expect(detail).not.toHaveTextContent("/api/");
    expect(detail).toHaveTextContent("Expiring · Open · 3 days overdue");
  });

  it("continues readable sections to their Entity operations tab for the same book and date, and refused sections nowhere", async () => {
    renderInRouter(<IntercompanyAgreementOverview agreementId="agreement-a" asOf="2026-11-30" initialLedgerBookId="book-a" load={vi.fn().mockResolvedValue(overview)} />);

    const proposals = await screen.findByRole("link", { name: "Open counterpart proposals for Lender book in Entity operations, Counterpart proposals tab" });
    expect(proposals).toHaveAttribute("href", "/accounting/consolidation?entityTab=proposals&ledgerBookId=book-a&fundProfileId=fund-a&breaksAsOf=2026-11-30#entity-operations");
    // Empty still links: the source tab is where the operator would create or review the first item.
    expect(screen.getByRole("link", { name: /^Open confirmations for Lender book/ })).toHaveAttribute("href",
      "/accounting/consolidation?entityTab=confirmations&ledgerBookId=book-a&fundProfileId=fund-a&confirmationAsOf=2026-11-30#entity-operations");
    expect(screen.getByRole("link", { name: /^Open cases for Lender book/ })).toHaveAttribute("href",
      "/accounting/consolidation?entityTab=obligations&ledgerBookId=book-a&fundProfileId=fund-a&obligationAsOf=2026-11-30#entity-operations");
    // No access, not applicable and unavailable sections would meet the same refusal at the source.
    expect(screen.queryByRole("link", { name: /^Open profiles/ })).toBeNull();
    expect(screen.queryByRole("link", { name: /^Open accrual schedules/ })).toBeNull();
    expect(screen.queryByRole("link", { name: /^Open aged breaks/ })).toBeNull();
  });

  it("cancels the earlier load when the agreement changes and shows a failure without stale data", async () => {
    const signals: AbortSignal[] = [];
    const load = vi.fn().mockImplementation((_id: string, _query: unknown, options: { signal: AbortSignal }) => {
      signals.push(options.signal);
      return signals.length === 1 ? new Promise(() => undefined) : Promise.reject(new Error("Overview authority is offline."));
    });
    const { rerender } = renderInRouter(<IntercompanyAgreementOverview agreementId="agreement-a" asOf="2026-11-30" load={load} />);

    rerender(<IntercompanyAgreementOverview agreementId="agreement-b" asOf="2026-11-30" load={load} />);

    expect(await screen.findByRole("alert")).toHaveTextContent("Overview authority is offline.");
    expect(signals[0].aborted).toBe(true);
    expect(screen.queryByRole("table")).toBeNull();
  });
});
