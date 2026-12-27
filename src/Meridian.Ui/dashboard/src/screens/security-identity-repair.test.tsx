import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { SecurityIdentityRepair, SecurityStatusProposal } from "./security-identity-repair";
import { buildSecurityConflictRows } from "./accounting-screen.security-master";
import { proposeSecurityLifecycle } from "@/lib/api/security-master.api";
import type { SecurityMasterConflict } from "@/types";

vi.mock("@/lib/api/security-master.api", async importOriginal => ({
  ...await importOriginal<typeof import("@/lib/api/security-master.api")>(),
  getSecurityIdentity: async (securityId: string) => ({
    securityId, version: securityId === "one" ? 3 : 7, status: "Active", assetClass: "Equity",
    displayName: securityId, identifiers: [{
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

  it("replaces provider decisions with versioned drafts, and never expires a primary identifier", async () => {
    expect(buildSecurityConflictRows([conflict], null)[0]?.actions).toEqual([]);
    render(<SecurityIdentityRepair conflict={conflict} fundProfileId="fund-1" />);
    fireEvent.click(screen.getByText("Review duplicate"));
    fireEvent.click(await screen.findByLabelText(/Merge one into two/));
    expect(screen.getAllByRole("radio")).toHaveLength(3);
    expect(screen.queryByLabelText(/End Ticker TEST on two/)).toBeNull();
    expect(screen.getByText("Stage draft")).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Reason for repair"), { target: { value: "Matching listing" } });
    fireEvent.click(screen.getByText("Stage draft"));
    await waitFor(() => expect(proposeSecurityLifecycle).toHaveBeenCalledWith({
      action: "Merge", securityId: "one", expectedVersion: 3, survivorSecurityId: "two", survivorVersion: 7,
      conflictId: "test", otherSecurityId: "two", otherVersion: 7, reason: "Matching listing", fundProfileId: "fund-1"
    }));
    expect(await screen.findByText(/rev-1 needs independent review/)).toBeInTheDocument();
  });
});
