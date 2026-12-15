// @vitest-environment node
import { describe, expect, it } from "vitest";
import { buildWorkspaceHeaderViewModel } from "@/components/meridian/workspace-header.view-model";
import { workspaceForKey } from "@/lib/workspace";
import type { SessionInfo } from "@/types";

const session: SessionInfo = {
  displayName: "Ops Desk",
  role: "Operator",
  environment: "paper",
  activeWorkspace: "trading",
  commandCount: 8
};

describe("workspace header view model", () => {
  it("builds global workspace context and a disabled refresh action while loading", () => {
    const model = buildWorkspaceHeaderViewModel({
      workspace: workspaceForKey("trading"),
      session,
      canRefresh: true,
      refreshing: true
    });

    expect(model.title).toBe("Trading");
    expect(model.eyebrow).toBe("Workspace");
    expect(model.badges).toEqual([]);
    expect(model.maturityNote).toBe("Product maturity: Available.");
    expect(model.aboutLabel).toBe("About Trading");
    expect(model.metaItems).toEqual([]);
    expect(model.sessionLabel).toBe("Ops Desk");
    expect(model.sessionRoleLabel).toBe("Operator");
    expect(model.refreshAction).toEqual({
      label: "Refreshing",
      ariaLabel: "Refreshing Trading workspace data",
      title: "Trading workspace data is refreshing",
      disabled: true,
      disabledReason: "Trading workspace data is refreshing.",
      busy: true
    });
    expect(model.liveAnnouncement).toBe("Refreshing Trading workspace data.");
    expect(model.ariaBusy).toBe(true);
  });

  it("uses the page name that ends the breadcrumb as the heading", () => {
    const model = buildWorkspaceHeaderViewModel({
      workspace: workspaceForKey("trading"),
      session,
      canRefresh: false,
      pageTitle: "Orders"
    });

    expect(model.title).toBe("Orders");
    expect(model.aboutLabel).toBe("About Trading");
  });

  it("keeps pending session and setup status explicit", () => {
    const model = buildWorkspaceHeaderViewModel({
      workspace: workspaceForKey("settings"),
      session: null,
      canRefresh: false
    });

    expect(model.badges).toEqual([
      { id: "maturity", label: "Setup", variant: "warning", ariaLabel: "Settings product maturity: Setup" }
    ]);
    expect(model.metaItems).toEqual([]);
    expect(model.maturityNote).toBe("Product maturity: Setup.");
    expect(model.sessionLabel).toBe("Loading session");
    expect(model.sessionRoleLabel).toBeNull();
    expect(model.sessionPillAriaLabel).toBe("Session context loading");
    expect(model.refreshAction).toBeNull();
  });

  it("states every product maturity in About and keeps only Preview and Setup visible as a badge", () => {
    for (const [key, maturity, badgeVariant] of [
      ["portfolio", "Preview", "research"],
      ["settings", "Setup", "warning"],
      ["data", "Available", null]
    ] as const) {
      const model = buildWorkspaceHeaderViewModel({ workspace: workspaceForKey(key), session, canRefresh: true });
      expect(model.badges.map((badge) => [badge.label, badge.variant])).toEqual(badgeVariant ? [[maturity, badgeVariant]] : []);
      expect(model.maturityNote).toBe(`Product maturity: ${maturity}.`);
    }
  });

  it("keeps refresh enabled without a disabled reason when data is idle", () => {
    const model = buildWorkspaceHeaderViewModel({
      workspace: workspaceForKey("portfolio"),
      session,
      canRefresh: true,
      refreshing: false
    });

    expect(model.refreshAction).toMatchObject({
      label: "Refresh",
      ariaLabel: "Refresh Portfolio workspace data",
      disabled: false,
      disabledReason: null,
      busy: false
    });
    expect(model.ariaBusy).toBe(false);
  });
});

it.each(["seeded", "simulated", "sample", "unknown"] as const)("does not announce a live environment for %s provenance", (dataProvenance) => {
  const model = buildWorkspaceHeaderViewModel({
    workspace: workspaceForKey("trading"),
    session: { ...session, environment: "live" },
    dataProvenance,
    canRefresh: true
  });
  expect(model.isLiveEnvironment).toBe(false);
  expect(model.liveBanner).toBeNull();
});

it("retains the real-money alarm when real provenance and the live session agree", () => {
  const model = buildWorkspaceHeaderViewModel({
    workspace: workspaceForKey("trading"),
    session: { ...session, environment: "live" },
    dataProvenance: "real",
    canRefresh: true
  });
  expect(model.isLiveEnvironment).toBe(true);
  expect(model.liveBanner).toMatchObject({ role: "alert", ariaLive: "assertive", label: "LIVE ENVIRONMENT" });
});
