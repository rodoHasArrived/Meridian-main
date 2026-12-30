// @vitest-environment node
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import {
  WORKSTATION_MOUNTED_ROUTE_PATTERNS,
  isMountedWorkstationRoute,
  resolveWorkstationRoutePresentation
} from "@/lib/workstation-route-presentation";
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
      isDetail: false,
      isNotFound: false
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

  it.each([
    ["/trading/does-not-exist", "Trading"],
    ["/strategy/runs", "Strategy"],
    ["/portfolio/positions", "Portfolio"],
    ["/data/unknown", "Data"],
    ["/settings/unknown", "Settings"]
  ])("names unmounted %s as route not found", (pathname, workspaceLabel) => {
    expect(resolveWorkstationRoutePresentation(pathname)).toMatchObject({
      workspaceLabel,
      pageTitle: "Route not found",
      navigationLabel: "Route not found",
      documentTitle: `Route not found - ${workspaceLabel} - Meridian`,
      announcement: "Route not found.",
      isNotFound: true
    });
  });

  it("keeps catch-all and parameterized routes known", () => {
    expect(isMountedWorkstationRoute("/accounting/anything")).toBe(true);
    expect(isMountedWorkstationRoute("/reporting/anything")).toBe(true);
    expect(isMountedWorkstationRoute("/settings/providers/alpaca/setup")).toBe(true);
    expect(isMountedWorkstationRoute("/records/instrument/sec-1")).toBe(true);
    expect(isMountedWorkstationRoute("/records/unknown/sec-1")).toBe(false);
  });

  it("lists every literal route path app.tsx mounts", () => {
    const appSource = readFileSync(fileURLToPath(new URL("../app.tsx", import.meta.url)), "utf8");
    const literalPaths = [...appSource.matchAll(/<Route path="([^"]+)"/g)].map((match) => match[1]).filter((path) => path !== "*");
    expect(literalPaths.length).toBeGreaterThan(30);
    expect(WORKSTATION_MOUNTED_ROUTE_PATTERNS).toContain("/accounting/*");
    for (const path of literalPaths) {
      // Literal paths under a catch-all ("/accounting/*") are covered by that pattern.
      const sample = path.replace(/:[^/]+/g, "sample").replace(/\*$/, "sample");
      expect(isMountedWorkstationRoute(sample), path).toBe(true);
    }
  });

  // app.tsx derives the data-loading lane from workspaceKey; legacy roots load the lane they redirect to.
  it.each([
    ["/research/runs", "strategy"],
    ["/data-operations/backfills", "data"],
    ["/governance", "accounting"],
    ["/data/security-master", "accounting"],
    ["/records/instrument/sec-1", "portfolio"],
    ["/records/unknown", "trading"]
  ])("resolves the workspace lane of %s to %s", (pathname, workspaceKey) => {
    expect(resolveWorkstationRoutePresentation(pathname).workspaceKey).toBe(workspaceKey);
  });
});

describe("mounted route page titles", () => {
  it("names every concrete mounted route by a task title, not a joined path", () => {
    const appSource = readFileSync(fileURLToPath(new URL("../app.tsx", import.meta.url)), "utf8");
    const literalPaths = [...appSource.matchAll(/<Route path="([^"]+)"/g)].map((match) => match[1]);
    const concretePaths = [...new Set([...literalPaths, ...WORKSTATION_MOUNTED_ROUTE_PATTERNS])]
      .filter((path) => !path.includes("*"))
      .map((path) => path.replace(/:[A-Za-z]+/g, "sample"));
    expect(concretePaths).toContain("/accounting/journal-entries/detail");
    for (const path of concretePaths) {
      const presentation = resolveWorkstationRoutePresentation(path);
      expect(presentation.isNotFound, path).toBe(false);
      expect(presentation.pageTitle, path).not.toContain(" / ");
    }
    expect(resolveWorkstationRoutePresentation("/accounting/journal-entries/detail").pageTitle).toBe("Journal entry");
    expect(resolveWorkstationRoutePresentation("/accounting/approvals/inbox").pageTitle).toBe("Close plan approvals");
    expect(resolveWorkstationRoutePresentation("/accounting/reconciliation/match").pageTitle).toBe("Match reconciliation");
    expect(resolveWorkstationRoutePresentation("/accounting/accounts/detail").pageTitle).toBe("Account detail");
    expect(resolveWorkstationRoutePresentation("/accounting/security-master/detail").pageTitle).toBe("Security detail");
    expect(resolveWorkstationRoutePresentation("/reporting/runs/detail").pageTitle).toBe("Report run");
  });
});
