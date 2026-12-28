import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import type { SecurityCorrectionWindow, SecurityMasterPendingRevision } from "@/lib/api/security-master-workbench.api";
import { SecurityMasterReviewInboxPanel } from "./security-master-review-inbox";
import type { SecurityRevisionReviewService } from "./security-revision-review";

vi.mock("./security-impact-preview", () => ({
  SecurityImpactPreview: ({ receiptId, onInspected }: { receiptId: string; onInspected: () => void }) => (
    <button type="button" onClick={onInspected}>inspect {receiptId}</button>
  )
}));

const edit: SecurityMasterPendingRevision = {
  revisionId: "rev-1", securityId: "sec-1", state: "Draft", actor: "analyst.a", draftedBy: "analyst.a",
  createdAt: "2026-11-24T10:00:00Z", updatedAt: "2026-11-24T10:00:00Z", effectiveFrom: "2026-03-01T00:00:00Z",
  fieldPath: "assetSpecificTerms.couponRate", fieldValue: "4.25", justification: "Per term sheet.",
  fundProfileId: "fund-1", baseVersion: 3, ageHours: 1
};
const creation: SecurityMasterPendingRevision = {
  ...edit, revisionId: "rev-new", securityId: "sec-new", fieldPath: "security.create",
  fieldValue: "{\"Security\":{\"AssetClass\":\"Bond\"}}", proposedSummary: "New Bond: Acme 5% 2031 (Isin US0378331005)"
};
const openEnded: SecurityCorrectionWindow = {
  securityId: "sec-1", revisionId: "rev-1", fieldPath: edit.fieldPath, governsFrom: "2026-03-01T00:00:00Z", governsUntil: null,
  endedByVersion: null, approvedValue: "4.25", valueAfterEnd: null, otherTermsRestated: []
};
const bounded: SecurityCorrectionWindow = {
  ...openEnded, governsUntil: "2026-07-01T00:00:00Z", endedByVersion: 4, valueAfterEnd: "6", otherTermsRestated: ["callSchedule"]
};

/** A server holding one revision: each lifecycle command moves it, as the inbox read then reports. */
function server(initial: SecurityMasterPendingRevision, window: SecurityCorrectionWindow = openEnded, workflowPatch: object = {}, publishPatch: object = {}) {
  let rows = [initial];
  const move = (patch: Partial<SecurityMasterPendingRevision>) => { rows = [{ ...rows[0], ...patch }]; };
  const service = {
    listWorkflows: vi.fn().mockResolvedValue([
      { workflowId: "wf-1", periodId: "2026-06", brokerSource: "custodian", status: "ApprovalPending", version: 5 },
      { workflowId: "wf-0", periodId: "2026-05", brokerSource: "custodian", status: "Closed", version: 9 }
    ]),
    getWorkflow: vi.fn().mockResolvedValue({ workflowId: "wf-1", version: 5, reportPackReadiness: { reportPackId: "rp-1" }, ...workflowPatch }),
    getWindow: vi.fn().mockResolvedValue(window),
    createImpact: vi.fn().mockResolvedValue({ contentSha256: "receipt-1" }),
    submit: vi.fn(async () => { move({ state: "Submitted", workflowId: "wf-1" }); }),
    approve: vi.fn(async () => { move({ state: "Approved", impactReceiptId: initial.fieldPath === "security.create" ? null : "receipt-1" }); }),
    publish: vi.fn(async () => {
      rows = [];
      return { securityId: initial.securityId, revisionId: initial.revisionId, newVersion: 5, ...publishPatch };
    }),
    updateField: vi.fn().mockResolvedValue({})
  };
  const onOpenSecurity = vi.fn();
  const mount = () => render(<SecurityMasterReviewInboxPanel load={() => Promise.resolve(rows)} onOpenSecurity={onOpenSecurity}
    reviewService={service as unknown as Partial<SecurityRevisionReviewService>} />);
  return { service, mount, onOpenSecurity };
}

const open = async () => userEvent.click(await screen.findByRole("button", { name: "Open" }));

