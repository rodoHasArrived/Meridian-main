import { screen, within } from "@testing-library/react";
import type { ComponentProps } from "react";
import { describe, expect, it, vi } from "vitest";
import { AccountingSystemReconciliationPanel } from "@/screens/accounting-screen.external-gl-panel";
import { renderWithRouter } from "@/test/render";
import type { AccountingSystemReconciliationSummary } from "@/types";

type PanelProps = ComponentProps<typeof AccountingSystemReconciliationPanel>;

const reconciliation: AccountingSystemReconciliationSummary = {
  reconciliationId: "recon-1", importId: "import-1", providerId: "quickbooks", fundProfileId: "fund-1",
  periodStart: "2026-11-01", periodEnd: "2026-11-30", generatedAtUtc: "2026-12-01T00:00:00Z",
  matchedCount: 1204, breakCount: 0,
  totalExternalDebits: 1000, totalExternalCredits: 1000, totalMeridianDebits: 1000, totalMeridianCredits: 1000,
  rows: [], evidenceReferences: [], postingEnabled: false, postingDisabledReason: "Posting is disabled."
};

function renderPanel(overrides: Partial<PanelProps> = {}) {
  renderWithRouter(<AccountingSystemReconciliationPanel
    providers={[]} importDetail={null} reconciliation={null} mappingProfiles={[]} exportPackage={null} exportManifest={null}
    exportPackages={[]} exportBusy={false} certifyBusy={false} actionMessage={null} actionTone={null} loading={false} error={null}
    onRefresh={vi.fn()} onCreateExportPackage={vi.fn()} onCertifyExportPackage={vi.fn()} {...overrides} />);
  return within(screen.getByRole("region", { name: "External GL reconciliation" }));
}

describe("External GL reconciliation counts", () => {
  it("does not report zero breaks when no reconciliation was read", () => {
    const panel = renderPanel({ error: "External GL is offline" });
    for (const label of ["Trial balance lines", "Matched rows", "Break rows"])
      expect(panel.getByText(label).nextElementSibling).toHaveTextContent("Not available");
    expect(panel.queryByText(/last successful load/)).not.toBeInTheDocument();
  });

  it("shows a reconciled zero as zero", () => {
    const panel = renderPanel({ reconciliation });
    expect(panel.getByText("Break rows").nextElementSibling).toHaveTextContent(/^0$/);
    expect(panel.getByText("Matched rows").nextElementSibling).toHaveTextContent("1,204");
  });

  it("says retained figures predate a failed refresh", () => {
    const panel = renderPanel({ reconciliation, error: "External GL is offline" });
    expect(panel.getByRole("alert")).toHaveTextContent("The figures below are from the last successful load. This refresh failed.");
    expect(panel.getByText("Break rows").nextElementSibling).toHaveTextContent(/^0$/);
  });
});
