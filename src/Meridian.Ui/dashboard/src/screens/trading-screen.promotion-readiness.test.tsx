import { describe, expect, it, vi } from "vitest";
import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import type { PromotionApprovalReadiness } from "@/types";
import { emptyPromotionGateForm, livePromotionApprovalChecklist, type PromotionGateForm } from "@/screens/trading-screen.promotion-evidence";
import {
  buildPromotionReadinessDraft,
  buildPromotionReadinessPanel,
  humanizePromotionItem,
  isPromotionApprovalReadiness,
  promotionReadinessDraftKey
} from "@/screens/trading-screen.promotion-readiness";
import { PromotionReadinessPanel } from "@/screens/trading-screen.promotion-readiness-panel";

const form: PromotionGateForm = {
  ...emptyPromotionGateForm,
  runId: "run-paper-1",
  approvedBy: "operator-1",
  approvalReason: "Reviewed",
  evidenceReferences: "DK1_TRUST_PACKET_REVIEWED:evidence-vault/dk1\nRUN_LINEAGE_REVIEWED:"
};

const blocked: PromotionApprovalReadiness = {
  runId: "run-paper-1",
  found: true,
  sourceMode: "Paper",
  targetMode: "Live",
  canApprove: false,
  firstBlocker: "Paper -> Live promotion requires an active AllowLivePromotion manual override.",
  gates: [
    { code: "SOURCE_RUN", label: "Source run", status: "Passed", reasons: [] },
    { code: "EXECUTION_CONTROLS", label: "Execution controls", status: "Blocked", reasons: ["Paper -> Live promotion requires an active AllowLivePromotion manual override."] }
  ],
  items: [
    { item: "DK1_TRUST_PACKET_REVIEWED", acknowledged: true, evidence: "Accepted", evidenceReference: "DK1_TRUST_PACKET_REVIEWED:evidence-vault/dk1", problems: [], ready: true },
    { item: "RUN_LINEAGE_REVIEWED", acknowledged: true, evidence: "Invalid", evidenceReference: "RUN_LINEAGE_REVIEWED:", problems: ["must include retained evidence after ':'"], ready: false },
    { item: "PAPER_EXECUTION_MODEL_REVIEWED", acknowledged: true, evidence: "Missing", evidenceReference: null, problems: [], ready: false }
  ],
  unusedEvidenceReferences: ["NOTE:ignored"],
  checkedAt: "2026-12-20T15:30:02Z"
};

const ready: PromotionApprovalReadiness = {
  ...blocked,
  canApprove: true,
  firstBlocker: null,
  gates: [{ code: "SOURCE_RUN", label: "Source run", status: "Passed", reasons: [] }],
  items: [blocked.items[0]],
  unusedEvidenceReferences: []
};

describe("promotion readiness view model", () => {
  it("sends the draft Confirm promote would send, acknowledging every item the server may require", () => {
    const draft = buildPromotionReadinessDraft(form, null);

    expect(draft.runId).toBe("run-paper-1");
    expect(draft.evidenceReferences).toEqual(["DK1_TRUST_PACKET_REVIEWED:evidence-vault/dk1", "RUN_LINEAGE_REVIEWED:"]);
    expect(draft.approvalChecklist).toEqual(livePromotionApprovalChecklist);
    expect(draft.approvalChecklist).toContain("PAPER_EXECUTION_MODEL_REVIEWED");
  });

  it("counts blocked gates and unready items, and words each item's next step", () => {
    const key = promotionReadinessDraftKey(buildPromotionReadinessDraft(form, null));
    const model = buildPromotionReadinessPanel({ runId: " run-paper-1 ", readiness: blocked, checkedKey: key, currentKey: key, busy: false, errorText: null });

    expect(model.phase).toBe("blocked");
    expect(model.outstandingCount).toBe(3);
    expect(model.title).toBe("3 things would refuse this approval");
    expect(model.detail).toBe("First refusal: Paper -> Live promotion requires an active AllowLivePromotion manual override.");
    expect(model.items.map((item) => [item.label, item.evidenceLabel, item.detail])).toEqual([
      ["DK1 data trust", "Accepted", null],
      ["Run lineage", "Refused", "must include retained evidence after ':'"],
      ["Paper execution model", "No reference", "Add PAPER_EXECUTION_MODEL_REVIEWED:<retained reference> to the evidence references."]
    ]);
    expect(model.unusedEvidenceReferences).toEqual(["NOTE:ignored"]);
  });

  it("does not present an answer for an earlier draft as current", () => {
    const model = buildPromotionReadinessPanel({ runId: "run-paper-1", readiness: ready, checkedKey: "earlier", currentKey: "now", busy: false, errorText: null });

    expect(model.phase).toBe("stale");
    expect(model.tone).toBe("warning");
    expect(model.title).toBe("The draft changed after this check");
  });

  it("says ready is not approved", () => {
    const model = buildPromotionReadinessPanel({ runId: "run-paper-1", readiness: ready, checkedKey: "k", currentKey: "k", busy: false, errorText: null });

    expect(model.phase).toBe("ready");
    expect(model.detail).toContain("This is not an approval");
  });

  it("drops an answer for another run, and shows no answer after a failed check", () => {
    const otherRun = buildPromotionReadinessPanel({ runId: "run-2", readiness: ready, checkedKey: "k", currentKey: "k", busy: false, errorText: null });
    const failed = buildPromotionReadinessPanel({ runId: "run-paper-1", readiness: ready, checkedKey: "k", currentKey: "k", busy: false, errorText: "Service unavailable." });
    const noRun = buildPromotionReadinessPanel({ runId: "  ", readiness: null, checkedKey: null, currentKey: "k", busy: false, errorText: null });

    expect(otherRun.phase).toBe("idle");
    expect(otherRun.items).toEqual([]);
    expect(failed.phase).toBe("error");
    expect(failed.items).toEqual([]);
    expect(failed.detail).toContain("No approval readiness is known");
    expect(noRun.canCheck).toBe(false);
    expect(noRun.checkDisabledReason).toBe("Enter a run id to check its approval.");
  });

  it("labels an item it has no name for, and refuses a malformed answer", () => {
    expect(humanizePromotionItem("NEW_CONTROL_REVIEWED")).toBe("New control");
    expect(isPromotionApprovalReadiness({ runId: "r", canApprove: true })).toBe(false);
    expect(isPromotionApprovalReadiness(undefined)).toBe(false);
    expect(isPromotionApprovalReadiness(ready)).toBe(true);
  });
});

