import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { CoverageGapsRegion } from "./data-screen.data-regions";
import type { CoverageGapsViewModel } from "./data-screen.coverage-gaps.view-model";

vi.mock("@/lib/api/security-master-schema.api", () => ({
  getSecurityAssetClassDefinition: () =>
    Promise.resolve({ assetClass: "Equity", termsVersion: 1, lotUnit: "Shares", cashFlowBehavior: "None", fields: [] }),
  listSecurityAssetClassDefinitions: () =>
    Promise.resolve([{ assetClass: "Equity", termsVersion: 1, lotUnit: "Shares", cashFlowBehavior: "None", supportsSchemaDrivenCreate: true, fields: [] }])
}));

function panelWithDraft(): CoverageGapsViewModel {
  return {
    loading: false,
    error: null,
    model: {
      summary: "1 active symbol is not mastered.",
      runAtLabel: "today",
      rows: [{ symbol: "NEWCO", sourcesLabel: "alpaca", message: "NEWCO is active in alpaca but not mastered." }]
    },
    refresh: vi.fn().mockResolvedValue(undefined),
    drafts: {
      NEWCO: {
        symbol: "NEWCO", resolved: true, proposedSecurityId: "00000000-0000-0000-0000-000000000001", assetClass: "Equity",
        displayName: "NewCo Inc", exchange: "XNAS", currency: "USD", sourceSystem: "alpaca", provenance: "provider symbol search", notes: null,
        identifiers: [{ kind: "Ticker", value: "NEWCO", isPrimary: true, validFrom: "2026-01-01", validTo: null, provider: null }]
      }
    },
    draftErrors: {},
    draftingSymbol: null,
    requestDraft: vi.fn().mockResolvedValue(undefined)
  };
}

describe("CoverageGapsRegion creation drafts (review Priority 3)", () => {
  it("opens the governed creation draft prefilled from the Master-this proposal", async () => {
    render(<CoverageGapsRegion panel={panelWithDraft()} />);

    fireEvent.click(screen.getByRole("button", { name: "Stage a creation draft for NEWCO" }));

    expect(await screen.findByLabelText("New security creation draft")).toBeTruthy();
    expect((screen.getByLabelText("Display name") as HTMLInputElement).value).toBe("NewCo Inc");
    expect((screen.getByLabelText("Primary identifier value") as HTMLInputElement).value).toBe("NEWCO");
  });

  it("opens a blank creation draft from New security", async () => {
    render(<CoverageGapsRegion panel={panelWithDraft()} />);

    fireEvent.click(screen.getByRole("button", { name: "New security" }));

    expect(await screen.findByLabelText("New security creation draft")).toBeTruthy();
    expect((screen.getByLabelText("Display name") as HTMLInputElement).value).toBe("");
  });
});
