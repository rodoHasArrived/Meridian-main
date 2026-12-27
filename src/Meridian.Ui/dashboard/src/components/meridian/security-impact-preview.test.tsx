import { render, screen, waitFor, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { getImpactReportReferences, getSecurityImpactPreview, type SecurityImpactPreviewReceipt } from "@/lib/api/security-impact-preview.api";
import { SecurityImpactPreview } from "./security-impact-preview";
// The cash-flow comparison loads on its own; it stays pending here so this case covers the receipt.
vi.mock("@/lib/api/security-impact-preview.api", () => ({ getImpactReportReferences: vi.fn(), getSecurityImpactPreview: vi.fn(), getSecurityCashFlowDiff: () => new Promise(() => {}) }));
describe("impact evidence inspection", () => {
  it.each([
    { fundProfileId: "other-fund", expected: "fund", bound: true, readable: false, ready: false },
    { fundProfileId: null, expected: null, bound: true, readable: true, ready: false },
    { fundProfileId: null, expected: null, bound: false, readable: true, ready: false },
    { fundProfileId: null, expected: "fund", bound: false, readable: true, ready: false },
    { fundProfileId: null, expected: "fund", bound: true, readable: true, ready: true }
  ])("checks the fund and retained binding before inspection ($fundProfileId, expected=$expected, bound=$bound)", async ({ fundProfileId, expected, bound, readable, ready }) => {
    const digest = "e".repeat(64);
    const inspected = vi.fn();
    vi.mocked(getSecurityImpactPreview).mockResolvedValueOnce({
      contentSha256: digest, dependencyFingerprint: "b".repeat(64), capturedAt: "2026-11-14T00:00:00Z",
      asOf: "2026-11-01T00:00:00Z", securityId: "security", revisionId: "revision", canonicalVersion: 3,
      fundProfileId, books: { completeness: "Complete", bookIds: [], basis: "Fund books", issues: [] },
      periods: [], reports: { completeness: "Complete", runIds: [], issues: [] }, before: null, after: null, issues: []
    });
    render(<SecurityImpactPreview receiptId={digest} expectedSecurityId="security" expectedRevisionId="revision"
      expectedFundProfileId={expected} boundReceiptId={bound ? digest : "another-receipt"} onInspected={inspected} />);
    if (readable) {
      expect(await screen.findByRole("region", { name: "Retained edit impact" })).toBeVisible();
      expect(screen.getByText(ready ? /linked to the retained revision/ : /receipt is read-only/)).toBeVisible();
    } else {
      expect(await screen.findByRole("alert")).toHaveTextContent("does not match");
      expect(screen.queryByRole("region", { name: "Retained edit impact" })).not.toBeInTheDocument();
    }
    expect(inspected).toHaveBeenCalledTimes(ready ? 1 : 0);
  });

  it("shows unavailable prior calculation and incomplete coverage without a zero delta", async () => {
    const receipt: SecurityImpactPreviewReceipt = {
      contentSha256: "a".repeat(64), dependencyFingerprint: "b".repeat(64), capturedAt: "2026-11-14T00:00:00Z",
      asOf: "2026-11-01T00:00:00Z", securityId: "security", revisionId: "revision", canonicalVersion: 3,
      books: { completeness: "Partial", bookIds: ["book"], basis: "All fund books", issues: [] },
      periods: [{ bookId: "book", periodId: "period", version: 4, startDate: "2026-10-01", endDate: "2026-10-31", status: "HardClosed" }],
      reports: { completeness: "Unavailable", runIds: [], issues: [] },
      before: { modelVersion: "v5", projection: { schedule: [], blockedReason: "Missing rate unit" } },
      after: { modelVersion: "v5", projection: { schedule: [{ amount: 5 }] } }, issues: []
    };
    vi.mocked(getSecurityImpactPreview).mockResolvedValue(receipt);
    const inspected = vi.fn();
    const view = render(<SecurityImpactPreview receiptId={receipt.contentSha256} onInspected={inspected} />);
    expect(await screen.findByText("Missing rate unit")).toBeInTheDocument();
    expect(screen.getByText("HardClosed")).toBeInTheDocument();
    expect(screen.getByText("1 candidate book.")).toBeVisible();
    expect(screen.getByText(/zero-impact conclusion is unavailable/)).toBeInTheDocument();
    await waitFor(() => expect(inspected).toHaveBeenCalledWith(receipt));
    expect(screen.getByText(/Accounting owns restatement decisions/)).toBeVisible();
    expect(screen.getByRole("region", { name: "Unknown impact" })).toHaveTextContent("Contractual cash-flow differences");
    expect(screen.queryByText(/No matching released runs/)).not.toBeInTheDocument();

    const partial = { ...receipt, fundProfileId: "fund", contentSha256: "c".repeat(64),
      before: { modelVersion: "v5", projection: { schedule: [], blocker: { code: "Rate", reason: "Unresolved index" } } },
      after: { modelVersion: "v5", projection: { schedule: [] } },
      reports: { completeness: "Partial", runIds: ["released-17", "released-17", "released-23"],
        issues: [{ code: "Gap", reason: "Missing provenance" }] } };
    vi.mocked(getImpactReportReferences).mockResolvedValueOnce({ receiptId: partial.contentSha256,
      lines: [{ reportId: "pack-1", version: 2, period: "2026-12", lineKey: "income", evidenceId: "ev-1" }],
      unknownImpact: ["Period coverage incomplete"] });
    vi.mocked(getSecurityImpactPreview).mockResolvedValueOnce(partial);
    view.rerender(<SecurityImpactPreview receiptId={partial.contentSha256} />);
    const known = within(await screen.findByRole("region", { name: "Known affected report references" }));
    expect(screen.getByText("Unresolved index")).toBeVisible();
    expect(screen.getByText(/No retained payments available/)).toBeVisible();
    expect(await known.findByText("pack-1")).toBeVisible();
    expect(known.getByText("ev-1")).toBeVisible();
    expect(screen.getByText("Period coverage incomplete")).toBeVisible();
    expect(known.getByText("released-17")).toBeVisible();
    expect(known.getByText("released-23")).toBeVisible();
    expect(screen.getByRole("region", { name: "Unknown impact" })).toHaveTextContent("Missing provenance");

    const complete = { ...receipt, contentSha256: "d".repeat(64),
      reports: { completeness: "Complete", runIds: [], issues: [] } };
    vi.mocked(getSecurityImpactPreview).mockResolvedValueOnce(complete);
    view.rerender(<SecurityImpactPreview receiptId={complete.contentSha256} />);
    expect(await screen.findByText(/No matching released runs in the checked scope/)).toBeVisible();
    expect(screen.queryByText("released-17")).not.toBeInTheDocument();
  });
});
