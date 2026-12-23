import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { useState, type ReactNode } from "react";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import {
  IngestionOperationsWorkstream,
  StorageAssuranceWorkstream
} from "@/screens/data-operations-assurance-workstreams";

const api = vi.hoisted(() => ({
  getIngestionOperations: vi.fn(),
  applyIngestionOperationAction: vi.fn(),
  getStorageAssurance: vi.fn(),
  previewStorageMaintenance: vi.fn(),
  executeStorageMaintenance: vi.fn()
}));

vi.mock("@/lib/api/data-operations-assurance.api", () => api);

function HeaderRefresh({ children }: { children: ReactNode }) {
  const [sequence, setSequence] = useState(0);
  return <GlobalRefreshProvider sequence={sequence}><button type="button" onClick={() => setSequence(value => value + 1)}>Header refresh</button>{children}</GlobalRefreshProvider>;
}

describe("data operations assurance workstreams", () => {
  it("reloads both workstreams with the header refresh and offers Retry only after a failed load", async () => {
    render(<MemoryRouter><HeaderRefresh><IngestionOperationsWorkstream /><StorageAssuranceWorkstream /></HeaderRefresh></MemoryRouter>);
    expect(await screen.findByText("job-1")).toBeInTheDocument();
    expect(await screen.findByText("Temporary candidates")).toBeInTheDocument();
    // The embedded archive-maintenance panel (data-operations-maintenance.tsx) owns its own controls.
    expect(within(screen.getByRole("region", { name: "Ingestion Operations Center" })).queryByRole("button", { name: /Refresh/ })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Retry loading (ingestion operations|storage assurance)/ })).not.toBeInTheDocument();

    api.getIngestionOperations.mockRejectedValueOnce(new Error("Ingestion read model offline"));
    fireEvent.click(screen.getByRole("button", { name: "Header refresh" }));
    await waitFor(() => expect(api.getStorageAssurance).toHaveBeenCalledTimes(2));
    const retry = await screen.findByRole("button", { name: "Retry loading ingestion operations" });
    expect(screen.queryByRole("button", { name: "Retry loading storage assurance" })).not.toBeInTheDocument();
    fireEvent.click(retry);
    await waitFor(() => expect(api.getIngestionOperations).toHaveBeenCalledTimes(3));
    await waitFor(() => expect(screen.queryByRole("button", { name: "Retry loading ingestion operations" })).not.toBeInTheDocument());
  });

  beforeEach(() => {
    vi.clearAllMocks();
    api.getIngestionOperations.mockResolvedValue({
      generatedAt: "2026-07-13T18:00:00Z",
      summary: { total: 1, queued: 0, running: 0, paused: 0, failed: 1, completed: 0, cancelled: 0, resumable: 1 },
      providers: ["alpaca"],
      jobs: [{
        jobId: "job-1", workloadType: "Historical", state: "Failed", provider: "alpaca", symbols: ["AAPL"],
        createdAt: "2026-07-13T17:00:00Z", startedAt: null, completedAt: null, progressPercent: 42,
        isResumable: true, attemptCount: 1, maxRetries: 3, nextRetryAt: null, errorMessage: "Provider timeout",
        evidenceRoute: "/data/evidence?subjectId=job-1",
        actions: [{ action: "retry", label: "Retry", enabled: true, disabledReason: null }]
      }]
    });
    api.applyIngestionOperationAction.mockResolvedValue({ jobId: "job-1", action: "retry", previousState: "Failed", currentState: "Queued" });
    api.getStorageAssurance.mockResolvedValue({
      generatedAt: "2026-07-13T18:00:00Z",
      health: { status: "Healthy", rootLabel: "data", totalBytes: 2048, fileCount: 2, readable: true, writable: true, orphanCount: 0, temporaryFileCount: 1, message: null },
      quality: { status: "Available", filesAnalyzed: 2, averageScore: 0.98, lowQualityFileCount: 0, recommendations: [], message: null },
      canonicalization: { enabled: true, version: 2, eventsTotal: 100, successTotal: 99, softFailTotal: 1, hardFailTotal: 0, matchRatePercent: 99, providers: [] },
      capacity: { usedBytes: 2048, availableBytes: 4096, usedPercent: 33.3, estimatedDaysRemaining: null, status: "Healthy" },
      tiers: [], alerts: [], permissions: { canView: true, canRunQualityCheck: true, canMigrate: true, canDelete: true }
    });
    api.previewStorageMaintenance.mockResolvedValue({
      previewId: "preview-1", action: "Cleanup", createdAt: "2026-07-13T18:00:00Z", expiresAt: "2026-07-13T18:15:00Z",
      digest: "abc", confirmationText: "DELETE 1 FILES", affectedBytes: 128,
      candidates: [{ candidateId: "candidate-1", relativePath: "stale.tmp", kind: "Temporary", sizeBytes: 128, lastModifiedAt: "2026-07-13T17:00:00Z", fingerprint: "fingerprint" }],
      relativePath: null, targetTier: null, warnings: []
    });
    api.executeStorageMaintenance.mockResolvedValue({
      runId: "run-1", action: "Cleanup", startedAt: "2026-07-13T18:01:00Z", completedAt: "2026-07-13T18:01:01Z",
      status: "Completed", affectedBytes: 128, items: [], warnings: [], evidenceVaultId: "vault-1", evidenceRoute: "/data/evidence"
    });
  });

  it("surfaces resumability, retained evidence, and enabled job actions", async () => {
    render(<MemoryRouter><IngestionOperationsWorkstream /></MemoryRouter>);
    expect(await screen.findByText("job-1")).toBeInTheDocument();
    expect(screen.getByText("Provider timeout")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open" })).toHaveAttribute("href", "/data/evidence?subjectId=job-1");

    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    await waitFor(() => expect(api.applyIngestionOperationAction).toHaveBeenCalledWith(
      "job-1", "retry", expect.objectContaining({ rationale: "Operator-reviewed ingestion recovery" })
    ));
  });

  it("requires an unchanged typed confirmation before executing cleanup", async () => {
    render(<MemoryRouter><StorageAssuranceWorkstream /></MemoryRouter>);
    expect(await screen.findByText("Temporary candidates")).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText("Action"), { target: { value: "Cleanup" } });
    fireEvent.click(screen.getByRole("button", { name: "Preview action" }));
    expect(await screen.findByText("Preview: Cleanup")).toBeInTheDocument();

    const execute = screen.getByRole("button", { name: "Execute guarded action" });
    expect(execute).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Type “DELETE 1 FILES”"), { target: { value: "DELETE 1 FILES" } });
    expect(execute).toBeEnabled();
    fireEvent.click(execute);

    await waitFor(() => expect(api.executeStorageMaintenance).toHaveBeenCalledWith(expect.objectContaining({
      previewId: "preview-1", confirmationText: "DELETE 1 FILES"
    })));
    expect(await screen.findByText("Cleanup Completed")).toBeInTheDocument();
  });

  const figure = (label: string) => screen.getByText(label).nextElementSibling;

  it("does not report zero failed jobs when the first read fails", async () => {
    api.getIngestionOperations.mockRejectedValue(new Error("Ingestion read model offline"));
    render(<MemoryRouter><IngestionOperationsWorkstream /></MemoryRouter>);
    expect(await screen.findByText("Ingestion read model offline")).toBeInTheDocument();
    const metrics = screen.getByRole("region", { name: "Ingestion Operations Center" });
    expect(within(metrics).getAllByText("Not available")).toHaveLength(4);
    expect(screen.getByText("Ingestion jobs could not be loaded.")).toBeInTheDocument();
    expect(screen.queryByText("Loading ingestion operations…")).not.toBeInTheDocument();
  });

  it("keeps a counted zero and dates retained figures after a failed refresh", async () => {
    render(<MemoryRouter><HeaderRefresh><IngestionOperationsWorkstream /></HeaderRefresh></MemoryRouter>);
    expect(await screen.findByText("job-1")).toBeInTheDocument();
    expect(screen.queryByText("Not available")).not.toBeInTheDocument();
    api.getIngestionOperations.mockRejectedValueOnce(new Error("Ingestion read model offline"));
    fireEvent.click(screen.getByRole("button", { name: "Header refresh" }));
    expect(await screen.findByText(/This refresh failed, so the figures below were read .*2026.*Ingestion read model offline/)).toBeInTheDocument();
    expect(screen.getByText("job-1")).toBeInTheDocument();
  });

  it("does not report storage or quality zeros when the first read fails", async () => {
    api.getStorageAssurance.mockRejectedValue(new Error("Storage read model offline"));
    render(<MemoryRouter><StorageAssuranceWorkstream /></MemoryRouter>);
    expect(await screen.findByText("Storage read model offline")).toBeInTheDocument();
    for (const label of ["Storage", "Quality", "Canonical match", "Capacity used", "Root", "Temporary candidates", "Low-quality files", "Canonical hard fails"])
      expect(figure(label)).toHaveTextContent("Not available");
    expect(screen.queryByText("No files analyzed")).not.toBeInTheDocument();
  });

  it("shows an unmeasured quality score and match rate as not available, not 0.0%", async () => {
    const measured = await api.getStorageAssurance();
    api.getStorageAssurance.mockResolvedValue({
      ...measured,
      quality: { status: "Unavailable", filesAnalyzed: 0, averageScore: 0, lowQualityFileCount: 0, recommendations: [], message: "Data quality service is not available." },
      canonicalization: { ...measured.canonicalization, eventsTotal: 0, successTotal: 0, softFailTotal: 0, hardFailTotal: 0, matchRatePercent: 0 }
    });
    render(<MemoryRouter><StorageAssuranceWorkstream /></MemoryRouter>);
    expect(await screen.findByText("Data quality service is not available.")).toBeInTheDocument();
    for (const label of ["Quality", "Canonical match", "Low-quality files", "Canonical hard fails"])
      expect(figure(label)).toHaveTextContent("Not available");
    expect(screen.getByText("No events canonicalized")).toBeInTheDocument();
    expect(figure("Temporary candidates")).toHaveTextContent("1");
  });

  it("keeps a measured 0.0% score and a counted zero", async () => {
    const measured = await api.getStorageAssurance();
    api.getStorageAssurance.mockResolvedValue({
      ...measured,
      quality: { ...measured.quality, averageScore: 0 },
      canonicalization: { ...measured.canonicalization, successTotal: 0, softFailTotal: 100, matchRatePercent: 0 }
    });
    render(<MemoryRouter><StorageAssuranceWorkstream /></MemoryRouter>);
    expect(await screen.findByText("2 files analyzed")).toBeInTheDocument();
    expect(figure("Quality")).toHaveTextContent("0.0%");
    expect(figure("Canonical match")).toHaveTextContent("0.0%");
    expect(figure("Canonical hard fails")).toHaveTextContent(/^0$/);
  });
});
