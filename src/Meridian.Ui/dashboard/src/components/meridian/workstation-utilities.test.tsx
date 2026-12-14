import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderWithRouter } from "@/test/render";
import { WorkstationUtilities } from "@/components/meridian/workstation-utilities";
import { resetActivationProgressForTests } from "@/lib/first-run/activation";
import { WORKSTATION_API_ENDPOINTS } from "@/lib/workstation-endpoints";
import type { FirstRunStatus } from "@/features/first-run/types";
import type { SessionInfo } from "@/types";

const apiPostJson = vi.hoisted(() => vi.fn());
vi.mock("@/lib/api", () => ({ apiPostJson }));

const session: SessionInfo = {
  displayName: "Desk A",
  role: "Portfolio manager",
  environment: "paper",
  activeWorkspace: "portfolio",
  commandCount: 0
};

function status(allDone: boolean): FirstRunStatus {
  return {
    isComplete: true,
    goal: "monitor-investments",
    starterKitId: "personal-portfolio",
    dataChoice: "upload",
    workspace: {
      id: "primary",
      name: "Meridian Workspace",
      isSample: false,
      badge: "LOCAL",
      safetyMessage: "Local workspace data.",
      samplePackVersion: ""
    },
    starterKits: [],
    outcomes: [
      { key: "workspace-opened", label: "Open or create a workspace", actionLabel: "Open workspace", route: "/portfolio", isComplete: true, completedAtUtc: "2026-08-01T10:00:00Z" },
      { key: "data-imported", label: "Import sample or real data", actionLabel: "Import data", route: "/accounting/statement-import", isComplete: allDone, completedAtUtc: allDone ? "2026-08-01T10:05:00Z" : null }
    ],
    recommendedActions: [],
    sampleWorkspace: null
  };
}

afterEach(() => {
  apiPostJson.mockReset();
  resetActivationProgressForTests();
});

async function openUtilities() {
  const user = userEvent.setup();
  await user.click(screen.getByRole("button", { name: "Workstation utilities" }));
  return user;
}

describe("WorkstationUtilities", () => {
  it("opens without sending the desktop launch request", async () => {
    apiPostJson.mockResolvedValue({});
    renderWithRouter(<WorkstationUtilities session={session} signedInUsername="alex" firstRunStatus={status(true)} />);

    await openUtilities();

    expect(screen.getByRole("dialog", { name: "Workstation utilities" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Open desktop workstation" })).toBeInTheDocument();
    expect(apiPostJson).not.toHaveBeenCalled();
  });

  it("sends the desktop launch request only from its explicit action and reports the result", async () => {
    apiPostJson.mockResolvedValue({});
    renderWithRouter(<WorkstationUtilities session={session} />);
    const user = await openUtilities();

    await user.click(screen.getByRole("button", { name: "Open desktop workstation" }));

    expect(apiPostJson).toHaveBeenCalledTimes(1);
    expect(apiPostJson).toHaveBeenCalledWith(WORKSTATION_API_ENDPOINTS.desktopLaunch, { page: "Portfolio" });
    expect(await screen.findByRole("status")).toHaveTextContent("Desktop launch requested.");
  });

  it("shows an inline error when the desktop launch request fails", async () => {
    apiPostJson.mockRejectedValue(new Error("Desktop host unavailable"));
    renderWithRouter(<WorkstationUtilities session={session} />);
    const user = await openUtilities();

    await user.click(screen.getByRole("button", { name: "Open desktop workstation" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Desktop host unavailable");
  });

  it("closes on Escape and returns focus to the trigger", async () => {
    renderWithRouter(<WorkstationUtilities session={session} />);
    const user = await openUtilities();
    const trigger = screen.getByRole("button", { name: "Workstation utilities" });
    expect(trigger).toHaveAttribute("aria-expanded", "true");

    await user.keyboard("{Escape}");

    expect(screen.queryByRole("dialog", { name: "Workstation utilities" })).not.toBeInTheDocument();
    expect(trigger).toHaveAttribute("aria-expanded", "false");
    expect(trigger).toHaveFocus();
  });

  it("shows operator role and session details", async () => {
    renderWithRouter(<WorkstationUtilities session={session} signedInUsername="alex" />);
    await openUtilities();

    const details = screen.getByRole("region", { name: "Operator session" });
    expect(details).toHaveTextContent("alex");
    expect(details).toHaveTextContent("Portfolio manager");
    expect(details).toHaveTextContent("Desk A");
    expect(details).toHaveTextContent("paper");
  });

  it("holds the completed getting-started checklist and opens it", async () => {
    renderWithRouter(<WorkstationUtilities session={session} firstRunStatus={status(true)} />);
    const user = await openUtilities();

    await user.click(screen.getByRole("button", { name: "Getting started checklist" }));

    expect(await screen.findByText("You are set up")).toBeInTheDocument();
    expect(screen.getByText("Import sample or real data")).toBeInTheDocument();
  });

  it("leaves incomplete onboarding to the masthead chip", async () => {
    renderWithRouter(<WorkstationUtilities session={session} firstRunStatus={status(false)} />);
    await openUtilities();

    expect(screen.queryByRole("button", { name: "Getting started checklist" })).not.toBeInTheDocument();
  });

  it("offers activity history for constrained layouts and hands off to the activity drawer", async () => {
    const onOpenActivity = vi.fn();
    renderWithRouter(<WorkstationUtilities session={session} onOpenActivity={onOpenActivity} />);
    const user = await openUtilities();

    await user.click(screen.getByRole("button", { name: "Activity history" }));

    expect(onOpenActivity).toHaveBeenCalledTimes(1);
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "Workstation utilities" })).not.toBeInTheDocument());
  });
});