describe("PromotionReadinessPanel", () => {
  it("posts the current draft and lists what the server would refuse", async () => {
    const check = vi.fn().mockResolvedValue(blocked);
    render(<PromotionReadinessPanel form={form} evaluation={null} check={check} />);

    expect(screen.getByRole("status", { name: "Approval readiness result" })).toHaveTextContent("Approval not checked");
    await userEvent.click(screen.getByRole("button", { name: "Check this approval" }));

    await waitFor(() => expect(screen.getByRole("status", { name: "Approval readiness result" })).toHaveTextContent("3 things would refuse this approval"));
    expect(check).toHaveBeenCalledTimes(1);
    expect(check.mock.calls[0][0]).toMatchObject({ runId: "run-paper-1", approvalChecklist: livePromotionApprovalChecklist });
    const gates = screen.getByRole("list", { name: "Approval gates" });
    expect(within(gates).getByText("Execution controls")).toBeInTheDocument();
    const table = screen.getByRole("table", { name: "Approval checklist evidence" });
    expect(within(table).getByText("Paper execution model")).toBeInTheDocument();
    expect(within(table).getByText("must include retained evidence after ':'")).toBeInTheDocument();
    expect(screen.getByText(/Not filed under a required item/u)).toHaveTextContent("NOTE:ignored");
  });

  it("marks the answer out of date when the draft changes, and clears it for another run", async () => {
    const check = vi.fn().mockResolvedValue(ready);
    const { rerender } = render(<PromotionReadinessPanel form={form} evaluation={null} check={check} />);
    await userEvent.click(screen.getByRole("button", { name: "Check this approval" }));
    await waitFor(() => expect(screen.getByRole("status", { name: "Approval readiness result" })).toHaveTextContent("Nothing would refuse this approval"));

    rerender(<PromotionReadinessPanel form={{ ...form, manualOverrideId: "override-2" }} evaluation={null} check={check} />);
    expect(screen.getByRole("status", { name: "Approval readiness result" })).toHaveTextContent("The draft changed after this check");

    rerender(<PromotionReadinessPanel form={{ ...form, runId: "run-other" }} evaluation={null} check={check} />);
    await waitFor(() => expect(screen.getByRole("status", { name: "Approval readiness result" })).toHaveTextContent("Approval not checked"));
    expect(screen.queryByRole("table", { name: "Approval checklist evidence" })).not.toBeInTheDocument();
  });

  it("says when the answer was computed, and drops it once a decision is written", async () => {
    const check = vi.fn().mockResolvedValue(ready);
    const { rerender } = render(<PromotionReadinessPanel form={form} evaluation={null} check={check} resetToken={null} />);
    await userEvent.click(screen.getByRole("button", { name: "Check this approval" }));
    await waitFor(() => expect(screen.getByRole("status", { name: "Approval readiness result" })).toHaveTextContent("Nothing would refuse this approval"));
    expect(screen.getByText("Checked Dec 20, 2026, 15:30:02 UTC.")).toBeInTheDocument();
    expect(screen.getByRole("status", { name: "Approval readiness result" })).toHaveTextContent("can change afterwards");

    rerender(<PromotionReadinessPanel form={form} evaluation={null} check={check} resetToken={{ level: "success", message: "Promoted." }} />);

    await waitFor(() => expect(screen.getByRole("status", { name: "Approval readiness result" })).toHaveTextContent("Approval not checked"));
    expect(screen.queryByText(/^Checked Dec/u)).not.toBeInTheDocument();
  });

  it("shows a failed check as unknown, not as ready", async () => {
    const check = vi.fn().mockRejectedValue(new Error("Promotion service is not registered."));
    render(<PromotionReadinessPanel form={form} evaluation={null} check={check} />);
    await userEvent.click(screen.getByRole("button", { name: "Check this approval" }));

    const alert = await screen.findByRole("alert", { name: "Approval readiness result" });
    expect(alert).toHaveTextContent("Approval check unavailable");
    expect(alert).toHaveTextContent("No approval readiness is known");
  });

  it("cannot be run without a run id", () => {
    render(<PromotionReadinessPanel form={{ ...form, runId: "" }} evaluation={null} check={vi.fn()} />);

    expect(screen.getByRole("button", { name: /Check this approval/u })).toBeDisabled();
  });
});