describe("SecurityRevisionReview", () => {
  it("takes a new security from draft to published although no record exists yet", async () => {
    const { service, mount, onOpenSecurity } = server(creation);
    const maker = mount();
    expect(await screen.findByText("New security")).toBeInTheDocument();
    await open();
    expect(onOpenSecurity).not.toHaveBeenCalled();
    expect(await screen.findByRole("heading", { name: creation.proposedSummary! })).toBeInTheDocument();

    await userEvent.selectOptions(await screen.findByLabelText("Approval workflow"), await screen.findByRole("option", { name: /2026-06/ }));
    expect(screen.queryByRole("option", { name: /2026-05/ })).not.toBeInTheDocument();
    await userEvent.type(screen.getByLabelText("Independent reviewer"), "analyst.b");
    await userEvent.click(await screen.findByRole("button", { name: "Submit for approval" }));
    expect(service.submit).toHaveBeenCalledWith("sec-new", {
      revisionId: "rev-new", workflowId: "wf-1", expectedWorkflowVersion: 5, reviewer: "analyst.b", reportPackId: "rp-1", fundProfileId: "fund-1"
    });
    maker.unmount();

    // The second person starts from the inbox and types nothing but the reason.
    mount();
    await open();
    await userEvent.type(await screen.findByLabelText("Approval rationale"), "Matches the prospectus.");
    await userEvent.click(await screen.findByRole("button", { name: "Approve" }));
    expect(service.approve).toHaveBeenCalledWith("sec-new", {
      revisionId: "rev-new", workflowId: "wf-1", expectedWorkflowVersion: 5, rationale: "Matches the prospectus.", reportPackId: "rp-1"
    });
    await userEvent.click(await screen.findByRole("button", { name: "Publish" }));
    expect(await screen.findByText("Published as version 5.")).toBeInTheDocument();
    expect(screen.getByText("Restatement status unavailable.")).toBeInTheDocument();
    expect(service.getWindow).not.toHaveBeenCalled();
    expect(service.createImpact).not.toHaveBeenCalled();
  });

  it.each([
    [true, 0, "Restatement required.", "Review the affected period in Reporting."],
    [true, 1, "Restatement required.", "1 report pack proposed for review."],
    [true, 2, "Restatement required.", "2 report packs proposed for review."],
    [false, 0, "No restatement required.", ""]
  ] as const)("keeps the publish decision after the inbox refresh (%s, %i candidates)", async (required, count, decision, detail) => {
    const { service, mount } = server({ ...edit, state: "Approved" }, openEnded, {}, {
      restatementRequired: required, restatementCandidates: Array.from({ length: count }, () => ({}))
    });
    mount();
    await open();
    const button = screen.getByRole("button", { name: "Publish" });
    await waitFor(() => expect(button).toBeEnabled());
    await userEvent.click(button);
    const notice = (await screen.findByText(decision)).closest('[role="status"]');
    expect(notice).toHaveFocus();
    expect(notice).toHaveTextContent("Published as version 5.");
    if (detail) expect(notice).toHaveTextContent(detail);
    expect(notice).not.toHaveTextContent("0 report");
    expect(service.updateField).not.toHaveBeenCalled();
  });

  it("leaves focus on another control chosen while awaiting publication", async () => {
    const { service, mount } = server({ ...edit, state: "Approved" });
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => { finish = resolve; });
    service.publish.mockImplementationOnce(async () => {
      await pending;
      return { securityId: edit.securityId, revisionId: edit.revisionId, newVersion: 5 };
    });
    mount();
    await open();
    const publish = screen.getByRole("button", { name: "Publish" });
    await waitFor(() => expect(publish).toBeEnabled());
    await userEvent.click(publish);
    const close = screen.getByRole("button", { name: "Close review" });
    close.focus();
    finish();
    expect(await screen.findByText("Restatement status unavailable.")).toBeVisible();
    expect(close).toHaveFocus();
  });

  it("does not confirm a publication for a different revision", async () => {
    const { service, mount } = server({ ...edit, state: "Approved" });
    service.publish.mockResolvedValueOnce({ securityId: edit.securityId, revisionId: "another", newVersion: 5 });
    mount();
    await open();
    const button = screen.getByRole("button", { name: "Publish" });
    await waitFor(() => expect(button).toBeEnabled());
    await userEvent.click(button);
    expect(await screen.findByRole("alert")).toHaveTextContent(/could not confirm publication/i);
    expect(screen.queryByText(/Published as version/)).not.toBeInTheDocument();
  });

  it("asks for current impact evidence and the end date before a bounded correction is approved, then carries it forward", async () => {
    const { service, mount, onOpenSecurity } = server({ ...edit, state: "Submitted", workflowId: "wf-1" }, bounded);
    mount();
    await open();
    // Opening the revision stays in the review; its security opens from its own button.
    expect(onOpenSecurity).not.toHaveBeenCalled();
    expect(screen.getByRole("button", { name: "Open security" })).toBeInTheDocument();
    const notice = await screen.findByRole("note", { name: "How long this correction applies" });
    expect(notice).toHaveTextContent("Version 4 takes over");
    expect(screen.getByText(/callSchedule/)).toBeInTheDocument();

    await userEvent.type(screen.getByLabelText("Approval rationale"), "Agreed.");
    expect(screen.getByRole("button", { name: "Approve" })).toBeDisabled();
    await userEvent.click(screen.getByRole("checkbox"));
    expect(screen.getByRole("button", { name: "Approve" })).toBeDisabled();
    await userEvent.click(screen.getByRole("button", { name: "Create impact evidence" }));
    await userEvent.click(await screen.findByRole("button", { name: "inspect receipt-1" }));
    await userEvent.click(screen.getByRole("button", { name: "Approve" }));
    expect(service.approve).toHaveBeenCalledWith("sec-1", expect.objectContaining({
      impactReceiptId: "receipt-1", acknowledgedGovernsUntil: bounded.governsUntil
    }));

    // Publication is a separate decision: the end date and the evidence are looked at again.
    expect(await screen.findByRole("button", { name: "Publish" })).toBeDisabled();
    await userEvent.click(await screen.findByRole("checkbox"));
    await userEvent.click(await screen.findByRole("button", { name: "inspect receipt-1" }));
    await userEvent.click(screen.getByRole("button", { name: "Publish" }));
    await userEvent.click(await screen.findByRole("button", { name: "Carry the value forward as a new draft" }));
    expect(service.updateField).toHaveBeenCalledWith("sec-1", expect.objectContaining({
      expectedVersion: 5, fieldPath: edit.fieldPath, newValue: "4.25", effectiveFrom: bounded.governsUntil, fundProfileId: "fund-1"
    }));
    expect(await screen.findByText(/follow-on draft is in the inbox/)).toBeInTheDocument();
  });

  it("shows the author why they cannot approve", async () => {
    const { mount } = server({ ...edit, state: "Submitted", workflowId: "wf-1" }, openEnded,
      { approverSeparation: { canDecide: false, reason: "You submitted this change.", reviewer: "analyst.a" } });
    mount();
    await open();
    expect(await screen.findByText("You submitted this change.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Approve" })).toBeDisabled();
  });

  it("re-reads the end date when the server says it moved", async () => {
    const { service, mount } = server({ ...edit, state: "Approved", workflowId: "wf-1", impactReceiptId: null }, bounded);
    service.publish.mockRejectedValueOnce(new ApiError({
      status: 409, path: "/publish", responseBody: JSON.stringify({ error: "correction-window-unacknowledged", message: "It now ends on 2026-05-01." })
    }));
    mount();
    await open();
    await userEvent.click(await screen.findByRole("checkbox"));
    await userEvent.click(screen.getByRole("button", { name: "Publish" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("It now ends on 2026-05-01.");
    expect(screen.queryByText(/restatement required|Published as version/i)).not.toBeInTheDocument();
    await waitFor(() => expect(service.getWindow).toHaveBeenCalledTimes(2));
    expect(await screen.findByRole("checkbox")).not.toBeChecked();
  });
});
