import { render, screen } from "@testing-library/react";
import { WorkstationStatusBar, buildWorkstationStatusItems } from "./workstation-status-bar";

describe("WorkstationStatusBar", () => {
  it("renders status items with pushed workspace layout marker", () => {
    render(
      <WorkstationStatusBar
        items={[
          { key: "session", label: "Session", value: "paper", status: "ok" },
          { key: "data", label: "Data", value: "demo fixtures", status: "warn" },
          { key: "sync", label: "Sync", value: "failed", status: "err" },
          { key: "workspace", label: "Workspace", value: "Accounting", push: true }
        ]}
      />
    );

    expect(screen.getByRole("contentinfo", { name: "Workstation status" })).toBeInTheDocument();
    expect(screen.getByText("paper")).toBeInTheDocument();
    expect(screen.getByText("demo fixtures")).toBeInTheDocument();
    expect(screen.getByText("failed")).toBeInTheDocument();
    expect(screen.getByText("Accounting").closest(".workstation-statusbar-item"))
      .toHaveClass("workstation-statusbar-item-push");
    expect(document.querySelector(".workstation-statusbar-dot-ok")).toBeInTheDocument();
    expect(document.querySelector(".workstation-statusbar-dot-warn")).toBeInTheDocument();
    expect(document.querySelector(".workstation-statusbar-dot-err")).toBeInTheDocument();
  });

  it("builds ok, warn, and error status text from shell state", () => {
    const items = buildWorkstationStatusItems({
      workspaceLabel: "Reporting",
      refreshing: true,
      hasError: true
    });

    expect(items).toEqual([
      { key: "sync", status: "err", label: "Sync", value: "attention required" }
    ]);
  });

  it("states dropped pipeline events as their own segment and stays silent without a counted total", () => {
    const base = { workspaceLabel: "Data", refreshing: false, hasError: false };

    expect(buildWorkstationStatusItems({ ...base, droppedEvents: { total: 1204, symbols: 3 } }).at(-1))
      .toEqual({ key: "dropped", status: "warn", label: "Dropped", value: "1,204 events · 3 symbols" });
    expect(buildWorkstationStatusItems({ ...base, droppedEvents: { total: 1, symbols: 1 } }).at(-1)?.value)
      .toBe("1 event · 1 symbol");
    for (const droppedEvents of [null, undefined, { total: 0, symbols: 0 }]) {
      expect(buildWorkstationStatusItems({ ...base, droppedEvents }).map((item) => item.key)).toEqual(["sync"]);
    }
  });

  it("keeps the normal footer focused on sync without repeating route or provider inventory", () => {
    expect(buildWorkstationStatusItems({
      workspaceLabel: "Portfolio",
      refreshing: false,
      hasError: false
    })).toEqual([
      { key: "sync", status: "ok", label: "Sync", value: "up to date" }
    ]);
  });

  it("holds connectivity and freshness only, never the attention queue's items", () => {
    const items = buildWorkstationStatusItems({ workspaceLabel: "Accounting", refreshing: false, hasError: false });
    expect(items.map((item) => item.key)).toEqual(["sync"]);
    expect(items.some((item) => item.label === "Attention")).toBe(false);
  });
  it("never says up to date while the page's own freshness needs review", () => {
    const build = (pageFreshness: Parameters<typeof buildWorkstationStatusItems>[0]["pageFreshness"]) =>
      buildWorkstationStatusItems({ workspaceLabel: "Portfolio", refreshing: false, hasError: false, pageFreshness });

    // The Portfolio posture strip says "Freshness: Stale · 187d ago"; the footer repeats it.
    expect(build({ tone: "review", value: "Stale · 187d ago" })).toEqual([
      { key: "sync", status: "ok", label: "Sync", value: "connected" },
      { key: "freshness", status: "warn", label: "Freshness", value: "Stale · 187d ago" }
    ]);
    expect(build({ tone: "blocked", value: null })[1])
      .toEqual({ key: "freshness", status: "err", label: "Freshness", value: "blocked" });
    for (const items of [build({ tone: "review", value: "Stale" }), build({ tone: "blocked", value: "Unavailable" })]) {
      expect(items.map((item) => item.value)).not.toContain("up to date");
    }

    // A fresh page, a page with no posture strip, and an unreported tone leave Sync as it was.
    expect(build({ tone: "ready", value: "2s ago" })[0].value).toBe("up to date");
    expect(build({ tone: "unknown", value: "Not available" })[0].value).toBe("up to date");
    expect(build(null).map((item) => item.key)).toEqual(["sync"]);
  });

  it("reports page freshness beside sync without repeating navigation", () => {
    expect(buildWorkstationStatusItems({
      workspaceLabel: "Portfolio",
      refreshing: false,
      hasError: false,
      pageFreshness: { tone: "review", value: "Stale · 187d ago" }
    })).toEqual([
      { key: "sync", status: "ok", label: "Sync", value: "connected" },
      { key: "freshness", status: "warn", label: "Freshness", value: "Stale · 187d ago" }
    ]);
  });

  it("keeps a long freshness sentence to one footer line", () => {
    const [, freshness] = buildWorkstationStatusItems({
      workspaceLabel: "Reporting",
      refreshing: false,
      hasError: false,
      pageFreshness: {
        tone: "review",
        value: "Loaded runs do not retain an as-of date; confirm the reporting period before release"
      }
    });

    expect(freshness.value.length).toBeLessThanOrEqual(56);
    expect(freshness.value.endsWith("…")).toBe(true);
  });

  it("starts from the shell's freshness, which a page can add to but never clear", () => {
    const build = (
      shellFreshness: Parameters<typeof buildWorkstationStatusItems>[0]["shellFreshness"],
      pageFreshness: Parameters<typeof buildWorkstationStatusItems>[0]["pageFreshness"] = null
    ) => buildWorkstationStatusItems({ workspaceLabel: "Today", refreshing: false, hasError: false, shellFreshness, pageFreshness });

    // Stale provider evidence in the masthead pill: no route says "up to date", even with no page row.
    expect(build({ tone: "review", value: "Providers 1 of 4 healthy" })).toEqual([
      { key: "sync", status: "ok", label: "Sync", value: "connected" },
      { key: "freshness", status: "warn", label: "Freshness", value: "Providers 1 of 4 healthy" }
    ]);
    // A fresh page does not clear a stale shell.
    expect(build({ tone: "review", value: "Providers 1 of 4 healthy" }, { tone: "ready", value: "2s ago" })[1].value).toBe("Providers 1 of 4 healthy");
    // A blocked page outranks a review shell.
    expect(build({ tone: "review", value: "Providers" }, { tone: "blocked", value: "Unavailable" })[1]).toMatchObject({ status: "err", value: "Unavailable" });
    // Every source current: up to date, and freshness is still stated.
    expect(build({ tone: "ready", value: null })).toEqual([
      { key: "sync", status: "ok", label: "Sync", value: "up to date" },
      { key: "freshness", status: "ok", label: "Freshness", value: "current" }
    ]);
    // Not yet verified is not "up to date".
    expect(build({ tone: "unknown", value: null })[0].value).toBe("connected");
    expect(build({ tone: "unknown", value: null })[1]).toMatchObject({ status: "warn", value: "not yet verified" });
  });
});
