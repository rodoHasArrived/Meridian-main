import { useState } from "react";
import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { ApiError } from "@/lib/api-errors";
import { DecisionReviewDialog } from "./decision-review";
import {
  classifyDecisionFailure,
  IDLE_DECISION_REVIEW,
  resolveDecisionReviewGate,
  type DecisionReviewOutcome,
  type DecisionReviewSeparation
} from "./decision-review.view-model";

function Harness({
  initialOutcome = IDLE_DECISION_REVIEW,
  separation = null,
  rationaleRequired = true,
  onConfirm = vi.fn(),
  onReviewCurrent
}: {
  initialOutcome?: DecisionReviewOutcome;
  separation?: DecisionReviewSeparation | null;
  rationaleRequired?: boolean;
  onConfirm?: (rationale: string) => void;
  onReviewCurrent?: () => void;
}) {
  const [open, setOpen] = useState(false);
  const [rationale, setRationale] = useState("");
  return (
    <>
      <button type="button" onClick={() => setOpen(true)}>Approve template</button>
      <DecisionReviewDialog
        open={open}
        onClose={() => setOpen(false)}
        title="Approve template"
        description="Review the template before approving it."
        subject={[
          { label: "Template", value: "Investor statement", kind: "text" },
          { label: "Version", value: "v3", kind: "code" }
        ]}
        consequence={{ statements: ["Approved templates can be used for new report runs."] }}
        rationale={{ label: "Rationale", value: rationale, onChange: setRationale, required: rationaleRequired }}
        separation={separation}
        confirmLabel="Approve template v3"
        onConfirm={() => onConfirm(rationale)}
        outcome={initialOutcome}
        onReviewCurrent={onReviewCurrent}
      />
    </>
  );
}

