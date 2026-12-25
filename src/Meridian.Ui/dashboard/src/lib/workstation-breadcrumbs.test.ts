import { describe, expect, it } from "vitest";
import { buildOperatingScopeFromSearch } from "@/app-shell.operating-scope";
import { buildWorkstationBreadcrumbs } from "@/lib/workstation-breadcrumbs";
import { isMountedWorkstationRoute, resolveWorkstationRoutePresentation } from "@/lib/workstation-route-presentation";

function crumbs(route: string, scopeSearch = "") {
  const [pathname, query = ""] = route.split("?", 2);
  const search = query ? `?${query}` : "";
  return buildWorkstationBreadcrumbs({
    presentation: resolveWorkstationRoutePresentation(pathname, search),
    pathname,
    search,
    operatingScope: buildOperatingScopeFromSearch(scopeSearch, null, pathname)
  });
}

describe("buildWorkstationBreadcrumbs", () => {
  it("is a single current Today crumb on the Daily Control Tower", () => {
    expect(crumbs("/")).toEqual([{ label: "Today", route: null, current: true }]);
    expect(crumbs("/today")).toEqual([{ label: "Today", route: null, current: true }]);
  });

  it("starts every other trail at Home and ends in the current page", () => {
    expect(crumbs("/trading/orders")).toEqual([
      { label: "Today", route: "/", current: false },
      { label: "Trading", route: "/trading", current: false },
      { label: "Orders", route: null, current: true }
    ]);
    expect(crumbs("/trading")).toEqual([
      { label: "Today", route: "/", current: false },
      { label: "Trading", route: null, current: true }
    ]);
  });

  it("adds a parent crumb only for implemented destination routes", () => {
    const trail = crumbs("/accounting/journal-entries/detail");
    expect(trail.map((crumb) => crumb.label)).toEqual(["Today", "Accounting", "Adjustments", "Journal entry"]);
    trail.filter((crumb) => crumb.route).forEach((crumb) => {
      expect(isMountedWorkstationRoute(crumb.route!.split("?", 1)[0])).toBe(true);
    });

    expect(crumbs("/accounting/approvals/inbox").map((crumb) => crumb.label))
      .toEqual(["Today", "Accounting", "Approvals", "Close plan approvals"]);
    expect(crumbs("/accounting/reconciliation/match").map((crumb) => crumb.label))
      .toEqual(["Today", "Accounting", "Reconciliation", "Match reconciliation"]);

    // "/data/import" is a destination; "/settings/providers/x" is not, so it is skipped.
    expect(crumbs("/data/import/start").map((crumb) => crumb.label)).toEqual(["Today", "Data", "Import data", "Start import"]);
    expect(crumbs("/settings/providers/alpaca/setup").map((crumb) => crumb.label))
      .toEqual(["Today", "Settings", "Provider Connections", "Provider setup"]);
  });

  it("carries only the allowlisted Accounting context to Accounting ancestors", () => {
    const trail = crumbs(
      "/accounting/journal-entries/detail?ledgerBookId=book-1&periodId=p-1&fundProfileId=f-1&workflowStatus=open&journalEntryId=je-9&tab=lines&approvalId=a-1"
    );
    expect(trail[1].route).toBe("/accounting?fundProfileId=f-1&ledgerBookId=book-1&periodId=p-1&workflowStatus=open");
    expect(trail[2].route).toBe("/accounting/journal-entries?fundProfileId=f-1&ledgerBookId=book-1&periodId=p-1&workflowStatus=open");
    expect(trail.map((crumb) => crumb.route ?? "").join(" ")).not.toMatch(/journalEntryId|tab=|approvalId/);
  });

  it("does not carry Accounting context outside Accounting", () => {
    expect(crumbs("/trading/orders?ledgerBookId=book-1")[1].route).toBe("/trading");
  });

  it("keeps the operating scope on Home and workspace crumbs", () => {
    const trail = crumbs("/trading/orders", "?fundId=fund-1");
    expect(trail[0].route).toContain("fundId=fund-1");
    expect(trail[1].route).toContain("fundId=fund-1");
  });

  it("does not invent parents for an unmounted route", () => {
    expect(crumbs("/trading/not-a-page").map((crumb) => crumb.label)).toEqual(["Today", "Trading", "Route not found"]);
  });
});
