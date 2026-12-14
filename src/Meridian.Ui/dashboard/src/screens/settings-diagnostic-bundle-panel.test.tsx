import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import * as bundleApi from "@/lib/api/diagnostic-bundle.api";
import {
  DiagnosticBundlePanel,
  describeBundleFailure,
  formatBundleSize,
  validateLogDays
} from "@/screens/settings-diagnostic-bundle-panel";
import type { DiagnosticBundleReceipt } from "@/types/diagnostic-bundle.types";

vi.mock("@/lib/api/diagnostic-bundle.api", () => ({
  generateDiagnosticBundle: vi.fn(),
  listDiagnosticBundles: vi.fn(),
  downloadDiagnosticBundle: vi.fn()
}));

const api = vi.mocked(bundleApi);

const receipt: DiagnosticBundleReceipt = {
  success: true,
  bundleId: "diag_20261207_080000_0123456789abcdef012",
  fileName: "diag_20261207_080000_0123456789abcdef012.zip",
  sizeBytes: 48_128,
  generatedAtUtc: "2026-12-07T08:00:00Z",
  filesIncluded: ["runtime-summary.json", "system-info.txt", "logs/meridian-20261207.log"],
  redactionApplied: true,
  downloadUrl: "/api/diagnostics/bundles/diag_20261207_080000_0123456789abcdef012/download",
  message: "Diagnostic bundle generated"
};

beforeEach(() => {
  Object.defineProperty(URL, "createObjectURL", { configurable: true, value: vi.fn(() => "blob:bundle") });
  Object.defineProperty(URL, "revokeObjectURL", { configurable: true, value: vi.fn() });
});

afterEach(() => {
  vi.resetAllMocks();
});

describe("DiagnosticBundlePanel", () => {
  it("generates a bundle with the chosen contents, shows what it holds, and downloads it", async () => {
    api.listDiagnosticBundles.mockResolvedValueOnce({ bundles: [] }).mockResolvedValue({
      bundles: [{ bundleId: receipt.bundleId, fileName: receipt.fileName, sizeBytes: receipt.sizeBytes, generatedAtUtc: "2026-12-07T08:00:00Z", downloadUrl: receipt.downloadUrl }]
    });
    api.generateDiagnosticBundle.mockResolvedValue(receipt);
    api.downloadDiagnosticBundle.mockResolvedValue(new Blob(["zip"], { type: "application/zip" }));
    const user = userEvent.setup();

    render(<DiagnosticBundlePanel />);
    expect(await screen.findByText("No bundles are retained on this host yet.")).toBeInTheDocument();

    await user.click(screen.getByRole("checkbox", { name: /Environment variables/ }));
    const logDays = screen.getByLabelText(/Log days/);
    await user.clear(logDays);
    await user.type(logDays, "7");
    await user.click(screen.getByRole("button", { name: "Generate diagnostic bundle" }));

    expect(api.generateDiagnosticBundle).toHaveBeenCalledWith({
      includeLogs: true,
      includeConfiguration: true,
      includeMetrics: true,
      includeEnvironmentVariables: false,
      logDays: 7
    });
    const generated = await screen.findByRole("region", { name: "Generated bundle" });
    expect(within(generated).getByText(receipt.fileName)).toBeInTheDocument();
    expect(within(generated).getByText(/47\.0 KB · 3 file\(s\) · secrets redacted by host/)).toBeInTheDocument();
    expect(within(generated).getByText("logs/meridian-20261207.log")).toBeInTheDocument();

    // The retained list refreshes after generation, so the bundle stays reachable after navigation.
    const retained = screen.getByRole("region", { name: "Bundles retained on the host" });
    await within(retained).findByText(receipt.fileName);

    await user.click(within(generated).getByRole("button", { name: "Download" }));
    expect(api.downloadDiagnosticBundle).toHaveBeenCalledWith(receipt.bundleId);
    expect(await screen.findByRole("status", { name: "" })).toHaveTextContent(`Download of ${receipt.fileName} started.`);
  });

  it("explains an out-of-range log window before asking the host", async () => {
    api.listDiagnosticBundles.mockResolvedValue({ bundles: [] });
    const user = userEvent.setup();
    render(<DiagnosticBundlePanel />);
    const logDays = screen.getByLabelText(/Log days/);
    await user.clear(logDays);
    await user.type(logDays, "45");

    expect(screen.getByText("Enter a whole number of days from 1 to 30.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Generate diagnostic bundle" })).toBeDisabled();
    expect(api.generateDiagnosticBundle).not.toHaveBeenCalled();
  });

  it("reports a refused generation instead of a success and keeps the chosen contents", async () => {
    api.listDiagnosticBundles.mockResolvedValue({ bundles: [] });
    api.generateDiagnosticBundle.mockRejectedValue(new ApiError({ path: "/api/diagnostics/bundle", status: 403 }));
    const user = userEvent.setup();
    render(<DiagnosticBundlePanel />);
    await user.click(screen.getByRole("checkbox", { name: /Metrics/ }));
    await user.click(screen.getByRole("button", { name: "Generate diagnostic bundle" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("needs the View Diagnostics permission");
    expect(screen.queryByRole("region", { name: "Generated bundle" })).not.toBeInTheDocument();
    expect(screen.getByRole("checkbox", { name: /Metrics/ })).not.toBeChecked();
  });

  it("says when the bundle service is unavailable on the host rather than showing an empty list", async () => {
    api.listDiagnosticBundles.mockRejectedValue(new ApiError({ path: "/api/diagnostics/bundles", status: 503 }));
    render(<DiagnosticBundlePanel />);
    expect(await screen.findByRole("alert")).toHaveTextContent("The diagnostic bundle service is not available on this host.");
    expect(screen.queryByText("No bundles are retained on this host yet.")).not.toBeInTheDocument();
  });

  it("tells the operator when a retained bundle has been removed from the host", async () => {
    api.listDiagnosticBundles.mockResolvedValue({
      bundles: [{ bundleId: receipt.bundleId, fileName: receipt.fileName, sizeBytes: 10, generatedAtUtc: "2026-12-07T08:00:00Z", downloadUrl: receipt.downloadUrl }]
    });
    api.downloadDiagnosticBundle.mockRejectedValue(new ApiError({ path: receipt.downloadUrl, status: 404 }));
    const user = userEvent.setup();
    render(<DiagnosticBundlePanel />);
    await user.click(await screen.findByRole("button", { name: `Download ${receipt.fileName}` }));
    await waitFor(() => expect(screen.getByRole("alert")).toHaveTextContent("no longer retained on the host"));
  });
});

describe("diagnostic bundle helpers", () => {
  it("validates the log window the host accepts", () => {
    expect(validateLogDays("1")).toEqual({ value: 1, error: null });
    expect(validateLogDays("30")).toEqual({ value: 30, error: null });
    expect(validateLogDays("0").value).toBeNull();
    expect(validateLogDays("2.5").value).toBeNull();
    expect(validateLogDays("").value).toBeNull();
  });

  it("formats sizes and failures for operators", () => {
    expect(formatBundleSize(512)).toBe("512 B");
    expect(formatBundleSize(2 * 1024 * 1024)).toBe("2.0 MB");
    expect(describeBundleFailure(new Error("offline"), "list")).toBe("offline");
  });
});
