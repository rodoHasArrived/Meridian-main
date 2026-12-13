import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { renderWithRouter } from "@/test/render";
import type { SetupDataRootPreviewDto, SetupEnvironmentDto } from "@/types";
import { DataDirectorySection, type DataDirectoryApi } from "./data-directory-section";
import { applyDataRootRequest, buildDataDirectoryPreviewViewModel } from "./data-directory.view-model";

const environment: SetupEnvironmentDto = {
  applicationVersion: "1.0.0",
  operatingSystem: "Linux",
  runtimeVersion: ".NET 10",
  configurationPath: "/srv/meridian/appsettings.json",
  configurationFileExists: true,
  dataRoot: "/srv/meridian/data",
  dataRootExists: true,
  dataRootFreeBytes: 20 * 1024 ** 3,
  persistenceMode: "none",
  marketDataSource: "synthetic",
  existingInstallationDetected: true,
  existingInstallationSignals: [],
  effectiveDataRoot: "/srv/meridian/data",
  dataRootChangePendingRestart: false,
  dataRootAccessDenied: false
};

function preview(overrides: Partial<SetupDataRootPreviewDto> = {}): SetupDataRootPreviewDto {
  return {
    evaluatedAtUtc: "2026-12-13T06:00:00Z",
    currentValue: "data",
    currentDirectory: "/srv/meridian/data",
    effectiveDirectory: "/srv/meridian/data",
    proposedValue: "data-archive",
    proposedDirectory: "/srv/meridian/data-archive",
    status: "NeedsAcknowledgement",
    summary: "/srv/meridian/data-archive can be saved after you acknowledge the consequences below.",
    findings: [
      { id: "restart", severity: "Info", detail: "Saving changes the configuration file only.", items: [] },
      { id: "existing-data", severity: "Attention", detail: "/srv/meridian/data holds 2 items. Changing the data directory does not move them.", items: ["live", "workspaces"] }
    ],
    affectedCapabilityIds: ["local-workspace", "historical-research"],
    requiresHostRestart: true,
    ...overrides
  };
}

function api(overrides: Partial<DataDirectoryApi> = {}): DataDirectoryApi {
  return {
    preview: vi.fn().mockResolvedValue(preview()),
    apply: vi.fn().mockResolvedValue({ applied: true, message: "Saved DataRoot 'data-archive'. No data was moved.", preview: preview() }),
    ...overrides
  };
}

const labels = { "local-workspace": "Local workstation", "historical-research": "Historical research and backtesting" };

