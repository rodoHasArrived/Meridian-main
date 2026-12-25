import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { getCorporateActionSourceProposalImpact } from "@/lib/api/corporate-action-impact.api";
import { CorporateActionImpactSection } from "@/screens/data-screen.corporate-action-impact";
import type { CorporateAction } from "@/types";
import type { CorporateActionImpactJournal, CorporateActionImpactPreview } from "@/types/workstation-corporate-actions";

vi.mock("@/lib/api/corporate-action-impact.api", () => ({ getCorporateActionSourceProposalImpact: vi.fn() }));
const load = vi.mocked(getCorporateActionSourceProposalImpact);

function dividend(amount: number): CorporateAction {
  return {
    corpActId: `ca-${amount}`, securityId: "sec-acme", eventType: "Dividend", exDate: "2026-11-12", payDate: null, dividendPerShare: amount,
    currency: "USD", splitRatio: null, newSecurityId: null, distributionRatio: null, acquirerSecurityId: null, exchangeRatio: null,
    subscriptionPricePerShare: null, rightsPerShare: null, recordDate: null, lifecycleState: null, supersedesCorpActId: null,
    redemptionPricePercentOfPar: null, payload: null, payloadSchemaVersion: 1
  };
}

function journal(overrides: Partial<CorporateActionImpactJournal> = {}): CorporateActionImpactJournal {
  return {
    journalEntryId: "je-1", ledgerBookId: "book-1", bookName: "Fund book", periodId: "p-11", periodLabel: "Nov 2026", periodStatus: "Closed",
    accountingDate: "2026-11-12", description: "ACME dividend accrual", totalDebits: 24, currency: "USD", link: "RecordedLink",
    linkReason: "DividendPosting", ...overrides
  };
}

function correction(overrides: Partial<CorporateActionImpactPreview> = {}): CorporateActionImpactPreview {
  return {
    proposalId: "proposal-1", proposalVersion: 3, securityId: "sec-acme", isCorrection: true, proposedAction: dividend(0.26),
    supersededAction: dividend(0.24), holdingDates: ["2026-11-11"], journalsFrom: "2026-11-12", searchedBookCount: 1,
    lots: [{ ledgerBookId: "book-1", bookName: "Fund book", taxLotRecordId: "lot-1", lotId: "LOT-1", holdingDate: "2026-11-11", side: "Long",
      openQuantity: 100, quantityBasis: "Units", costBasis: null, currency: "USD" }],
    lotCount: 1, lotRowCount: 1,
    journals: [journal(), journal({ journalEntryId: "je-2", description: "Manual fix", link: "NoRecordedLink", linkReason: "SecurityOnLine", periodLabel: null, periodStatus: null })],
    journalCount: 2, isReadComplete: true, issues: [], generatedAtUtc: "2026-11-25T12:00:00Z", ...overrides
  };
}

function section(proposalId = "proposal-1", proposalVersion = 3) {
  return <MemoryRouter><CorporateActionImpactSection key={`${proposalId}:${proposalVersion}`} proposalId={proposalId} proposalVersion={proposalVersion} /></MemoryRouter>;
}

