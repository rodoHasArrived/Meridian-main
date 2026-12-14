import { describe, expect, it, vi } from "vitest";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { SecurityCreateDraftPanel } from "./security-create-draft";
import { emptyCreateDraftForm } from "./security-create-draft.view-model";

const equitySchema = {
  assetClass: "Equity", termsVersion: 1, lotUnit: "Shares", cashFlowBehavior: "None",
  fields: [{ key: "shareClass", fieldPath: "assetSpecificTerms.shareClass", label: "Share class", type: "String", editor: "Text" as const, group: "Equity", order: 1, required: false, scalarEditable: true, choices: [], aliases: [] }]
};

describe("SecurityCreateDraftPanel", () => {
  it("reviews the economic summary, then stages the creation draft", async () => {
    const propose = vi.fn().mockResolvedValue({ securityId: "sec-1", revisionId: "rev-1", newVersion: 0, state: "Draft", changeEntry: {} });
    const onStaged = vi.fn();
    render(
      <SecurityCreateDraftPanel
        initial={{ ...emptyCreateDraftForm("2026-11-30"), displayName: "NewCo Inc", identifiers: [{ kind: "Ticker", value: "NEWCO" }], justification: "New listing." }}
        loadSchema={() => Promise.resolve(equitySchema)}
        propose={propose}
        onStaged={onStaged}
      />
    );

    fireEvent.change(await screen.findByLabelText("Share class"), { target: { value: "Common" } });
    fireEvent.click(screen.getByRole("button", { name: "Review" }));
    expect(screen.getByTestId("economic-summary").textContent).toBe("Equity (USD): Common shares.");

    fireEvent.click(screen.getByRole("button", { name: "Stage creation draft" }));
    await waitFor(() => expect(onStaged).toHaveBeenCalled());
    expect(propose.mock.calls[0][0].security.assetSpecificTerms).toEqual({ shareClass: "Common" });
    expect(screen.getByLabelText("Creation draft staged").textContent).toContain("rev-1");
  });

  it("keeps Review disabled until the required basics are filled", async () => {
    render(<SecurityCreateDraftPanel loadSchema={() => Promise.resolve(equitySchema)} propose={vi.fn()} />);
    await screen.findByLabelText("Share class");
    expect(screen.getByRole("button", { name: "Review" })).toBeDisabled();
  });

  it("shows the server's refusal and stays on the review step", async () => {
    const propose = vi.fn().mockRejectedValue(new Error("Security creation refused: [primary_identifier_invalid] Exactly one primary."));
    render(
      <SecurityCreateDraftPanel
        initial={{ ...emptyCreateDraftForm("2026-11-30"), displayName: "NewCo Inc", identifiers: [{ kind: "Ticker", value: "NEWCO" }], justification: "New listing." }}
        loadSchema={() => Promise.resolve(equitySchema)}
        propose={propose}
      />
    );
    await screen.findByLabelText("Share class");
    fireEvent.click(screen.getByRole("button", { name: "Review" }));
    fireEvent.click(screen.getByRole("button", { name: "Stage creation draft" }));
    expect(await screen.findByRole("alert")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Stage creation draft" })).toBeTruthy();
  });
});
