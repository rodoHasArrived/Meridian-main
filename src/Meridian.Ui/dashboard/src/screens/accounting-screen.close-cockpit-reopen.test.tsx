import { act, render, renderHook, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { describe, expect, it, vi } from "vitest";
import { AccountingClosePeriodReopenButton, AccountingClosePeriodReopenForm } from "./accounting-screen.close-cockpit-reopen";
import {
  buildClosePeriodReopenRequest,
  createAccountingClosePeriodReopenDraft,
  parseClosePeriodReopenEvidenceLinks,
  useAccountingClosePeriodReopenViewModel,
  validateClosePeriodReopenDraft,
  type AccountingClosePeriodReopenOptions
} from "./accounting-screen.close-cockpit.reopen";
import type { ClosePeriodPlan, ClosePeriodReopenResult, OperationsContinuityWorkflow } from "@/types";

const workflow = { workflowId: "workflow-close-9", version: 4 } as OperationsContinuityWorkflow;
const lockedPlan = { closePlanId: "plan-9", periodId: "2026-06", workflowVersion: 7, isPeriodLocked: true } as ClosePeriodPlan;
const completeDraft = {
  rationale: "Custodian restatement",
  incidentId: "INC-9",
  justification: "Material to NAV",
  approvalReference: "APR-9",
  impactSummary: "Two journals restated",
  evidenceLinks: "evidence/a, evidence/b\nevidence/a"
};

function Harness(props: Omit<AccountingClosePeriodReopenOptions, "setClosePlan" | "closePlan"> & { initialPlan: ClosePeriodPlan }) {
  const [plan, setPlan] = useState<ClosePeriodPlan | null>(props.initialPlan);
  const reopen = useAccountingClosePeriodReopenViewModel({ ...props, closePlan: plan, setClosePlan: setPlan });
  return (
    <div>
      <p>{plan?.isPeriodLocked ? "locked" : "open"}</p>
      <AccountingClosePeriodReopenButton reopen={reopen} />
      <AccountingClosePeriodReopenForm reopen={reopen} />
    </div>
  );
}

describe("close period reopen", () => {
  it("requires every governed field and at least one evidence link", () => {
    expect(validateClosePeriodReopenDraft(createAccountingClosePeriodReopenDraft())).toBe(
      "Enter rationale, incident ID, justification, approval reference, impact summary, at least one evidence link before confirming the reopen."
    );
    expect(validateClosePeriodReopenDraft({ ...completeDraft, evidenceLinks: " \n " })).toContain("at least one evidence link");
    expect(validateClosePeriodReopenDraft(completeDraft)).toBeNull();
    expect(parseClosePeriodReopenEvidenceLinks(completeDraft.evidenceLinks)).toEqual(["evidence/a", "evidence/b"]);
  });

  it("asks one person running a book for a reason only and says the reopen is self-attested", async () => {
    const reopenClosePeriod = vi.fn(async () => ({ isReopened: true, plan: { ...lockedPlan, isPeriodLocked: false }, issues: [] }));
    const user = userEvent.setup();
    render(<Harness singlePerson workflow={workflow} initialPlan={lockedPlan} reopenClosePeriod={reopenClosePeriod} otherActionBusy={false} />);
    await user.click(screen.getByRole("button", { name: /Reopen period/ }));
    expect(screen.queryByLabelText("Approval reference")).not.toBeInTheDocument();
    expect(screen.getByText(/Self-attested, not independently reviewed/)).toBeInTheDocument();
    const confirm = screen.getByRole("button", { name: /Confirm reopen period/ });
    expect(confirm).toBeDisabled();

    await user.type(screen.getByLabelText("Reason for reopening"), "Missing dividend");
    await user.click(confirm);

    expect(reopenClosePeriod).toHaveBeenCalledWith(expect.objectContaining({ rationale: "Missing dividend", approvalReference: "", evidenceLinks: [] }));
    expect(await screen.findByText("open")).toBeInTheDocument();
  });

  it("builds the request from the close plan version and trimmed operator text", () => {
    expect(buildClosePeriodReopenRequest(workflow, lockedPlan, { ...completeDraft, incidentId: "  INC-9 " })).toEqual({
      workflowId: "workflow-close-9",
      expectedWorkflowVersion: 7,
      actor: "browser-accounting-controller",
      role: "Controller",
      rationale: "Custodian restatement",
      incidentId: "INC-9",
      justification: "Material to NAV",
      approvalReference: "APR-9",
      impactSummary: "Two journals restated",
      evidenceLinks: ["evidence/a", "evidence/b"],
      correlationId: "close-period-reopen:workflow-close-9:2026-06",
      actionOrigin: "HumanOperator"
    });
  });

  it("disables reopen for an open period or a missing service", () => {
    const open = renderHook(() => useAccountingClosePeriodReopenViewModel({
      workflow, closePlan: { ...lockedPlan, isPeriodLocked: false }, setClosePlan: vi.fn(), reopenClosePeriod: vi.fn(), otherActionBusy: false
    }));
    expect(open.result.current.disabledReason).toBe("Only a locked close period can be reopened.");
    const missing = renderHook(() => useAccountingClosePeriodReopenViewModel({
      workflow, closePlan: lockedPlan, setClosePlan: vi.fn(), otherActionBusy: false
    }));
    expect(missing.result.current.disabledReason).toBe("Period reopen is not available in this session.");
    act(() => missing.result.current.begin());
    expect(missing.result.current.armed).toBe(false);
  });

  it("surfaces server issues in the status banner and keeps the record armed", async () => {
    const result: ClosePeriodReopenResult = {
      isReopened: false,
      plan: null,
      issues: [{ code: "reopen.evidence", severity: "Critical", message: "Reopen evidence is not retained." } as ClosePeriodReopenResult["issues"][number]]
    };
    const reopenClosePeriod = vi.fn(async () => result);
    const user = userEvent.setup();
    render(<Harness workflow={workflow} initialPlan={lockedPlan} reopenClosePeriod={reopenClosePeriod} otherActionBusy={false} />);

    await user.click(screen.getByRole("button", { name: /Reopen period/ }));
    const confirm = screen.getByRole("button", { name: /Confirm reopen period/ });
    expect(confirm).toBeDisabled();
    for (const [label, value] of [
      ["Incident ID", "INC-9"], ["Approval reference", "APR-9"], ["Rationale", "Restatement"],
      ["Justification", "Material"], ["Impact summary", "Two journals"], ["Evidence links (one per line)", "evidence/a"]
    ]) {
      await user.type(screen.getByLabelText(label), value);
    }
    expect(confirm).toBeEnabled();
    await user.click(confirm);

    expect(reopenClosePeriod).toHaveBeenCalledOnce();
    expect(await screen.findByRole("alert")).toHaveTextContent("Close period reopen blocked by 1 critical issue. Reopen evidence is not retained.");
    expect(screen.getByRole("form", { name: "Reopen close period record" })).toBeInTheDocument();
    expect(screen.getByText("locked")).toBeInTheDocument();
  });

  it("applies the returned plan on success and shows server errors from a rejected request", async () => {
    const reopenClosePeriod = vi.fn()
      .mockRejectedValueOnce(new Error("The close workflow version changed."))
      .mockResolvedValueOnce({ isReopened: true, plan: { ...lockedPlan, isPeriodLocked: false }, issues: [] });
    const user = userEvent.setup();
    render(<Harness workflow={workflow} initialPlan={lockedPlan} reopenClosePeriod={reopenClosePeriod} otherActionBusy={false} />);
    await user.click(screen.getByRole("button", { name: /Reopen period/ }));
    for (const [label, value] of [
      ["Incident ID", "I"], ["Approval reference", "A"], ["Rationale", "R"], ["Justification", "J"], ["Impact summary", "S"], ["Evidence links (one per line)", "e"]
    ]) {
      await user.type(screen.getByLabelText(label), value);
    }

    await user.click(screen.getByRole("button", { name: /Confirm reopen period/ }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The close workflow version changed.");

    await user.click(screen.getByRole("button", { name: /Confirm reopen period/ }));
    expect(await screen.findByRole("status")).toHaveTextContent("Reopened close period 2026-06.");
    expect(screen.getByText("open")).toBeInTheDocument();
    expect(screen.queryByRole("form", { name: "Reopen close period record" })).not.toBeInTheDocument();
  });
});
