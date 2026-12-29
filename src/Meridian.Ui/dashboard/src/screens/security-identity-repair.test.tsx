import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { SecurityIdentityRepair, SecurityStatusProposal } from "./security-identity-repair";
import { buildSecurityConflictRows } from "./accounting-screen.security-master";
import { proposeSecurityIdentifierChange, proposeSecurityLifecycle } from "@/lib/api/security-master.api";
import type { SecurityMasterConflict } from "@/types";

vi.mock("@/lib/api/security-master.api", async importOriginal => ({
  ...await importOriginal<typeof import("@/lib/api/security-master.api")>(),
  getSecurityIdentity: async (securityId: string) => ({
    securityId, version: securityId === "one" ? 3 : 7, status: "Active", assetClass: "Equity",
    displayName: securityId,
    aliases: securityId === "alias-holder" ? [
      { aliasId: "active-alias", securityId, aliasKind: "ticker", aliasValue: "test", provider: "Tape",
        validFrom: "2020-01-01", validTo: null, isEnabled: true },
      { aliasId: "disabled-alias", securityId, aliasKind: "Ticker", aliasValue: "TEST",
        validFrom: "2020-01-01", validTo: null, isEnabled: false }
    ] : [],
    identifiers: securityId === "alias-holder" ? [] : [{
      kind: "Isin", value: "US-0378331005", normalizedValue: "US0378331005", provider: "XNAS",
      isPrimary: securityId === "two", validFrom: "2020-01-01", validTo: null
    }, {
      kind: "Ticker", value: "TEST", provider: "NYSE", isPrimary: securityId === "two",
      validFrom: "2020-01-01", validTo: null
    }, {
      kind: "Ticker", value: "OLD", provider: "NYSE", isPrimary: false,
      validFrom: "2019-01-01", validTo: securityId === "two" ? "2020-01-01" : null
    }, {
      kind: "Ticker", value: "SECOND", provider: "NYSE", isPrimary: false,
      validFrom: "2021-01-01", validTo: null
    }]
  }),
  proposeSecurityIdentifierChange: vi.fn().mockResolvedValue({ securityId: "two", revisionId: "rotation", state: "Draft" }),
  proposeSecurityLifecycle: vi.fn().mockResolvedValue({ securityId: "one", revisionId: "rev-1", state: "Draft" })
}));

const conflict: SecurityMasterConflict = {
  conflictId: "test", contestedIdentifier: "TEST", securityId: "one", conflictKind: "IdentifierAmbiguity", fieldPath: "Identifiers.Ticker",
  providerA: "provider-a", valueA: "one", providerB: "provider-b", valueB: "two",
  status: "Open", detectedAt: "2026-01-01"
};

