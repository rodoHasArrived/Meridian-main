import { fireEvent, render, screen } from "@testing-library/react";
import { axe } from "jest-axe";
import { describe, expect, it, vi } from "vitest";
import type { AgreementDetail, AgreementDraft } from "@/types/intercompany-agreements";
import { ProfileRepinPanel, ProposalFieldChanges } from "./intercompany-amendment-tools";

// Synthetic loan between two entities of one tenant (ADR-036). Nothing here approves terms or configuration.
const terms: AgreementDraft = { code: "IC-LOAN", name: "Operating loan", partyOneId: "lender", partyOneRole: "Lender", partyTwoId: "borrower",
  partyTwoRole: "Borrower", agreementType: "Loan", currency: "USD", effectiveFrom: "2026-01-01", action: "Activate", terms: { fixedAnnualRate: 0.05 } };
const revision = (agreementVersion: number, effectiveFrom: string, action: AgreementDraft["action"] = "Activate") => ({ agreementId: "agreement", agreementVersion,
  action, terms: { ...terms, action, effectiveFrom }, proposalId: `p${agreementVersion}`, payloadHash: `hash-${agreementVersion}`, authors: ["author"],
  submitter: "author", approver: "reviewer", approvedAtUtc: "2026-06-01T00:00:00Z", rationale: "Reviewed" });
const detail = { agreementId: "agreement", aggregateVersion: 6, latestApprovedVersion: 2,
  revisions: [revision(1, "2026-01-01"), revision(2, "2026-07-01", "Amend")] } as unknown as AgreementDetail;

describe("ProposalFieldChanges", () => {
  it("lists only the fields the proposal changes against its base version", async () => {
    const load = vi.fn().mockResolvedValue({ agreementId: "agreement", proposalId: "p3", baseAgreementVersion: 2,
      changes: [{ field: "terms.fixedAnnualRate", before: "0.05", after: "0.055" }, { field: "effectiveTo", before: null, after: "2027-06-30" }] });
    const { container } = render(<ProposalFieldChanges agreementId="agreement" proposal={{ proposalId: "p3", action: "Amend", state: "Draft",
      draft: terms, authors: ["author"], createdAtUtc: "2026-11-01T00:00:00Z", updatedAtUtc: "2026-11-01T00:00:00Z" }} load={load} />);
    expect(await screen.findByRole("rowheader", { name: "terms.fixedAnnualRate" })).toBeVisible();
    expect(screen.getByText("0.055")).toBeVisible();
    expect(screen.getByText("Not set")).toBeVisible();
    expect(screen.getByText("Changed fields against version 2")).toBeVisible();
    expect(load).toHaveBeenCalledWith("agreement", "p3", expect.objectContaining({ signal: expect.any(AbortSignal) }));
    expect((await axe(container)).violations).toEqual([]);
  });
});

describe("ProfileRepinPanel", () => {
  it("drafts re-pins for the newest approved version and reports each profile without approving anything", async () => {
    const draft = vi.fn().mockResolvedValue({ agreementId: "agreement", agreementVersion: 2, payloadHash: "hash-2", effectiveFrom: "2026-07-01", effectiveTo: null,
      profiles: [
        { arrangementId: "a", arrangementReference: "LOAN-PRINCIPAL", templateKind: "Loan", outcome: "Drafted", detail: "Draft revision 2 pins version 2 from 2026-07-01; submit it for review." },
        { arrangementId: "b", arrangementReference: "LOAN-INTEREST", templateKind: "LoanInterest", outcome: "Skipped", detail: "A draft revision pinned to version 1 is open; finish or replace it first." }] });
    render(<ProfileRepinPanel detail={detail} draft={draft} />);
    const button = screen.getByRole("button", { name: "Draft re-pinned profile revisions" });
    expect(button).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Re-pin reason"), { target: { value: "July rate amendment" } });
    fireEvent.click(button);
    expect(await screen.findByText(/LOAN-PRINCIPAL/)).toBeVisible();
    expect(screen.getByText(/Draft ready for review/)).toBeVisible();
    expect(screen.getByText(/finish or replace it first/)).toBeVisible();
    const [agreementId, request] = draft.mock.calls[0];
    expect(agreementId).toBe("agreement");
    expect(request).toMatchObject({ agreementVersion: 2, reason: "July rate amendment" });
    expect(request.requestId).toMatch(/^[0-9a-f-]{36}$/);
  });

  it("keeps the same request identity when an unconfirmed attempt is retried", async () => {
    const draft = vi.fn().mockRejectedValueOnce(new Error("network")).mockResolvedValue({ agreementId: "agreement", agreementVersion: 2,
      payloadHash: "hash-2", effectiveFrom: "2026-07-01", profiles: [] });
    render(<ProfileRepinPanel detail={detail} draft={draft} />);
    fireEvent.change(screen.getByLabelText("Re-pin reason"), { target: { value: "Renewal" } });
    fireEvent.click(screen.getByRole("button", { name: "Draft re-pinned profile revisions" }));
    expect(await screen.findByText("network")).toBeVisible();
    fireEvent.click(screen.getByRole("button", { name: "Draft re-pinned profile revisions" }));
    expect(await screen.findByText(/No accounting profile depends on this agreement/)).toBeVisible();
    expect(draft.mock.calls[1][1].requestId).toBe(draft.mock.calls[0][1].requestId);
  });
});
