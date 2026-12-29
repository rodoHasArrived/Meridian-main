import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { renderWithRouter } from "@/test/render";
import type { SetupAssistantPlanDto, SetupCapabilityDto, SetupPlanStepDto } from "@/types";
import { SetupAssistantPanel, defaultSetupAssistantApi, describeSaveFailure, type SetupAssistantApi } from "./setup-assistant-panel";
import { buildSetupAssistantViewModel, toggleDeferralRequest } from "./setup-assistant.view-model";

function capability(overrides: Partial<SetupCapabilityDto>): SetupCapabilityDto {
  return {
    id: "local-workspace",
    label: "Local workstation",
    outcome: "Open Meridian and keep local workspace data.",
    status: "Ready",
    statusDetail: "Every required prerequisite is verified by the host.",
    requiredPrerequisiteIds: [],
    optionalPrerequisiteIds: [],
    limitations: [],
    firstUseLabel: "Open the workstation",
    firstUseRoute: "/",
    usesSyntheticData: false,
    isSelected: true,
    wasPreviouslyVerified: false,
    lastVerifiedAtUtc: null,
    hasRegressed: false,
    ...overrides
  };
}

const ledgerStep: SetupPlanStepDto = {
  order: 1,
  prerequisiteId: "persistence-ledger",
  label: "Ledger database connection",
  status: "NotConfigured",
  detail: "No ledger database connection is configured. This host has no ledger store, so ledger books and journal posting are unavailable.",
  remediation: {
    summary: "Set MERIDIAN_DATABASE_URL in the host environment and restart Meridian.",
    actionLabel: null,
    route: null,
    configurationKeys: ["MERIDIAN_DATABASE_URL", "MERIDIAN_LEDGER_CONNECTION_STRING"],
    requiresHostRestart: true,
    documentationPath: "docs/reference/environment-variables.md"
  },
  unblocksCapabilityIds: ["investment-accounting"],
  isDeferred: false
};

function plan(overrides: Partial<SetupAssistantPlanDto> = {}): SetupAssistantPlanDto {
  return {
    evaluatedAtUtc: "2026-12-07T12:00:00Z",
    evaluatedBy: "host",
    selectedProfileId: "accounting-reconciliation",
    additionalCapabilityIds: [],
    environment: {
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
      existingInstallationSignals: ["A host configuration file exists."],
      effectiveDataRoot: "/srv/meridian/data",
      dataRootChangePendingRestart: false,
      dataRootAccessDenied: false
    },
    profiles: [
      { id: "minimal-offline", label: "Minimal or offline", description: "Local only.", capabilityIds: ["local-workspace"] },
      { id: "accounting-reconciliation", label: "Investment accounting", description: "Books and close.", capabilityIds: ["local-workspace", "investment-accounting"] }
    ],
    capabilities: [
      capability({}),
      capability({
        id: "investment-accounting",
        label: "Investment accounting",
        status: "NotConfigured",
        statusDetail: "Needs: Ledger database connection (not configured)",
        firstUseLabel: null,
        firstUseRoute: null,
        wasPreviouslyVerified: true,
        lastVerifiedAtUtc: "2026-12-01T09:00:00Z",
        hasRegressed: true
      }),
      capability({ id: "live-execution", label: "Live trading", status: "RestrictedByAuthorization", requiredPrerequisiteIds: ["execution-approval"], isSelected: false, firstUseLabel: null, firstUseRoute: null })
    ],
    prerequisites: [
      { id: "execution-approval", label: "Live execution approval", status: "Restricted", detail: "Review execution authority on the host.", authority: "Governed", remediation: null, isDeferred: false },
      { id: "persistence-ledger", label: "Ledger database connection", status: "NotConfigured", detail: "", authority: "HostEnvironment", remediation: null, isDeferred: false },
      { id: "persistence-security-master", label: "Security Master database connection", status: "NotConfigured", detail: "", authority: "HostEnvironment", remediation: null, isDeferred: true }
    ],
    plan: [ledgerStep],
    notices: ["Readiness is evaluated by the Meridian host each time this page loads."],
    ...overrides
  };
}

function fakeApi(initial: SetupAssistantPlanDto): SetupAssistantApi & { update: ReturnType<typeof vi.fn>; recheck: ReturnType<typeof vi.fn> } {
  return {
    load: vi.fn().mockResolvedValue(initial),
    update: vi.fn().mockResolvedValue(initial),
    recheck: vi.fn().mockResolvedValue(initial)
  };
}

