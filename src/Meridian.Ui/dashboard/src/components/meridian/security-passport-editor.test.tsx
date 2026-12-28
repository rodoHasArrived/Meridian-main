import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { SecurityPassportEditor, type SecurityPassportWorkbenchService } from "@/components/meridian/security-passport-editor";
import { ApiError } from "@/lib/api-errors";
import type { SecurityMasterEditResult } from "@/lib/api/security-master-workbench.api";

const SECURITY_ID = "11111111-1111-1111-1111-111111111111";

function editResult(overrides: Partial<SecurityMasterEditResult> = {}): SecurityMasterEditResult {
  return {
    securityId: SECURITY_ID,
    revisionId: "rev-1",
    newVersion: 8,
    state: "Draft",
    changeEntry: {
      changeId: "c1",
      streamVersion: 8,
      eventType: "OperatorFieldAnnotation",
      changedAtUtc: "2026-03-15T00:00:00Z",
      effectiveAtUtc: "2026-03-15T00:00:00Z",
      actor: "session.actor",
      origin: "Operator",
      sourceSystem: "operator",
      sourceRecordId: null,
      reason: "x",
      summary: "x",
      changedFields: ["EconomicDefinition.Coupon"],
      changedFieldsSummary: "EconomicDefinition.Coupon"
    },
    ...overrides
  };
}

function renderEditor(service: Partial<SecurityPassportWorkbenchService>) {
  return render(
    <SecurityPassportEditor securityId={SECURITY_ID} symbol="ACME" assetClass="Equity" version={7} trustPosture="Review" fundProfileId="fund-reviewed" service={service} />
  );
}

