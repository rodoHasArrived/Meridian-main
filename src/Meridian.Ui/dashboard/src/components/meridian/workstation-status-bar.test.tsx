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

  const refresh = { phase: "idle" as const, lastSucceededAt: null };

  it("reports an idle read and missing observations as unknown, including with healthy providers", () => {
    const items = buildWorkstationStatusItems({ refresh, shellFreshness: { tone: "ready", value: null } });
    expect(items).toEqual([
      { key: "sync", label: "Sync", value: "Refresh time unknown", status: "warn" },
      { key: "freshness", label: "Freshness", value: "unknown", status: "warn" }
    ]);
    expect(buildWorkstationStatusItems({ refresh, pageFreshness: { tone: "ready", value: "Not available" } })[1].value).toBe("unknown");
  });

  it.each([
    ["refreshing", "Refreshing", "warn"],
    ["partial", "Refresh incomplete", "warn"],
    ["failed", "Refresh failed", "err"]
  ] as const)("announces %s for a workspace or a panel", (phase, text, status) => {
    const lastSucceededAt = "2026-05-11T14:42:00Z";
    const workspace = buildWorkstationStatusItems({ refresh: { phase, lastSucceededAt } });
    const panel = buildWorkstationStatusItems({ refresh: { phase: "succeeded", lastSucceededAt }, pageRefresh: phase });
    expect(workspace[0]).toMatchObject({ value: text, status });
    expect(panel[0]).toEqual(workspace[0]);
    render(<WorkstationStatusBar items={panel} />);
    const footer = screen.getByRole("contentinfo", { name: "Workstation status" });
    expect(footer).toHaveAttribute("aria-live", "polite");
    expect(footer).toHaveAttribute("aria-atomic", "true");
    expect(footer).toHaveTextContent(text);
  });

  it("keeps a stale observation and a source warning visible alongside a successful refresh", () => {
    const items = buildWorkstationStatusItems({
      refresh: { phase: "succeeded", lastSucceededAt: "2026-05-11T14:42:00Z" },
      shellFreshness: { tone: "review", value: "Providers 1 of 4 healthy" },
      pageFreshness: { tone: "review", value: "Data stale · 187d ago" }
    });
    expect(items[0]).toMatchObject({ status: "ok", value: "Last refresh May 11, 2026, 14:42 UTC" });
    expect(items[1]).toMatchObject({ status: "warn", value: "Data stale · 187d ago" });
    expect(items[2]).toMatchObject({ status: "warn", value: "Providers 1 of 4 healthy" });
    expect(items.map(item => item.value)).not.toContain("up to date");
  });

  it("keeps the observation label when refresh failed and never invents a time", () => {
    const pageFreshness = { tone: "ready" as const, value: "2s ago" };
    const items = buildWorkstationStatusItems({ refresh: { phase: "failed", lastSucceededAt: null }, pageFreshness });
    expect(items[0].value).toBe("Refresh failed");
    expect(items[1].value).toBe("2s ago");
    expect(buildWorkstationStatusItems({ refresh: { phase: "succeeded", lastSucceededAt: "NaN" } })[0].value).toBe("Refresh time unknown");
  });

  it("keeps a long freshness sentence to one footer line", () => {
    const [, freshness] = buildWorkstationStatusItems({
      refresh, pageFreshness: { tone: "blocked", value: "No retained observation time was available for the latest requested reporting period" }
    });
    expect(freshness.status).toBe("err");
    expect(freshness.value.length).toBeLessThanOrEqual(56);
    expect(freshness.value.endsWith("…")).toBe(true);
  });

  it("states dropped pipeline events as their own segment and stays silent without a counted total", () => {
    const base = { refresh };

    expect(buildWorkstationStatusItems({ ...base, droppedEvents: { total: 1204, symbols: 3 } }).at(-1))
      .toEqual({ key: "dropped", status: "warn", label: "Dropped", value: "1,204 events · 3 symbols" });
    expect(buildWorkstationStatusItems({ ...base, droppedEvents: { total: 1, symbols: 1 } }).at(-1)?.value)
      .toBe("1 event · 1 symbol");
    for (const droppedEvents of [null, undefined, { total: 0, symbols: 0 }]) {
      expect(buildWorkstationStatusItems({ ...base, droppedEvents }).map((item) => item.key)).toEqual(["sync", "freshness"]);
    }
  });

});