describe("DataDirectorySection", () => {
  it("orders blocking findings first and only allows a save the host permits", () => {
    const vm = buildDataDirectoryPreviewViewModel(preview({
      status: "Rejected",
      findings: [
        { id: "restart", severity: "Info", detail: "note", items: [] },
        { id: "free-space", severity: "Blocking", detail: "Only 1.0 GiB is free.", items: [] }
      ]
    }));
    expect(vm.findings.map((item) => item.finding.id)).toEqual(["free-space", "restart"]);
    expect(vm.canSave).toBe(false);
    expect(buildDataDirectoryPreviewViewModel(preview({ status: "NoChange" })).canSave).toBe(false);
    expect(applyDataRootRequest(preview(), true)).toEqual({
      proposedDataRoot: "data-archive",
      expectedCurrentValue: "data",
      acknowledgeConsequences: true
    });
  });

  it("previews without saving and requires acknowledgement before saving", async () => {
    const user = userEvent.setup();
    const client = api();
    const onSaved = vi.fn();
    renderWithRouter(<DataDirectorySection environment={environment} labels={labels} api={client} onSaved={onSaved} />);

    await user.type(screen.getByLabelText("New data directory"), "data-archive");
    await user.click(screen.getByRole("button", { name: "Preview change" }));

    expect(await screen.findByText(/does not move them/)).toBeInTheDocument();
    expect(screen.getByText("workspaces")).toBeInTheDocument();
    expect(screen.getByText(/Local workstation, Historical research and backtesting/)).toBeInTheDocument();
    expect(client.preview).toHaveBeenCalledWith("data-archive");
    expect(client.apply).not.toHaveBeenCalled();

    const save = screen.getByRole("button", { name: "Save data directory" });
    expect(save).toBeDisabled();
    await user.click(screen.getByRole("checkbox"));
    await user.click(save);

    await waitFor(() => expect(client.apply).toHaveBeenCalledWith({
      proposedDataRoot: "data-archive",
      expectedCurrentValue: "data",
      acknowledgeConsequences: true
    }));
    expect(onSaved).toHaveBeenCalledTimes(1);
    expect(await screen.findByRole("status")).toHaveTextContent("No data was moved");
  });

  it("offers no save for a rejected location", async () => {
    const user = userEvent.setup();
    const client = api({
      preview: vi.fn().mockResolvedValue(preview({
        status: "Rejected",
        summary: "'/etc' is not an accepted data directory.",
        findings: [{ id: "proposed-value", severity: "Blocking", detail: "Setup accepts a path relative to the configuration directory.", items: [] }]
      }))
    });
    renderWithRouter(<DataDirectorySection environment={environment} labels={labels} api={client} onSaved={vi.fn()} />);

    await user.type(screen.getByLabelText("New data directory"), "/etc");
    await user.click(screen.getByRole("button", { name: "Preview change" }));

    expect(await screen.findByText("Cannot be used")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Save data directory" })).not.toBeInTheDocument();
  });

  it("reports a refused save and refreshes the preview instead of claiming success", async () => {
    const user = userEvent.setup();
    const onSaved = vi.fn();
    const client = api({ apply: vi.fn().mockRejectedValue(Object.assign(new Error("Request failed with status 422"), { status: 422 })) });
    renderWithRouter(<DataDirectorySection environment={environment} labels={labels} api={client} onSaved={onSaved} />);

    await user.type(screen.getByLabelText("New data directory"), "data-archive");
    await user.click(screen.getByRole("button", { name: "Preview change" }));
    await user.click(await screen.findByRole("checkbox"));
    await user.click(screen.getByRole("button", { name: "Save data directory" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Nothing was changed");
    expect(onSaved).not.toHaveBeenCalled();
    await waitFor(() => expect(client.preview).toHaveBeenCalledTimes(2));
  });

  it("reloads the saved setting instead of claiming nothing changed when the save cannot be confirmed", async () => {
    const user = userEvent.setup();
    const onSaved = vi.fn();
    const client = api({ apply: vi.fn().mockRejectedValue(new TypeError("Failed to fetch")) });
    renderWithRouter(<DataDirectorySection environment={environment} labels={labels} api={client} onSaved={onSaved} />);

    await user.type(screen.getByLabelText("New data directory"), "data-archive");
    await user.click(screen.getByRole("button", { name: "Preview change" }));
    await user.click(await screen.findByRole("checkbox"));
    await user.click(screen.getByRole("button", { name: "Save data directory" }));

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("could not be confirmed");
    expect(alert).not.toHaveTextContent("Nothing was changed");
    expect(onSaved).toHaveBeenCalledTimes(1);
    await waitFor(() => expect(client.preview).toHaveBeenCalledTimes(2));
  });

  it("refreshes the saved setting when a successful response is lost", async () => {
    const user = userEvent.setup();
    const onSaved = vi.fn();
    const client = api({
      apply: vi.fn().mockRejectedValue(new Error("connection lost")),
      preview: vi.fn().mockResolvedValueOnce(preview()).mockResolvedValueOnce(preview({ status: "NoChange" })),
    });
    renderWithRouter(<DataDirectorySection environment={environment} labels={labels} api={client} onSaved={onSaved} />);
    await user.type(screen.getByLabelText("New data directory"), "data-archive");
    await user.click(screen.getByRole("button", { name: "Preview change" }));
    await user.click(await screen.findByRole("checkbox"));
    await user.click(screen.getByRole("button", { name: "Save data directory" }));
    expect(await screen.findByText(/requested directory is already saved/)).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(onSaved).toHaveBeenCalledTimes(1);
  });

  it("states a saved change that the running host has not applied yet", () => {
    renderWithRouter(<DataDirectorySection
      environment={{ ...environment, dataRoot: "/srv/meridian/data-archive", dataRootChangePendingRestart: true }}
      labels={labels}
      api={api()}
      onSaved={vi.fn()} />);

    expect(screen.getByRole("status")).toHaveTextContent("Restart the Meridian host to start using /srv/meridian/data-archive");
    expect(screen.getByText("/srv/meridian/data")).toBeInTheDocument();
  });
});