describe("SecurityPassportEditor", () => {
  it("builds the term picker from the asset-class schema with a typed value control", async () => {
    const user = userEvent.setup();
    const updateField = vi.fn().mockResolvedValue(editResult());
    const getAssetClassDefinition = vi.fn().mockResolvedValue({
      assetClass: "Equity",
      termsVersion: 1,
      lotUnit: "Shares",
      cashFlowBehavior: "Dividends",
      fields: [
        {
          key: "classification",
          fieldPath: "assetSpecificTerms.classification",
          label: "Classification",
          type: "String",
          editor: "Choice",
          group: "Terms",
          order: 0,
          required: false,
          scalarEditable: true,
          choices: ["Common", "Preferred"],
          aliases: []
        },
        {
          key: "preferredTerms",
          fieldPath: "assetSpecificTerms.preferredTerms",
          label: "Preferred terms",
          type: "Object",
          editor: "Json",
          group: "Schedules and structure",
          order: 1,
          required: false,
          scalarEditable: false,
          choices: [],
          aliases: []
        }
      ]
    });
    renderEditor({ updateField, getAssetClassDefinition });

    const termPicker = await screen.findByRole("combobox", { name: "Asset-class term" });
    expect(getAssetClassDefinition).toHaveBeenCalledWith("Equity", expect.anything());
    expect(screen.queryByRole("option", { name: "Preferred terms" })).toBeNull();

    await user.selectOptions(termPicker, "assetSpecificTerms.classification");
    expect(screen.getByPlaceholderText("EconomicDefinition.Coupon")).toHaveValue("assetSpecificTerms.classification");
    await user.selectOptions(screen.getByRole("combobox", { name: "New value" }), "Preferred");
    await user.type(screen.getByPlaceholderText("Vendor confirmation #…"), "Prospectus supplement");
    await user.click(screen.getByRole("button", { name: /save draft/i }));

    await waitFor(() => expect(updateField).toHaveBeenCalledTimes(1));
    expect(updateField.mock.calls[0][1]).toMatchObject({
      fieldPath: "assetSpecificTerms.classification",
      newValue: "Preferred"
    });
  });

  it("saves a draft through the workbench client with the loaded version and advances lifecycle state", async () => {
    const user = userEvent.setup();
    const updateField = vi.fn().mockResolvedValue(editResult());
    renderEditor({ updateField });

    await user.type(screen.getByPlaceholderText("EconomicDefinition.Coupon"), "EconomicDefinition.Coupon");
    await user.type(screen.getByPlaceholderText("Vendor confirmation #…"), "Vendor confirmation 4821");
    await user.click(screen.getByRole("button", { name: /save draft/i }));

    await waitFor(() => expect(updateField).toHaveBeenCalledTimes(1));
    const [calledSecurityId, input] = updateField.mock.calls[0];
    expect(calledSecurityId).toBe(SECURITY_ID);
    expect(input).toMatchObject({ expectedVersion: 7, fieldPath: "EconomicDefinition.Coupon", justification: "Vendor confirmation 4821" });

    // Draft now exists → Submit becomes enabled.
    await waitFor(() => expect(screen.getByRole("button", { name: /submit for approval/i })).toBeEnabled());
  });

  it("shows a non-destructive reload banner on a version conflict", async () => {
    const user = userEvent.setup();
    const updateField = vi.fn().mockRejectedValue(
      new ApiError({ path: "/x", status: 409, responseBody: JSON.stringify({ error: "version-conflict", currentVersion: 9 }) })
    );
    const onReloadRequested = vi.fn();
    render(
      <SecurityPassportEditor
        securityId={SECURITY_ID}
        symbol="ACME"
        version={7}
        fundProfileId="fund-reviewed"
        service={{ updateField }}
        onReloadRequested={onReloadRequested}
      />
    );

    await user.type(screen.getByPlaceholderText("EconomicDefinition.Coupon"), "EconomicDefinition.Coupon");
    await user.type(screen.getByPlaceholderText("Vendor confirmation #…"), "reason");
    await user.click(screen.getByRole("button", { name: /save draft/i }));

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(/version 9/i);
    await user.click(screen.getByRole("button", { name: /reload passport/i }));
    expect(onReloadRequested).toHaveBeenCalledWith(9);
  });

  it("preselects the field a data-quality finding opened the editor for", () => {
    render(
      <SecurityPassportEditor securityId={SECURITY_ID} symbol="ACME" version={7} service={{}}
        initialFieldPath="assetSpecificTerms.couponRate" />
    );
    expect(screen.getByPlaceholderText("EconomicDefinition.Coupon")).toHaveValue("assetSpecificTerms.couponRate");
  });

  it("keeps publish disabled until the revision is approved", () => {
    renderEditor({});
    expect(screen.getByRole("button", { name: /^publish/i })).toBeDisabled();
  });

  it("accepts a source conflict with the policy winner and no deviation acknowledgement", async () => {
    const user = userEvent.setup();
    const resolveConflict = vi.fn().mockResolvedValue({
      conflictId: "k1",
      policyWinnerSource: "golden-copy",
      chosenWinnerSource: "golden-copy",
      isPolicyDeviation: false,
      reason: "Accepted the recommended policy winner.",
      newVersion: 8
    });
    render(
      <SecurityPassportEditor
        securityId={SECURITY_ID}
        symbol="ACME"
        version={7}
        service={{ resolveConflict }}
        conflicts={[{ conflictId: "k1", fieldLabel: "Coupon", policyWinnerSource: "golden-copy", challengerSource: "vendor-a", severity: "High" }]}
      />
    );

    await user.click(screen.getByRole("button", { name: /^accept$/i }));

    await waitFor(() => expect(resolveConflict).toHaveBeenCalledTimes(1));
    const [, input] = resolveConflict.mock.calls[0];
    expect(input).toMatchObject({ conflictId: "k1", chosenWinnerSource: "golden-copy", acknowledgePolicyDeviation: false, expectedVersion: 7 });
  });

  it("stages a historical identifier window and hands it to the submit step", async () => {
    const user = userEvent.setup();
    const proposeHistoricalWindow = vi.fn().mockResolvedValue(
      editResult({ revisionId: "rev-window", newVersion: 7, state: "Draft" })
    );
    render(
      <SecurityPassportEditor
        securityId={SECURITY_ID}
        symbol="META"
        version={7}
        fundProfileId="fund-1"
        service={{ proposeHistoricalWindow }}
      />
    );

    await user.click(screen.getByRole("button", { name: /propose historical identifier/i }));
    const stage = screen.getByRole("button", { name: /stage window draft/i });
    expect(stage).toBeDisabled();

    await user.type(screen.getByLabelText("Identifier value"), "FB");
    await user.type(screen.getByLabelText("Valid from"), "2012-05-18");
    await user.type(screen.getByLabelText("Valid to"), "2022-06-09");
    await user.type(screen.getByLabelText("Evidence Vault reference"), "evidence-vault://sm/meta-rename");
    expect(stage).toBeDisabled();
    await user.type(screen.getByLabelText("Window justification"), "Listed as FB until the 2022 ticker change.");
    expect(stage).toBeEnabled();

    await user.click(stage);

    await waitFor(() => expect(proposeHistoricalWindow).toHaveBeenCalledTimes(1));
    const [securityId, input] = proposeHistoricalWindow.mock.calls[0];
    expect(securityId).toBe(SECURITY_ID);
    expect(input).toEqual({
      expectedVersion: 7,
      kind: "Ticker",
      value: "FB",
      provider: null,
      validFrom: "2012-05-18T00:00:00Z",
      validTo: "2022-06-09T00:00:00Z",
      evidenceReference: "evidence-vault://sm/meta-rename",
      justification: "Listed as FB until the 2022 ticker change.",
      fundProfileId: "fund-1"
    });
    expect(await screen.findByText(/historical window staged/i)).toBeInTheDocument();
    expect(screen.getByText("Draft")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Submit for approval" })).toBeEnabled();
    // The form closes, and a second proposal waits until this revision is published or discarded.
    await user.click(screen.getByRole("button", { name: /propose historical identifier/i }));
    expect(screen.getByText(/publish or discard the current revision/i)).toBeInTheDocument();
  });

  it("keeps a refused window proposal open and shows the server's reason", async () => {
    const user = userEvent.setup();
    const proposeHistoricalWindow = vi.fn().mockRejectedValue(
      new ApiError({
        path: "/x",
        status: 422,
        responseBody: JSON.stringify({ error: "unprocessable", message: "Historical identifier window refused: duplicate." })
      })
    );
    render(<SecurityPassportEditor securityId={SECURITY_ID} symbol="META" version={7} service={{ proposeHistoricalWindow }} />);

    await user.click(screen.getByRole("button", { name: /propose historical identifier/i }));
    await user.type(screen.getByLabelText("Identifier value"), "FB");
    await user.type(screen.getByLabelText("Valid from"), "2012-05-18");
    await user.type(screen.getByLabelText("Evidence Vault reference"), "evidence-vault://sm/x");
    await user.type(screen.getByLabelText("Window justification"), "Because.");
    await user.click(screen.getByRole("button", { name: /stage window draft/i }));

    expect(await screen.findByText(/refused: duplicate/i)).toBeInTheDocument();
    expect(screen.getByLabelText("Identifier value")).toHaveValue("FB");
  });

  it("requires acknowledgement before an override deviation can resolve", async () => {
    const user = userEvent.setup();
    const resolveConflict = vi.fn().mockResolvedValue({
      conflictId: "k1",
      policyWinnerSource: "golden-copy",
      chosenWinnerSource: "vendor-a",
      isPolicyDeviation: true,
      reason: "Vendor is correct.",
      newVersion: 8
    });
    render(
      <SecurityPassportEditor
        securityId={SECURITY_ID}
        symbol="ACME"
        version={7}
        service={{ resolveConflict }}
        conflicts={[{ conflictId: "k1", fieldLabel: "Coupon", policyWinnerSource: "golden-copy", challengerSource: "vendor-a", severity: "High" }]}
      />
    );

    await user.click(screen.getByRole("button", { name: /override/i }));
    await user.type(screen.getByLabelText(/reason \(required\)/i), "Vendor is correct.");

    // Deviation (challenger != policy winner) without acknowledgement keeps Resolve disabled.
    expect(screen.getByRole("button", { name: /^resolve$/i })).toBeDisabled();

    await user.click(screen.getByRole("checkbox", { name: /acknowledge deviation/i }));
    expect(screen.getByRole("button", { name: /^resolve$/i })).toBeEnabled();

    await user.click(screen.getByRole("button", { name: /^resolve$/i }));
    await waitFor(() => expect(resolveConflict).toHaveBeenCalledTimes(1));
    expect(resolveConflict.mock.calls[0][1]).toMatchObject({ chosenWinnerSource: "vendor-a", acknowledgePolicyDeviation: true });
  });

  it("adopts a Use B staged draft as the working revision and keeps the conflict open", async () => {
    const user = userEvent.setup();
    const resolveConflict = vi.fn().mockResolvedValue({
      conflictId: "k1",
      policyWinnerSource: "golden-copy",
      chosenWinnerSource: "vendor-a",
      isPolicyDeviation: true,
      reason: "Vendor is correct.",
      newVersion: 7,
      pendingRevisionId: "rev-staged-1"
    });
    const submit = vi.fn().mockResolvedValue({
      securityId: SECURITY_ID,
      revisionId: "rev-staged-1",
      workflowId: "dedicated-review",
      newVersion: 3,
      state: "Submitted",
      changeEntry: {}
    });
    render(
      <SecurityPassportEditor
        securityId={SECURITY_ID}
        symbol="ACME"
        version={7}
        fundProfileId="reviewed-fund"
        service={{ resolveConflict, submit }}
        conflicts={[{ conflictId: "k1", fieldLabel: "Coupon", policyWinnerSource: "golden-copy", challengerSource: "vendor-a", severity: "High" }]}
      />
    );

    await user.click(screen.getByRole("button", { name: /override/i }));
    await user.type(screen.getByLabelText(/reason \(required\)/i), "Vendor is correct.");
    await user.click(screen.getByRole("checkbox", { name: /acknowledge deviation/i }));
    await user.click(screen.getByRole("button", { name: /^resolve$/i }));

    const status = await screen.findByRole("status");
    expect(status).toHaveTextContent("Draft staged");
    expect(resolveConflict).toHaveBeenCalledWith(SECURITY_ID, expect.objectContaining({ fundProfileId: "reviewed-fund" }));
    expect(status).toHaveTextContent("Staged draft rev-staged-1 adopting vendor-a's value.");
    expect(screen.getByText("Awaiting draft rev-staged-1 — resolves when it is published")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /^accept$/i })).toBeDisabled();
    expect(screen.getByRole("button", { name: /override/i })).toBeDisabled();

    // The staged draft is the working revision, so it submits through the ordinary approval path
    // under the selected fund profile (#3806 requires one for governed review).
    await user.type(screen.getByLabelText(/accounting workflow id/i), "wf-1");
    await user.click(screen.getByRole("button", { name: "Submit for approval" }));
    await waitFor(() => expect(submit).toHaveBeenCalledTimes(1));
    expect(submit.mock.calls[0][1]).toMatchObject({ revisionId: "rev-staged-1", workflowId: "wf-1", fundProfileId: "reviewed-fund" });
    expect(await screen.findByLabelText(/approval workflow id/i)).toHaveValue("dedicated-review");
    expect(screen.getByLabelText(/expected workflow version/i)).toHaveValue(3);
    expect(screen.queryByLabelText(/report pack/i)).not.toBeInTheDocument();
  });
});

