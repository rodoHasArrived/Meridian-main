// @vitest-environment node
import { describe, expect, it } from "vitest";
import { resolveWorkstationRoutePresentation } from "@/lib/workstation-route-presentation";
import { WORKSPACE_NAVIGATION_FEATURES } from "@/lib/workstation-features";
import { WORKSPACES, workspacePath } from "@/lib/workspace";

describe("resolveWorkstationRoutePresentation", () => {
  it.each(["/", "/today", "/today/"])("resolves %s to the Daily Control Tower with no workspace", (pathname) => {
    expect(resolveWorkstationRoutePresentation(pathname, "?view=readiness", "#queue")).toEqual({
      workspaceKey: null,
      workspaceLabel: null,
      pageTitle: "Daily Control Tower",
      navigationLabel: "Today",
      documentTitle: "Today - Meridian",
      announcement: "Today loaded.",
      isHome: true,
      isDetail: false
    });
  });

  it("names a workspace root by the workspace", () => {
    expect(resolveWorkstationRoutePresentation("/trading")).toMatchObject({
      workspaceKey: "trading",
      workspaceLabel: "Trading",
      pageTitle: "Trading",
      documentTitle: "Trading - Meridian",
      announcement: "Trading loaded.",
      isHome: false
    });
  });

  it("puts the page before the workspace", () => {
    expect(resolveWorkstationRoutePresentation("/trading/orders")).toMatchObject({
      pageTitle: "Orders",
      documentTitle: "Orders - Trading - Meridian",
      announcement: "Orders, Trading loaded."
    });
  });

  it("names a view of a route by the view the sidebar lists", () => {
    expect(resolveWorkstationRoutePresentation("/data/quotes", "?view=options")).toMatchObject({
      pageTitle: "Options screening",
      documentTitle: "Options screening - Data - Meridian"
    });
    expect(resolveWorkstationRoutePresentation("/data/quotes", "?view=watchlist").pageTitle).toBe("Market data");
  });

  it("uses the sidebar's primary name for every sidebar destination", () => {
    for (const workspace of WORKSPACES) {
      for (const feature of WORKSPACE_NAVIGATION_FEATURES[workspace.key]) {
        const [path, query = ""] = feature.route.split("?");
        const presentation = resolveWorkstationRoutePresentation(path, query ? `?${query}` : "");
        expect(presentation.workspaceKey).toBe(workspace.key);
        expect(presentation.pageTitle).toBe(path === workspacePath(workspace.key) ? workspace.label : feature.label);
      }
    }
  });

  it("names the Data destinations the way the sidebar does", () => {
    expect(resolveWorkstationRoutePresentation("/data/operations").pageTitle).toBe("Ingestion operations");
    expect(resolveWorkstationRoutePresentation("/data/backfills").pageTitle).toBe("Backfill queue");
    expect(resolveWorkstationRoutePresentation("/data/assurance").pageTitle).toBe("Storage assurance");
    expect(resolveWorkstationRoutePresentation("/data/import").pageTitle).toBe("Import data");
    expect(resolveWorkstationRoutePresentation("/data/query").pageTitle).toBe("SQL query");
    expect(resolveWorkstationRoutePresentation("/accounting/reconciliation").pageTitle).toBe("Reconciliation");
  });

  it("marks detail routes", () => {
    expect(resolveWorkstationRoutePresentation("/accounting/journal-entries/detail").isDetail).toBe(true);
    expect(resolveWorkstationRoutePresentation("/records/instrument/sec-1")).toMatchObject({
      isDetail: true,
      workspaceKey: "portfolio",
      pageTitle: "Instrument dossier"
    });
    expect(resolveWorkstationRoutePresentation("/accounting/journal-entries").isDetail).toBe(false);
  });
});