describe("SetupAssistantPanel", () => {
  it("lists missing prerequisites with where they are configured, and flags regressions in words", async () => {
    renderWithRouter(<SetupAssistantPanel api={fakeApi(plan())} />);

    const steps = await screen.findByRole("list", { name: "Setup steps" });
    expect(within(steps).getByText("1. Ledger database connection")).toBeInTheDocument();
    expect(within(steps).getByText("MERIDIAN_DATABASE_URL")).toBeInTheDocument();
    expect(within(steps).getByText("Takes effect after the host restarts.")).toBeInTheDocument();
    expect(within(steps).getByText(/Unblocks: Investment accounting/)).toBeInTheDocument();

    const capabilities = screen.getByRole("list", { name: "Selected capabilities" });
    expect(within(capabilities).getByText("Not configured")).toBeInTheDocument();
    expect(within(capabilities).getByText(/it is no longer ready/)).toBeInTheDocument();
    // A capability that is not ready offers no first-use link.
    expect(within(capabilities).queryByRole("link", { name: "Open Accounting" })).not.toBeInTheDocument();
    expect(within(capabilities).getByRole("link", { name: "Open the workstation" })).toBeInTheDocument();
  });

  it("reads the generated price setting only when opened, and refreshes the plan after a change", async () => {
    const user = userEvent.setup();
    const state = { savedEnabled: true, runningEnabled: true, setOutsideFile: false, summary: "Generated prices are on.", realSources: [], enableConsequences: [] };
    const generatedPrices = {
      load: vi.fn().mockResolvedValue(state),
      update: vi.fn().mockResolvedValue({ applied: true, message: "Generated prices are off.", state: { ...state, savedEnabled: false, runningEnabled: false } })
    };
    const api = { ...fakeApi(plan()), generatedPrices };
    renderWithRouter(<SetupAssistantPanel api={api} />);

    const summary = await screen.findByText("Generated prices for offline work");
    expect(generatedPrices.load).not.toHaveBeenCalled();
    await user.click(summary);
    await user.click(await screen.findByRole("button", { name: "Turn off generated prices" }));

    await waitFor(() => expect(api.load).toHaveBeenCalledTimes(2));
    expect(await screen.findByText("Generated prices are off.")).toBeInTheDocument();
  });

  it("defers a step through personal progress, keeping existing deferrals", async () => {
    const api = fakeApi(plan());
    const user = userEvent.setup();
    renderWithRouter(<SetupAssistantPanel api={api} />);

    await user.click(await screen.findByRole("button", { name: "Defer for now" }));

    expect(api.update).toHaveBeenCalledWith({
      profileId: null,
      additionalCapabilityIds: null,
      deferredPrerequisiteIds: ["persistence-security-master", "persistence-ledger"]
    });
  });

  it("previews additions, kept extras and shared requirements without saving or probing", async () => {
    const initial = plan();
    const api = fakeApi(plan({
      selectedProfileId: "minimal-offline",
      additionalCapabilityIds: ["local-workspace"],
      profiles: [...initial.profiles, { id: "trading-execution", label: "Trading and execution", description: "Prepare only.", capabilityIds: ["live-execution", "paper-execution"] }],
      capabilities: [capability({}), initial.capabilities[2]!, capability({
        id: "paper-execution", label: "Paper trading", status: "AvailableUnverified", isSelected: false,
        usesSyntheticData: true, requiredPrerequisiteIds: ["persistence-security-master", "persistence-ledger"]
      })],
      plan: []
    }));
    const user = userEvent.setup();
    renderWithRouter(<SetupAssistantPanel api={api} />);
    const select = await screen.findByRole("combobox");
    await user.selectOptions(select, "trading-execution");
    const preview = within(screen.getByRole("region", { name: "Goal preview" }));
    expect(preview.getByText("Local workstation")).toBeVisible();
    expect(preview.getByText("Synthetic data")).toBeVisible();
    expect(preview.getByText("Separate approval")).toBeVisible();
    expect(preview.getByText("Host environment · Deferred")).toBeVisible();
    expect(preview.getByText("New required prerequisites (3)")).toBeVisible();
    await user.click(preview.getByRole("button", { name: "Cancel preview" }));
    expect(select).toHaveFocus();
    expect(select).toHaveValue("minimal-offline");
    expect(api.update).not.toHaveBeenCalled();
    expect(api.recheck).not.toHaveBeenCalled();
  });

  it("does not accept a goal with missing shared host evidence", async () => {
    const api = fakeApi(plan({ capabilities: [capability({ requiredPrerequisiteIds: ["data-root"] })] }));
    renderWithRouter(<SetupAssistantPanel api={api} />);
    await userEvent.setup().selectOptions(await screen.findByRole("combobox"), "minimal-offline");
    expect(screen.getByRole("alert")).toHaveTextContent("Recheck readiness");
    expect(screen.getByRole("button", { name: "Save goal" })).toBeDisabled();
    expect(api.update).not.toHaveBeenCalled();
  });

  it("uses only the returned plan, reloads the saved selection and exposes optional evidence after restart", async () => {
    const saved = plan({ selectedProfileId: "minimal-offline", plan: [], capabilities: [
      capability({ optionalPrerequisiteIds: ["persistence-security-master"] })
    ] });
    const api = fakeApi(plan());
    api.update.mockResolvedValueOnce(saved);
    const user = userEvent.setup();
    const first = renderWithRouter(<SetupAssistantPanel api={api} />);
    await user.selectOptions(await screen.findByRole("combobox"), "minimal-offline");
    expect(screen.getByText(/Leaving the checklist/)).toHaveTextContent("Investment accounting");
    await user.click(screen.getByRole("button", { name: "Save goal" }));
    expect(screen.queryByRole("list", { name: "Setup steps" })).not.toBeInTheDocument();
    first.unmount();
    const resumed = fakeApi(saved);
    renderWithRouter(<SetupAssistantPanel api={resumed} />);
    expect(await screen.findByRole("combobox")).toHaveValue("minimal-offline");
    await user.click(screen.getByText("Inspect prerequisites for Local workstation"));
    expect(screen.getByText("Optional")).toBeVisible();
    expect(screen.getByText("Host environment · Deferred")).toBeVisible();
    expect(screen.getByRole("link", { name: "Open the workstation" })).toHaveAttribute("href", "/");
    expect(resumed.update).not.toHaveBeenCalled();
  });

  it("compares selected evidence by ID, drops stale drafts and withdraws comparisons on failure", async () => {
    const initial = plan({ capabilities: [capability({ requiredPrerequisiteIds: ["persistence-ledger"], optionalPrerequisiteIds: ["persistence-security-master"] })] });
    const api = fakeApi(initial);
    api.recheck.mockResolvedValueOnce(plan({
      capabilities: [capability({ status: "Degraded", requiredPrerequisiteIds: ["persistence-ledger"], optionalPrerequisiteIds: ["persistence-security-master"] })],
      prerequisites: [{ ...initial.prerequisites[1]!, status: "Unavailable" }]
    })).mockRejectedValueOnce(new Error("secret-test-token"));
    const user = userEvent.setup();
    renderWithRouter(<SetupAssistantPanel api={api} />);
    await user.selectOptions(await screen.findByRole("combobox"), "minimal-offline");
    await user.click(screen.getByRole("button", { name: "Recheck readiness" }));
    expect(await screen.findByText("Local workstation · Ready → Degraded")).toBeVisible();
    expect(screen.getByText("Ledger database connection · Not configured → Unavailable")).toBeVisible();
    expect(screen.getByText("Security Master database connection · Not configured → No evidence")).toBeVisible();
    expect(screen.queryByText(/unsaved/)).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Recheck readiness" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("unavailable");
    expect(screen.queryByText(/→|secret-test-token/)).not.toBeInTheDocument();
  });

  it("does not report stable statuses when the host changes the selection", async () => {
    const api = fakeApi(plan());
    api.recheck.mockResolvedValueOnce(plan({ capabilities: [capability({})] }));
    renderWithRouter(<SetupAssistantPanel api={api} />);
    await userEvent.setup().click(await screen.findByRole("button", { name: "Recheck readiness" }));
    expect(await screen.findByText(/host returned a different selection/)).toBeVisible();
  });

  it("does not imply completion when there are no actionable steps for governed capabilities", () => {
    const vm = buildSetupAssistantViewModel(plan({ plan: [], capabilities: [capability({ status: "RestrictedByAuthorization" })] }));
    expect(vm.summary).toContain("Inspect prerequisites");
    expect(vm.summary).not.toContain("No setup steps remain");
  });

  it("changes the goal and rechecks through the host", async () => {
    const api = fakeApi(plan());
    const user = userEvent.setup();
    renderWithRouter(<SetupAssistantPanel api={api} />);

    await user.selectOptions(await screen.findByLabelText("What do you want to do with Meridian?"), "minimal-offline");
    expect(api.update).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: "Save goal" }));
    expect(api.update).toHaveBeenCalledWith({ profileId: "minimal-offline", additionalCapabilityIds: null, deferredPrerequisiteIds: null });

    await user.click(screen.getByRole("button", { name: "Recheck readiness" }));
    await waitFor(() => expect(api.recheck).toHaveBeenCalledTimes(1));
  });

  it("shows governed live trading as separately governed, never ready", async () => {
    renderWithRouter(<SetupAssistantPanel api={fakeApi(plan())} />);

    const addable = await screen.findByRole("list", { name: "Capabilities you can add" });
    expect(within(addable).getByText("Live trading")).toBeInTheDocument();
    expect(within(addable).getAllByText("Governed separately").length).toBeGreaterThan(0);
  });

  it("inspects an additional capability without adding it or initiating a recheck", async () => {
    const user = userEvent.setup();
    const api = fakeApi(plan());
    renderWithRouter(<SetupAssistantPanel api={api} />);

    await user.click(await screen.findByText("Add a capability later"));
    const addable = screen.getByRole("list", { name: "Capabilities you can add" });
    await user.click(within(addable).getByText("Inspect prerequisites for Live trading"));
    expect(within(addable).getByText(/Live execution approval/)).toBeVisible();
    expect(within(addable).getByText("Review execution authority on the host.")).toBeVisible();
    expect(api.update).not.toHaveBeenCalled();
    expect(api.recheck).not.toHaveBeenCalled();
  });

  it("withdraws stale readiness after a failed recheck and recovers with a read-only retry", async () => {
    const user = userEvent.setup();
    const api = fakeApi(plan());
    api.recheck.mockRejectedValueOnce(new Error("Host timed out"));
    renderWithRouter(<SetupAssistantPanel api={api} />);

    expect(await screen.findByRole("link", { name: "Open the workstation" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Recheck readiness" }));
    expect(await screen.findByRole("alert")).toBeInTheDocument();
    expect(screen.queryByText("Ready")).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Open the workstation" })).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Retry readiness" }));
    expect(await screen.findByRole("link", { name: "Open the workstation" })).toBeInTheDocument();
    expect(api.load).toHaveBeenCalledTimes(2);
    expect(api.recheck).toHaveBeenCalledTimes(1);
    expect(api.update).not.toHaveBeenCalled();
  });

  it("shows nothing as ready when the host cannot be read", async () => {
    const api: SetupAssistantApi = {
      load: vi.fn().mockRejectedValueOnce(new Error("Request failed (503)")).mockResolvedValue(plan()),
      update: vi.fn(),
      recheck: vi.fn()
    };
    renderWithRouter(<SetupAssistantPanel api={api} />);

    expect(await screen.findByRole("alert")).toHaveTextContent("Nothing is shown as ready");
    expect(screen.queryByText("Ready")).not.toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "Retry readiness" }));
    expect(await screen.findByRole("link", { name: "Open the workstation" })).toBeInTheDocument();
    expect(api.load).toHaveBeenCalledTimes(2);
    expect(api.recheck).not.toHaveBeenCalled();
    expect(api.update).not.toHaveBeenCalled();
  });

  it.each([
    { status: 206 },
    { status: 200, headers: { "x-meridian-dev-fixture": "true" } },
    { status: 200, headers: { "content-range": "bytes 0-10/20" } }
  ] as ResponseInit[])("refuses incomplete or fixture evidence for reads and plan mutations", async init => {
    const fetch = vi.spyOn(globalThis, "fetch").mockImplementation(async () => new Response("{}", init));
    try {
      await expect(defaultSetupAssistantApi.load()).rejects.toThrow();
      await expect(defaultSetupAssistantApi.assessUpgrade!()).rejects.toThrow();
      await expect(defaultSetupAssistantApi.recheck()).rejects.toThrow();
      await expect(defaultSetupAssistantApi.update({ profileId: "custom", additionalCapabilityIds: null, deferredPrerequisiteIds: null })).rejects.toThrow();
      expect(fetch).toHaveBeenCalledWith(expect.any(String), expect.objectContaining({ cache: "no-store" }));
    } finally {
      fetch.mockRestore();
    }
  });

  it("invalidates upgrade evidence after a storage save and fails closed when refreshing the plan", async () => {
    const api = fakeApi(plan());
    const user = userEvent.setup();
    const preview = {
      status: "CanApply", proposedValue: "next", currentValue: "data", findings: [],
      affectedCapabilityIds: [], summary: "Save new location", requiresHostRestart: true
    };
    let fail!: (error: Error) => void;
    const refresh = new Promise<SetupAssistantPlanDto>((_, reject) => { fail = reject; });
    api.load = vi.fn().mockResolvedValueOnce(plan()).mockReturnValueOnce(refresh);
    api.assessUpgrade = vi.fn().mockResolvedValue({
      status: "NeedsAttention", summary: "Prior evidence", checks: [], notices: [], evaluatedAtUtc: plan().evaluatedAtUtc
    });
    api.previewDataRoot = vi.fn().mockResolvedValue(preview);
    api.applyDataRoot = vi.fn().mockResolvedValue({ applied: true, message: "Saved.", preview });
    renderWithRouter(<SetupAssistantPanel api={api} />);

    await user.click(await screen.findByRole("button", { name: "Assess upgrade readiness" }));
    expect(await screen.findByText("Prior evidence")).toBeInTheDocument();
    await user.click(screen.getByText("Change the data directory"));
    await user.type(screen.getByLabelText("New data directory"), "next");
    await user.click(screen.getByRole("button", { name: "Preview change" }));
    await user.click(await screen.findByRole("button", { name: "Save data directory" }));
    expect(await screen.findByText("Refreshing storage evidence…")).toBeInTheDocument();
    expect(screen.queryByText(/Prior evidence|^Ready$/)).not.toBeInTheDocument();
    fail(new Error("Password=synthetic-secret"));
    expect(await screen.findByRole("alert")).toHaveTextContent("Nothing is shown as ready");
    expect(screen.queryByText(/synthetic-secret|Prior evidence|^Ready$/)).not.toBeInTheDocument();
    expect(api.assessUpgrade).toHaveBeenCalledTimes(1);
  });

  it("removes a capability the operator added, and offers no removal for the goal's own", async () => {
    const added = plan({
      additionalCapabilityIds: ["live-execution", "investment-accounting"],
      capabilities: plan().capabilities.map((item) => ({ ...item, isSelected: true }))
    });
    const api = fakeApi(added);
    renderWithRouter(<SetupAssistantPanel api={api} />);

    await userEvent.setup().click(await screen.findByRole("button", { name: "Remove Live trading from my setup" }));

    expect(api.update).toHaveBeenCalledWith({
      profileId: null, additionalCapabilityIds: ["investment-accounting"], deferredPrerequisiteIds: null
    });
    // The goal includes investment accounting, so dropping the extra entry would change nothing.
    expect(screen.queryByRole("button", { name: "Remove Investment accounting from my setup" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Remove Local workstation from my setup" })).not.toBeInTheDocument();
  });

  it("keeps the previous plan when a progress update fails", async () => {
    const api = fakeApi(plan());
    api.update.mockRejectedValueOnce(new Error("Unknown setup profile"));
    const user = userEvent.setup();
    renderWithRouter(<SetupAssistantPanel api={api} />);

    await user.selectOptions(await screen.findByLabelText("What do you want to do with Meridian?"), "minimal-offline");
    expect(api.update).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: "Save goal" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Unknown setup profile");
    expect(screen.getByRole("list", { name: "Setup steps" })).toBeInTheDocument();
  });
});

describe("describeSaveFailure", () => {
  it("explains that saving needs a signed-in session", () => {
    expect(describeSaveFailure(new Error("Request failed (401)"))).toContain("requires signing in");
  });
});

describe("setup assistant view model", () => {
  it("summarises readiness, remaining steps, and regressions", () => {
    const vm = buildSetupAssistantViewModel(plan());
    expect(vm.summary).toBe("1 of 2 selected capabilities are verified ready. 1 setup step remains. 1 previously verified capability is no longer ready.");
  });

  it("toggles a deferral off again", () => {
    const deferred = plan();
    expect(toggleDeferralRequest(deferred, "persistence-security-master").deferredPrerequisiteIds).toEqual([]);
  });
});