describe("DecisionReviewDialog", () => {
  it("shows subject and consequence, and blocks confirm until a rationale is typed", async () => {
    const onConfirm = vi.fn();
    const user = userEvent.setup();
    render(<Harness onConfirm={onConfirm} />);

    await user.click(screen.getByRole("button", { name: "Approve template" }));
    const dialog = screen.getByRole("dialog", { name: "Approve template" });
    expect(within(dialog).getByTestId("decision-review-subject")).toHaveTextContent("Investor statement");
    expect(within(dialog).getByTestId("decision-review-consequence")).toHaveTextContent("Approved templates can be used");

    const rationale = within(dialog).getByRole("textbox", { name: "Rationale (required)" });
    expect(rationale).toHaveValue("");
    const confirm = within(dialog).getByRole("button", { name: "Approve template v3" });
    expect(confirm).toBeDisabled();
    expect(dialog).toHaveTextContent("Enter a rationale before confirming.");

    await user.type(rationale, "Matches the signed-off layout.");
    await user.click(confirm);
    expect(onConfirm).toHaveBeenCalledExactlyOnceWith("Matches the signed-off layout.");
  });

  it("closes on Escape without confirming and returns focus to the trigger", async () => {
    const onConfirm = vi.fn();
    const user = userEvent.setup();
    render(<Harness onConfirm={onConfirm} />);

    const trigger = screen.getByRole("button", { name: "Approve template" });
    await user.click(trigger);
    await user.keyboard("{Escape}");

    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(trigger).toHaveFocus();
    expect(onConfirm).not.toHaveBeenCalled();
  });

  it("disables confirm with the server's separation reason", async () => {
    const user = userEvent.setup();
    render(<Harness rationaleRequired={false} separation={{ allowed: false, reason: "The template author cannot approve it." }} />);

    await user.click(screen.getByRole("button", { name: "Approve template" }));
    const confirm = screen.getByRole("button", { name: "Approve template v3" });
    expect(confirm).toBeDisabled();
    expect(confirm).toHaveAccessibleDescription("The template author cannot approve it.");
  });

  it("shows a stale review with both versions and offers the current one", async () => {
    const onReviewCurrent = vi.fn();
    const user = userEvent.setup();
    render(<Harness
      initialOutcome={{ kind: "stale", reviewedVersion: "v3", currentVersion: "v4", detail: "" }}
      onReviewCurrent={onReviewCurrent}
    />);

    await user.click(screen.getByRole("button", { name: "Approve template" }));
    expect(screen.getByTestId("decision-review-stale")).toHaveTextContent("Reviewed v3, current v4.");
    expect(screen.getByRole("button", { name: "Approve template v3" })).toBeDisabled();
    await user.click(screen.getByRole("button", { name: "Review current version" }));
    expect(onReviewCurrent).toHaveBeenCalledOnce();
  });

  it("shows a refusal and keeps confirm disabled", async () => {
    const user = userEvent.setup();
    render(<Harness rationaleRequired={false} initialOutcome={{ kind: "denied", reason: "The run approver cannot release the same run." }} />);

    await user.click(screen.getByRole("button", { name: "Approve template" }));
    expect(screen.getByTestId("decision-review-denied")).toHaveTextContent("The run approver cannot release the same run.");
    expect(screen.getByRole("button", { name: "Approve template v3" })).toBeDisabled();
  });

  it("replaces the form with a focused receipt once the decision is recorded", async () => {
    const user = userEvent.setup();
    render(<Harness initialOutcome={{
      kind: "recorded",
      summary: "The approval was recorded.",
      receipt: [{ label: "Decision", value: "Approved", kind: "text" }]
    }} />);

    await user.click(screen.getByRole("button", { name: "Approve template" }));
    const receipt = screen.getByTestId("decision-review-receipt");
    expect(receipt).toHaveTextContent("The approval was recorded.");
    expect(receipt).toHaveFocus();
    expect(screen.queryByRole("textbox")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Approve template v3" })).not.toBeInTheDocument();
  });

  it("has no accessibility violations while open", async () => {
    const user = userEvent.setup();
    const { container } = render(<Harness separation={{ allowed: true, reason: "Authorized by the current server state." }} />);
    await user.click(screen.getByRole("button", { name: "Approve template" }));
    expect((await axe(container)).violations).toEqual([]);
  });
});

describe("decision review view model", () => {
  const consequence = { statements: ["x"] };

  it("orders the gate: pending, stale, denied, separation, consequence, rationale", () => {
    const rationale = { label: "Reason", value: " ", onChange: () => undefined, required: true };
    expect(resolveDecisionReviewGate({ outcome: IDLE_DECISION_REVIEW, consequence, rationale }).blockedReason)
      .toBe("Enter a reason before confirming.");
    expect(resolveDecisionReviewGate({
      outcome: IDLE_DECISION_REVIEW,
      consequence: { statements: [], blockedReason: "Load the review first." },
      rationale
    }).blockedReason).toBe("Load the review first.");
    expect(resolveDecisionReviewGate({
      outcome: IDLE_DECISION_REVIEW, consequence, rationale, separation: { allowed: false, reason: "Not you." }
    })).toEqual({ blockedReason: "Not you.", blockedBySeparation: true });
    expect(resolveDecisionReviewGate({ outcome: IDLE_DECISION_REVIEW, consequence }).blockedReason).toBeNull();
  });

  it("classifies 409 as stale, 403 as denied, and the rest as failed", () => {
    const conflict = new ApiError({ path: "/x", status: 409, detail: "Version moved." });
    const forbidden = new ApiError({ path: "/x", status: 403, detail: "The run approver cannot release the same run." });
    const invalid = new ApiError({ path: "/x", status: 400, detail: "Template is not submitted." });

    expect(classifyDecisionFailure(conflict, { fallback: "Failed.", reviewedVersion: "v3" }))
      .toMatchObject({ kind: "stale", reviewedVersion: "v3", currentVersion: null });
    expect(classifyDecisionFailure(forbidden, { fallback: "Failed." }))
      .toEqual({ kind: "denied", reason: "The run approver cannot release the same run." });
    expect(classifyDecisionFailure(invalid, { fallback: "Failed." }).kind).toBe("failed");
    expect(classifyDecisionFailure(invalid, { fallback: "Failed.", deniedStatuses: [400, 403] }).kind).toBe("denied");
    expect(classifyDecisionFailure(new Error("offline"), { fallback: "Failed." }))
      .toEqual({ kind: "failed", message: "offline" });
  });
});
