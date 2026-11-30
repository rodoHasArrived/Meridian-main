import type { ReactElement } from "react";
import { act, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { describe, expect, it, vi } from "vitest";
import { formatTimestamp } from "@/lib/format";
import { SettingsChangeImpactBanner, type ConfigurationChangeStatus } from "./settings-change-impact";

const status = (overrides: Partial<ConfigurationChangeStatus> = {}): ConfigurationChangeStatus => ({
  impact: "RestartHost", changes: [], pendingChanges: [{ path: "backfill.providers.polygon.priority", impact: "RestartHost" }],
  savedAtUtc: "2026-11-13T12:00:00Z", requiresRestart: true, requiresReconnect: false, ...overrides
});

// The banner links pending settings to the effective-configuration table, so it needs a router.
const renderBanner = (ui: ReactElement) => render(ui, { wrapper: MemoryRouter });

describe("SettingsChangeImpactBanner", () => {
  it("distinguishes saved changes from applied state and exposes affected fields", async () => {
    renderBanner(<SettingsChangeImpactBanner loadStatus={vi.fn().mockResolvedValue(status())} />);
    expect(await screen.findByText("Saved changes · pending restart")).toBeInTheDocument();
    expect(screen.getByText("backfill.providers.polygon.priority")).toBeInTheDocument();
    expect(screen.getByText(/Saving has not confirmed/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: /See running value.*backfill\.providers\.polygon\.priority/, hidden: true }))
      .toHaveAttribute("href", "/settings/diagnostics/advanced?setting=backfill.providers.polygon.priority#effective-configuration");
  });

  it("refreshes on a successful configuration save without clearing pending changes itself", async () => {
    const loadStatus = vi.fn().mockResolvedValueOnce(status()).mockResolvedValueOnce(status({
      impact: "ReconnectProvider", pendingChanges: [{ path: "dataSource", impact: "ReconnectProvider" }],
      requiresRestart: false, requiresReconnect: true
    }));
    renderBanner(<SettingsChangeImpactBanner loadStatus={loadStatus} />);
    await screen.findByText("Saved changes · pending restart");
    act(() => window.dispatchEvent(new Event("meridian:configuration-saved")));
    expect(await screen.findByText("Saved changes · provider reconnect required")).toBeInTheDocument();
    expect(loadStatus).toHaveBeenCalledTimes(2);
  });

  it("does not display a warning when all changes are live or the caller lacks permission", async () => {
    const first = renderBanner(<SettingsChangeImpactBanner loadStatus={vi.fn().mockResolvedValue(status({ pendingChanges: [], requiresRestart: false }))} />);
    await waitFor(() => expect(screen.queryByLabelText("Setting activation status")).not.toBeInTheDocument());
    first.unmount();
    renderBanner(<SettingsChangeImpactBanner loadStatus={vi.fn().mockRejectedValue({ status: 403 })} />);
    await waitFor(() => expect(screen.queryByLabelText("Setting activation status")).not.toBeInTheDocument());
  });

  it("shows only the latest collector acknowledgement and identifies an unconfirmed revision", async () => {
    const oldRevision = { id: "revision-old", contentHash: "old-hash" };
    const latestRevision = { id: "revision-current", contentHash: "current-hash" };
    const appliedAtUtc = "2026-11-20T12:00:00Z";
    const loadStatus = vi.fn().mockResolvedValueOnce(status({
      pendingChanges: [], requiresRestart: false, revision: oldRevision, runtimeState: "AppliedLive",
      lastApply: { entries: [{ path: "dataSources.healthCheckIntervalSeconds", kind: "AppliedLive" }], appliedAtUtc },
      collectorAcknowledgement: {
        revision: oldRevision, collectorInstanceId: "collector-one", appliedAtUtc,
        entries: [{ path: "dataSources.healthCheckIntervalSeconds", kind: "AppliedLive" }]
      }
    })).mockResolvedValueOnce(status({ revision: latestRevision, runtimeState: "Unknown" }));
    renderBanner(<SettingsChangeImpactBanner loadStatus={loadStatus} />);

    expect(await screen.findByText("Applied live")).toBeInTheDocument();
    expect(screen.getByText("collector-one")).toBeInTheDocument();
    expect(screen.getByText(formatTimestamp(appliedAtUtc, { precision: "second" }))).toHaveAttribute("datetime", appliedAtUtc);
    act(() => window.dispatchEvent(new Event("meridian:configuration-saved")));
    expect(await screen.findByText("Collector application unconfirmed")).toBeInTheDocument();
    expect(screen.getByText("revision-current")).toBeInTheDocument();
    expect(screen.queryByText("collector-one")).not.toBeInTheDocument();
  });

  it("keeps the last confirmed pending state when a refresh fails", async () => {
    const loadStatus = vi.fn().mockResolvedValueOnce(status()).mockRejectedValueOnce(new Error("offline"));
    renderBanner(<SettingsChangeImpactBanner loadStatus={loadStatus} />);
    await screen.findByText("Saved changes · pending restart");
    act(() => window.dispatchEvent(new Event("meridian:configuration-saved")));
    expect(await screen.findByText(/last confirmed pending changes remain shown/)).toBeInTheDocument();
    expect(screen.getByText("Saved changes · pending restart")).toBeInTheDocument();
  });
});