describe("duplicate security review", () => {
  it("stages a versioned restore with a reason, without claiming that the record is active", async () => {
    render(<SecurityStatusProposal identity={{
      securityId: "one", status: "Inactive", version: 4, assetClass: "Equity", displayName: "Delisted",
      effectiveFrom: "2020-01-01", effectiveTo: "2025-12-31", identifiers: [], aliases: []
    }} fundProfileId="fund-1" />);
    fireEvent.click(screen.getByText("Restore security"));
    expect(screen.getByText("Stage restoration draft")).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Reason for status change"), { target: { value: "Listing resumed" } });
    fireEvent.click(screen.getByText("Stage restoration draft"));
    expect(await screen.findByText(/rev-1 needs independent review/)).toBeInTheDocument();
    expect(proposeSecurityLifecycle).toHaveBeenCalledWith({
      action: "Restore", securityId: "one", expectedVersion: 4, reason: "Listing resumed", fundProfileId: "fund-1"
    });
  });

  it("offers no repair for a historical overlap or unrelated shared ticker", async () => {
    render(<SecurityIdentityRepair conflict={{ ...conflict, contestedIdentifier: "OLD" }} />);
    fireEvent.click(screen.getByText("Review duplicate"));
    await waitFor(() => expect(screen.queryByText("Review duplicate")).toBeNull());
    expect(screen.queryByRole("radio")).toBeNull();
    expect(screen.queryByLabelText(/End Ticker SECOND/)).toBeNull();
  });

  it("shows the enabled alias and offers only repairs that match the two claims", async () => {
    render(<SecurityIdentityRepair conflict={{ ...conflict, valueB: "alias-holder" }} />);
    fireEvent.click(screen.getByText("Review duplicate"));
    expect(await screen.findByText(/Alias active-alias/)).toBeInTheDocument();
    expect(screen.queryByText(/disabled-alias/)).not.toBeInTheDocument();
    expect(screen.getByLabelText(/Merge one into alias-holder/)).toBeInTheDocument();
    expect(screen.getByLabelText(/End Ticker TEST on one/)).toBeInTheDocument();
    expect(screen.queryByLabelText(/End Ticker TEST on alias-holder/)).not.toBeInTheDocument();
  });

  it("requires a replacement and evidence for a primary claim, retaining the old provider and UTC boundary", async () => {
    render(<SecurityIdentityRepair conflict={conflict} fundProfileId="fund-1" />);
    fireEvent.click(screen.getByText("Review duplicate"));
    fireEvent.click(await screen.findByLabelText(/Replace Ticker TEST on two/));
    expect(screen.getByText("Stage identifier change")).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Replacement identifier"), { target: { value: "OTHER" } });
    fireEvent.change(screen.getByLabelText(/Effective time in UTC/), { target: { value: "2025-01-03T06:00" } });
    fireEvent.change(screen.getByLabelText("Reason for identifier change"), { target: { value: "Exchange notice" } });
    expect(screen.getByText("Stage identifier change")).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Evidence Vault reference"), { target: { value: "vault-1" } });
    fireEvent.click(screen.getByText("Stage identifier change"));
    expect(await screen.findByText(/rotation needs independent review/)).toBeInTheDocument();
    expect(proposeSecurityIdentifierChange).toHaveBeenCalledWith({
      securityId: "two", expectedVersion: 7, kind: "Ticker", oldValue: "TEST", newValue: "OTHER", provider: "NYSE",
      effectiveAt: "2025-01-03T06:00:00.000Z", evidenceReference: "vault-1", justification: "Exchange notice", fundProfileId: "fund-1"
    });
  });

  it("matches the canonical identifier while retaining the displayed assignment and provider for review", async () => {
    const isin = { ...conflict, fieldPath: "Identifiers.Isin", contestedIdentifier: "US0378331005" };
    render(<SecurityIdentityRepair conflict={isin} fundProfileId="fund-1" />);
    fireEvent.click(screen.getByText("Review duplicate"));
    const first = await screen.findByRole("radio", { name: /Merge one into two/ });
    const end = screen.getByRole("radio", { name: /End Isin US-0378331005 on one.*XNAS/ });
    expect(screen.getByRole("radiogroup", { name: "Repair to propose" })).toBeVisible();
    fireEvent.keyDown(first, { key: "ArrowDown" });
    expect(end).toHaveFocus();
    expect(end).toBeChecked();
    fireEvent.change(screen.getByLabelText("Reason for repair"), { target: { value: "Duplicate feed mapping" } });
    fireEvent.click(screen.getByText("Stage draft"));
    await waitFor(() => expect(proposeSecurityLifecycle).toHaveBeenCalledWith(expect.objectContaining({
      securityId: "one", action: "EndIdentifier", identifierKind: "Isin", identifierValue: "US-0378331005",
      provider: "XNAS", conflictId: "test", fundProfileId: "fund-1"
    })));
  });

  it("replaces provider decisions with versioned drafts, and never expires a primary identifier", async () => {
    expect(buildSecurityConflictRows([conflict], null)[0]?.actions).toEqual([]);
    const onDraftStaged = vi.fn();
    render(<SecurityIdentityRepair conflict={conflict} onDraftStaged={onDraftStaged} />);
    fireEvent.click(screen.getByText("Review duplicate"));
    fireEvent.click(await screen.findByLabelText(/Merge one into two/));
    expect(screen.getAllByRole("radio")).toHaveLength(4);
    expect(screen.queryByLabelText(/End Ticker TEST on two/)).toBeNull();
    expect(screen.getByText("Stage draft")).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Reason for repair"), { target: { value: "Matching listing" } });
    expect(screen.getByText("Stage draft")).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Fund profile ID for impact review"), { target: { value: " fund-1 " } });
    fireEvent.click(screen.getByText("Stage draft"));
    await waitFor(() => expect(proposeSecurityLifecycle).toHaveBeenCalledWith({
      action: "Merge", securityId: "one", expectedVersion: 3, survivorSecurityId: "two", survivorVersion: 7,
      conflictId: "test", otherSecurityId: "two", otherVersion: 7, reason: "Matching listing", fundProfileId: "fund-1"
    }));
    expect(await screen.findByText(/rev-1 needs independent review/)).toBeInTheDocument();
    expect(onDraftStaged).toHaveBeenCalledTimes(1);
  });
});