describe("CorporateActionImpactSection", () => {
  beforeEach(() => { load.mockReset(); });

  it("shows the replaced terms, lots with unknown cost, and which journals record the action", async () => {
    load.mockResolvedValue(correction());
    const { container } = render(section());

    expect((await screen.findByText("Replaces")).parentElement).toHaveTextContent("Dividend, ex 2026-11-12, 0.24 USD");
    expect(screen.getByText("Proposed").parentElement).toHaveTextContent("0.26 USD");
    const lots = screen.getByRole("table", { name: "Lots held before the ex-date" });
    expect(within(lots).getByText("Unknown")).toBeInTheDocument();
    const journals = screen.getByRole("table", { name: "Posted journals in this security" });
    const linked = within(journals).getByText("ACME dividend accrual").closest("tr")!;
    const manual = within(journals).getByText("Manual fix").closest("tr")!;
    expect(linked).toHaveTextContent("Recorded link");
    expect(within(linked).getByRole("link")).toHaveAttribute("href", "/accounting/journal-entries/detail?journalEntryId=je-1&periodId=p-11");
    expect(manual).toHaveTextContent("No recorded link: check");
    expect(manual).toHaveTextContent("Unknown · Status unknown");
    expect(screen.getByText(/Accepting changes no lot and no journal/)).toHaveTextContent("Meridian cannot prove this list is complete");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("shows a change the two summary lines do not", async () => {
    const replaced = { ...dividend(0.24), payDate: "2026-11-26", payload: { note: "a", rate: 1 } };
    load.mockResolvedValueOnce(correction({ supersededAction: replaced, proposedAction: { ...replaced, payDate: "2026-12-03", recordDate: "2026-11-13", payload: { rate: 1, note: "a" } } }));
    const view = render(section());
    const changes = (await screen.findByText("Changed terms")).parentElement!;
    expect(within(changes).getAllByRole("listitem").map((item) => item.textContent)).toEqual([
      "Record date: not given to 2026-11-13", "Pay date: 2026-11-26 to 2026-12-03"
    ]);
    view.unmount();

    load.mockResolvedValueOnce(correction({ supersededAction: replaced, proposedAction: { ...replaced, payload: { rate: 2 } } }));
    const detail = render(section());
    expect(await screen.findByText(/detailed terms also differ/)).toBeInTheDocument();
    detail.unmount();

    load.mockResolvedValueOnce(correction({ supersededAction: replaced, proposedAction: replaced }));
    render(section());
    expect(await screen.findByText("No difference in the recorded terms.")).toBeInTheDocument();
  });

  it("counts a lot held on both dates once", async () => {
    const lot = correction().lots[0];
    load.mockResolvedValue(correction({ holdingDates: ["2026-11-11", "2026-11-16"], lots: [lot, { ...lot, holdingDate: "2026-11-16" }], lotRowCount: 3 }));
    render(section());

    expect(await screen.findByRole("heading", { name: "Lots held before the ex-date (1)" })).toBeInTheDocument();
    expect(screen.getByText("Showing the first 2 of 3 rows.")).toBeInTheDocument();
    expect(screen.getByText("A lot held on both dates has a row for each.")).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Cost on that date" })).toBeInTheDocument();
    expect(screen.getByText(/A lot saved with no security is never listed/)).toBeInTheDocument();
  });

  it("names what could not be read and never reports no impact", async () => {
    load.mockResolvedValue(correction({
      lots: [], lotCount: 0, lotRowCount: 0, journals: [], journalCount: 0, isReadComplete: false,
      issues: [{ code: "BookLotsUnreadable", message: "Broken book: lots could not be read.", ledgerBookId: "book-2" }]
    }));
    const { container } = render(section());

    expect(await screen.findByText("Incomplete")).toBeInTheDocument();
    expect(screen.getByText("Broken book: lots could not be read.")).toBeInTheDocument();
    expect(screen.getByText(/No lots were found in your books that could be read on/)).toHaveTextContent("2026-11-11");
    expect(container).not.toHaveTextContent(/no impact|nothing affected/i);
  });

  it("says unknown, not none, when no book was searched or the replaced action is unresolved", async () => {
    load.mockResolvedValueOnce(correction({ searchedBookCount: 0, lots: [], lotCount: 0, lotRowCount: 0, journals: [], journalCount: 0, isReadComplete: false }));
    const view = render(section());
    expect(await screen.findByText("No books were searched, so affected lots and journals are unknown.")).toBeInTheDocument();
    view.unmount();

    load.mockResolvedValueOnce(correction({ supersededAction: null, lots: [], journals: [], isReadComplete: false }));
    render(section());
    expect(await screen.findByText("Affected lots and journals are unknown.")).toBeInTheDocument();
    expect(screen.queryByText(/No lots were found/)).not.toBeInTheDocument();
  });

  it("lists lots only for a first-time action", async () => {
    load.mockResolvedValue(correction({ isCorrection: false, supersededAction: null, journalsFrom: null, journals: [], journalCount: 0 }));
    render(section());

    expect(await screen.findByText("This is a new action, so earlier journals are not listed.")).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Lots held before the ex-date" })).toBeInTheDocument();
    expect(screen.queryByText(/Posted journals in this security/)).not.toBeInTheDocument();
  });

  it("retries a failed read, and explains missing ledger access without a retry", async () => {
    load.mockRejectedValueOnce(new ApiError({ path: "/impact", status: 503 })).mockResolvedValueOnce(correction());
    const view = render(section());
    await userEvent.click(await screen.findByRole("button", { name: "Retry" }));
    expect(await screen.findByText("ACME dividend accrual")).toBeInTheDocument();
    view.unmount();

    load.mockRejectedValueOnce(new ApiError({ path: "/impact", status: 403 }));
    render(section());
    expect(await screen.findByText("You need ledger report access to see affected lots and journals.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Retry" })).not.toBeInTheDocument();
  });

  it("ignores a late answer for the previous proposal and refuses one for another version", async () => {
    let answerFirst: (preview: CorporateActionImpactPreview) => void = () => undefined;
    load.mockReturnValueOnce(new Promise((resolve) => { answerFirst = resolve; }))
      .mockResolvedValueOnce(correction({ proposalId: "proposal-2", proposalVersion: 4 }));
    const view = render(section());
    view.rerender(section("proposal-2", 3));
    expect(await screen.findByText(/This proposal changed after the queue was loaded/)).toBeInTheDocument();

    answerFirst(correction());
    await waitFor(() => expect(load.mock.calls[0][1]?.signal?.aborted).toBe(true));
    expect(screen.queryByText("ACME dividend accrual")).not.toBeInTheDocument();
  });
});
