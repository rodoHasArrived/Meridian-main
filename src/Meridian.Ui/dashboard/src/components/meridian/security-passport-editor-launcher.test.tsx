import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { defaultLoadPassport, SecurityPassportEditorLauncher } from "@/components/meridian/security-passport-editor-launcher";
import { createSecurityImpactPreview, getSecurityImpactPreview, type SecurityImpactPreviewReceipt } from "@/lib/api/security-impact-preview.api";

// The cash-flow comparison loads on its own; it stays pending here so these cases cover the receipt.
vi.mock("@/lib/api/security-impact-preview.api", () => ({ getImpactReportReferences: () => new Promise(() => {}), createSecurityImpactPreview: vi.fn(), getSecurityImpactPreview: vi.fn(), getSecurityCashFlowDiff: () => new Promise(() => {}) }));

const SECURITY_ID = "11111111-1111-1111-1111-111111111111";

describe("SecurityPassportEditorLauncher", () => {
  afterEach(() => {
    vi.mocked(createSecurityImpactPreview).mockReset();
    vi.mocked(getSecurityImpactPreview).mockReset();
  });

  it("shows a loading state, then mounts the editor with the fetched version", async () => {
    let resolve: (v: number) => void = () => {};
    const loadVersion = vi.fn().mockReturnValue(new Promise<number>((r) => { resolve = r; }));

    render(<SecurityPassportEditorLauncher securityId={SECURITY_ID} symbol="ACME" assetClass="Equity" loadVersion={loadVersion} />);

    expect(screen.getByRole("status")).toHaveTextContent(/loading passport for acme/i);
    resolve(7);

    await waitFor(() => expect(screen.getByTestId("security-passport-editor")).toBeInTheDocument());
    expect(loadVersion).toHaveBeenCalledWith(SECURITY_ID);
    // The version chip reflects the fetched concurrency token.
    expect(screen.getByText("v7")).toBeInTheDocument();
  });

  it("surfaces a load error without mounting the editor", async () => {
    const loadVersion = vi.fn().mockRejectedValue(new Error("snapshot unavailable"));

    render(<SecurityPassportEditorLauncher securityId={SECURITY_ID} symbol="ACME" loadVersion={loadVersion} />);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(/snapshot unavailable/i);
    expect(screen.queryByTestId("security-passport-editor")).not.toBeInTheDocument();
  });

  it.each([
    [true, "Restatement required."],
    [false, "No restatement required."],
    [null, "Restatement status unavailable."]
  ] as const)("continues a conflict draft and shows the publish decision (%s)", async (required, message) => {
    const user = userEvent.setup();
    const loadPassport = vi.fn().mockResolvedValue({
      version: 7,
      conflicts: [
        {
          conflictId: "k1",
          fieldLabel: "EconomicDefinition.Coupon",
          policyWinnerSource: "golden-copy",
          challengerSource: "vendor-b",
          severity: "High",
          pendingRevisionId: "rev-staged-1",
          pendingRevisionState: "Submitted"
        }
      ]
    });
    const approve = vi.fn().mockResolvedValue({ securityId: SECURITY_ID, revisionId: "rev-staged-1", newVersion: 2, state: "Approved", changeEntry: {} });
    let finishPublish!: () => void;
    const pending = new Promise<void>((resolve) => { finishPublish = resolve; });
    const publish = vi.fn(async () => {
      await pending;
      return { securityId: SECURITY_ID, revisionId: "rev-staged-1", newVersion: 8,
        restatementRequired: required, restatementCandidates: [], invalidatedProjections: [] };
    });

    const receipt: SecurityImpactPreviewReceipt = {
      contentSha256: "d".repeat(64), dependencyFingerprint: "e".repeat(64), securityId: SECURITY_ID, revisionId: "rev-staged-1", canonicalVersion: 7,
      fundProfileId: "reviewed-fund", asOf: "2026-11-14T00:00:00Z", capturedAt: "2026-11-14T00:00:00Z",
      books: { completeness: "Partial", bookIds: [], basis: "Conservative reviewed fund books", issues: [] }, periods: [],
      reports: { completeness: "Unavailable", runIds: [], issues: [] }, before: null, after: null, issues: []
    };
    vi.mocked(createSecurityImpactPreview).mockResolvedValue(receipt);
    vi.mocked(getSecurityImpactPreview).mockResolvedValue(receipt);

    const { rerender } = render(<SecurityPassportEditorLauncher securityId={SECURITY_ID} symbol="ACME" fundProfileId="reviewed-fund"
      loadPassport={loadPassport} service={{ approve, publish }} />);

    expect(await screen.findByText("Awaiting draft rev-staged-1 — resolves when it is published")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /^accept$/i })).toBeDisabled();
    expect(screen.getByRole("button", { name: /override/i })).toBeDisabled();

    await user.click(screen.getByRole("button", { name: "Continue draft" }));
    expect(screen.queryByRole("button", { name: "Continue draft" })).not.toBeInTheDocument();
    // Approval of the continued draft goes through main's retained impact review (#3806).
    fireEvent.change(screen.getByLabelText("Impact economic date (UTC)"), { target: { value: "2026-11-14" } });
    await user.click(screen.getByRole("button", { name: "Refresh impact preview" }));
    expect(createSecurityImpactPreview).toHaveBeenCalledWith(SECURITY_ID, "rev-staged-1", expect.any(String), "reviewed-fund");
    await waitFor(() => expect(screen.getByRole("button", { name: /^approve/i })).toBeEnabled());
    await user.click(screen.getByRole("button", { name: /^approve/i }));
    await waitFor(() => expect(approve).toHaveBeenCalledTimes(1));
    expect(approve.mock.calls[0][1]).toMatchObject({ revisionId: "rev-staged-1", impactReceiptId: receipt.contentSha256 });
    const publishButton = screen.getByRole("button", { name: /^publish/i });
    await waitFor(() => expect(publishButton).toBeEnabled());
    publish.mockRejectedValueOnce(new Error("Publication refused"));
    await user.click(publishButton);
    expect(await screen.findByRole("alert")).toHaveTextContent("Publication refused");
    expect(screen.queryByText(/restatement required|Published as version/i)).not.toBeInTheDocument();
    await user.click(publishButton);
    expect(screen.getByRole("button", { name: "Start a fresh governed draft" })).toBeDisabled();
    await act(async () => { finishPublish(); });
    const status = (await screen.findByText(message)).closest('[role="status"]');
    expect(status).toHaveFocus();
    expect(status).toHaveTextContent("Published as version 8.");
    expect(status).not.toHaveTextContent("0 report");
    expect(publish).toHaveBeenLastCalledWith(SECURITY_ID, { revisionId: "rev-staged-1", impactReceiptId: receipt.contentSha256 });
    expect(publishButton).toBeDisabled();
    rerender(<SecurityPassportEditorLauncher securityId="22222222-2222-2222-2222-222222222222" symbol="BETA" loadVersion={async () => 4} />);
    expect(await screen.findByText("v4")).toBeInTheDocument();
    expect(screen.queryByText(message)).not.toBeInTheDocument();
  });

  it("discards delayed evidence on a failed refresh and when the economic date changes", async () => {
    const user = userEvent.setup();
    const loadPassport = vi.fn().mockResolvedValue({
      version: 7, conflicts: [{
        conflictId: "k1", fieldLabel: "EconomicDefinition.Coupon", policyWinnerSource: "a", challengerSource: "b",
        severity: "High", pendingRevisionId: "rev-1", pendingRevisionState: "Submitted"
      }]
    });
    const receipt: SecurityImpactPreviewReceipt = {
      contentSha256: "d".repeat(64), dependencyFingerprint: "e".repeat(64), securityId: SECURITY_ID, revisionId: "rev-1", canonicalVersion: 7,
      fundProfileId: "reviewed-fund", asOf: "2026-11-14T00:00:00Z", capturedAt: "2026-11-14T00:00:00Z",
      books: { completeness: "Complete", bookIds: [], basis: "Fund books", issues: [] }, periods: [],
      reports: { completeness: "Complete", runIds: [], issues: [] }, before: null, after: null, issues: []
    };
    let deliver!: (item: SecurityImpactPreviewReceipt) => void;
    let reject!: (reason: Error) => void;
    vi.mocked(getSecurityImpactPreview).mockImplementationOnce(() => new Promise(resolve => { deliver = resolve; }))
      .mockResolvedValue(receipt);
    vi.mocked(createSecurityImpactPreview).mockResolvedValueOnce(receipt)
      .mockImplementationOnce(() => new Promise((_, fail) => { reject = fail; })).mockResolvedValue(receipt);
    render(<SecurityPassportEditorLauncher securityId={SECURITY_ID} symbol="ACME" fundProfileId="reviewed-fund" loadPassport={loadPassport} />);
    await user.click(await screen.findByRole("button", { name: "Continue draft" }));
    const refresh = screen.getByRole("button", { name: "Refresh impact preview" });
    const approve = () => screen.getByRole("button", { name: /^approve/i });
    const date = screen.getByLabelText("Impact economic date (UTC)");
    fireEvent.change(date, { target: { value: "2026-11-14" } });
    await user.click(refresh);
    await screen.findByText(/Loading retained impact evidence/);
    await user.click(refresh);
    await act(async () => deliver(receipt));
    await act(async () => reject(new Error("Unavailable")));
    expect(approve()).toBeDisabled();
    expect(screen.queryByText("Retained fund profile: reviewed-fund.")).not.toBeInTheDocument();
    await user.click(refresh);
    await waitFor(() => expect(approve()).toBeEnabled());
    fireEvent.change(date, { target: { value: "2026-12-01" } });
    expect(approve()).toBeDisabled();
    expect(screen.queryByText("Retained fund profile: reviewed-fund.")).not.toBeInTheDocument();
  });

  describe("defaultLoadPassport", () => {
    afterEach(() => vi.unstubAllGlobals());

    const snapshot = {
      securityId: SECURITY_ID,
      retrievedAtUtc: "2026-11-25T00:00:00Z",
      economicDefinition: { version: 9 },
      conflictAssessments: [
        {
          conflict: { conflictId: "k1", securityId: SECURITY_ID, conflictKind: "FieldValue", fieldPath: "EconomicDefinition.Coupon",
            providerA: "golden-copy", valueA: "5.00", providerB: "vendor-b", valueB: "5.25", detectedAt: "2026-11-24T00:00:00Z", status: "Open" },
          currentWinningValue: "5.00", challengerValue: "5.25", currentWinningSource: "golden-copy", challengerSource: "vendor-b",
          recommendation: "PreserveWinner", recommendedResolution: "Keep", recommendedWinner: "golden-copy", impactSeverity: "High",
          impactSummary: "", impactDetail: "", isBulkEligible: false
        }
      ]
    };

    it("reads the version and conflicts from one snapshot, then this security's pending drafts", async () => {
      const fetch = vi
        .fn()
        .mockResolvedValueOnce(new Response(JSON.stringify(snapshot), { status: 200 }))
        .mockResolvedValueOnce(
          new Response(JSON.stringify([{ revisionId: "rev-staged-1", securityId: SECURITY_ID, state: "Draft", actor: "alice", createdAt: "",
            updatedAt: "", fieldPath: "EconomicDefinition.Coupon", fieldValue: "5.25", justification: null, fundProfileId: null, baseVersion: 9,
            ageHours: 1, conflictId: "k1", conflictCandidateSource: "vendor-b" }]), { status: 200 })
        );
      vi.stubGlobal("fetch", fetch);

      const passport = await defaultLoadPassport(SECURITY_ID);

      expect(passport.version).toBe(9);
      expect(passport.conflicts).toEqual([expect.objectContaining({ conflictId: "k1", pendingRevisionId: "rev-staged-1", pendingRevisionState: "Draft" })]);
      expect(passport.notice ?? null).toBeNull();
      expect(fetch).toHaveBeenCalledTimes(2);
      expect(String(fetch.mock.calls[1][0])).toBe(
        `/api/security-master/workbench/revisions?state=Draft%2CSubmitted%2CApproved&securityId=${SECURITY_ID}`
      );
    });

    it("still shows the conflicts, with a notice, when pending drafts cannot be loaded", async () => {
      const fetch = vi
        .fn()
        .mockResolvedValueOnce(new Response(JSON.stringify(snapshot), { status: 200 }))
        .mockResolvedValueOnce(new Response('{"detail":"store offline"}', { status: 503 }));
      vi.stubGlobal("fetch", fetch);

      const passport = await defaultLoadPassport(SECURITY_ID);

      expect(passport.conflicts).toHaveLength(1);
      expect(passport.conflicts[0].pendingRevisionId).toBeUndefined();
      expect(passport.notice).toMatch(/pending drafts could not be loaded/i);
    });

    it("skips the drafts request when there are no open conflicts", async () => {
      const fetch = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ ...snapshot, conflictAssessments: [] }), { status: 200 }));
      vi.stubGlobal("fetch", fetch);

      expect(await defaultLoadPassport(SECURITY_ID)).toEqual({ version: 9, conflicts: [] });
      expect(fetch).toHaveBeenCalledTimes(1);
    });
  });

  it("lets the default unscoped launcher choose a fund, freezes it, and approves only its inspected receipt", async () => {
    const user = userEvent.setup();
    const hash = "a".repeat(64);
    const result = (state: "Draft" | "Submitted" | "Approved") => ({ securityId: SECURITY_ID, revisionId: "revision-1", newVersion: 7, state, changeEntry: {} });
    const updateField = vi.fn().mockResolvedValue(result("Draft"));
    const submit = vi.fn().mockResolvedValue({ ...result("Submitted"), workflowId: "revision-review", newVersion: 2 });
    const approve = vi.fn().mockResolvedValue(result("Approved"));
    const receipt: SecurityImpactPreviewReceipt = {
      contentSha256: hash, dependencyFingerprint: "b".repeat(64), securityId: SECURITY_ID, revisionId: "revision-1", canonicalVersion: 7,
      fundProfileId: "reviewed-fund", asOf: "2026-11-14T00:00:00Z", capturedAt: "2026-11-14T00:00:00Z",
      books: { completeness: "Partial", bookIds: [], basis: "Conservative reviewed fund books", issues: [] }, periods: [],
      reports: { completeness: "Unavailable", runIds: [], issues: [] }, before: null, after: null, issues: []
    };
    vi.mocked(createSecurityImpactPreview).mockResolvedValue(receipt);
    vi.mocked(getSecurityImpactPreview).mockRejectedValueOnce(new Error("retained evidence unavailable"));
    render(<SecurityPassportEditorLauncher securityId={SECURITY_ID} symbol="ACME" loadVersion={async () => 7}
      service={{ updateField, submit, approve }} />);

    await user.type(await screen.findByLabelText("Field path"), "assetSpecificTerms.rateUnit");
    await user.type(screen.getByLabelText("New value"), "Percent");
    await user.type(screen.getByLabelText("Justification (required)"), "Approved vendor field definition");
    expect(screen.getByRole("button", { name: /save draft/i })).toBeDisabled();
    const fund = screen.getByLabelText("Fund profile id (required)");
    await user.type(fund, "reviewed-fund");
    await user.click(screen.getByRole("button", { name: /save draft/i }));
    await waitFor(() => expect(updateField).toHaveBeenCalledWith(SECURITY_ID, expect.objectContaining({ fundProfileId: "reviewed-fund" })));
    expect(fund).toBeDisabled();
    expect(fund).toHaveValue("reviewed-fund");
    await user.click(screen.getByRole("button", { name: /submit for approval/i }));
    await waitFor(() => expect(submit).toHaveBeenCalledWith(SECURITY_ID, expect.objectContaining({ fundProfileId: "reviewed-fund" })));
    expect(screen.getByRole("button", { name: /^approve/i })).toBeDisabled();
    const date = screen.getByLabelText("Impact economic date (UTC)");
    fireEvent.change(date, { target: { value: "2026-11-14" } });
    await user.click(screen.getByRole("button", { name: "Refresh impact preview" }));
    await screen.findByRole("alert");
    expect(createSecurityImpactPreview).toHaveBeenCalledWith(SECURITY_ID, "revision-1", expect.any(String), "reviewed-fund");
    expect(screen.getByRole("button", { name: /^approve/i })).toBeDisabled();

    // A distinct refreshed immutable receipt must be loaded successfully before approval.
    const refreshed = { ...receipt, contentSha256: "c".repeat(64) };
    vi.mocked(createSecurityImpactPreview).mockResolvedValue(refreshed);
    vi.mocked(getSecurityImpactPreview).mockResolvedValue(refreshed);
    await user.click(screen.getByRole("button", { name: "Refresh impact preview" }));
    await screen.findByText("Retained fund profile: reviewed-fund.");
    await waitFor(() => expect(screen.getByRole("button", { name: /^approve/i })).toBeEnabled());
    fireEvent.change(date, { target: { value: "2026-11-15" } });
    expect(screen.queryByText("Retained correction impact")).toBeNull();
    expect(screen.getByRole("button", { name: /^approve/i })).toBeDisabled();

    // A failed refresh must leave neither the previous date nor a late read eligible for approval.
    const replacement = { ...refreshed, asOf: "2026-11-15T00:00:00Z", contentSha256: "e".repeat(64) };
    let finishRead: (value: SecurityImpactPreviewReceipt) => void;
    vi.mocked(createSecurityImpactPreview).mockResolvedValue(replacement);
    vi.mocked(getSecurityImpactPreview).mockImplementationOnce(() => new Promise(resolve => { finishRead = resolve; }));
    await user.click(screen.getByRole("button", { name: "Refresh impact preview" }));
    await screen.findByText("Loading retained impact evidence…");
    expect(date).toBeDisabled();
    const pending = vi.mocked(getSecurityImpactPreview).mock.calls.at(-1)?.[1];
    vi.mocked(createSecurityImpactPreview).mockRejectedValueOnce(new Error("Preview unavailable"));
    await user.click(screen.getByRole("button", { name: "Refresh impact preview" }));
    await screen.findByRole("alert");
    expect(pending?.aborted).toBe(true);
    await act(async () => finishRead(replacement));
    expect(screen.getByRole("button", { name: /^approve/i })).toBeDisabled();
    expect(approve).not.toHaveBeenCalled();
    vi.mocked(getSecurityImpactPreview).mockResolvedValue(replacement);
    await user.click(screen.getByRole("button", { name: "Refresh impact preview" }));
    await waitFor(() => expect(screen.getByRole("button", { name: /^approve/i })).toBeEnabled());
    await user.click(screen.getByRole("button", { name: /^approve/i }));
    await waitFor(() => expect(approve).toHaveBeenCalledWith(SECURITY_ID, expect.objectContaining({ impactReceiptId: replacement.contentSha256 })));
    expect(fund).toBeDisabled();
    expect(date).toBeDisabled();
    expect(screen.getByRole("button", { name: "Refresh impact preview" })).toBeDisabled();
    expect(approve).toHaveBeenCalledExactlyOnceWith(SECURITY_ID, expect.objectContaining({
      workflowId: "revision-review", expectedWorkflowVersion: 2
    }));
  });
});

