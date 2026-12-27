// TimeSeriesChart, DivergingBars, CoverageStrip and ValueHeatmap: the chart primitives behind the
// Strategy Builder's diagnostics, plus the per-row colour CategoryBars gained for them.
import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { CategoryBars } from "./CategoryBars";
import { CoverageStrip, coverageLevel, coverageStripHeight } from "./CoverageStrip";
import { DivergingBars, divergingBarsHeight } from "./DivergingBars";
import { splitLineSegments, TimeSeriesChart } from "./TimeSeriesChart";
import { heatmapDomain, heatmapShade, ValueHeatmap } from "./ValueHeatmap";

const labels = ["2024-01-02", "2024-01-03", "2024-01-04", "2024-01-05", "2024-01-08"];
const line = { label: "z", color: "black", points: [1, 2, null, 4, null].map((value, index) => ({ index, value })) };

describe("TimeSeriesChart", () => {
  it("breaks a line at missing values", () => {
    expect(splitLineSegments(line.points)).toEqual([[{ index: 0, value: 1 }, { index: 1, value: 2 }], [{ index: 3, value: 4 }]]);
    expect(splitLineSegments([])).toEqual([]);
  });

  it("names the chart, describes it and gives a table alternative", () => {
    render(<TimeSeriesChart labels={labels} series={[line]} ariaLabel="z over time" ariaDescription="z rose."
      accessibleData={{ caption: "z by day", columns: ["Date", "z"], rows: [["2024-01-02", 1]] }} />);
    expect(screen.getByRole("img", { name: "z over time" })).toHaveAccessibleDescription("z rose.");
    expect(within(screen.getByRole("table", { name: "z by day" })).getByRole("rowheader")).toHaveTextContent("2024-01-02");
  });

  it("draws a path per run, a dot for an isolated value, threshold rules and both marker shapes", () => {
    const { container } = render(
      <TimeSeriesChart accessibleData="shown-in-page" labels={labels} series={[line]}
        thresholds={[{ label: "entry_z = 2", value: 2 }]}
        markers={[
          { id: "e", index: 1, value: 2, shape: "up", color: "orange", title: "rule entered on 2024-01-03" },
          { id: "x", index: 3, value: null, shape: "down", color: "orange", title: "rule exited on 2024-01-05: stop" }
        ]} />
    );
    const series = container.querySelector("[data-series='z']")!;
    expect(series.querySelectorAll("path")).toHaveLength(1);
    expect(series.querySelectorAll("circle")).toHaveLength(1);
    expect(container.querySelector("[data-threshold='entry_z = 2'] text")).toHaveTextContent("entry_z = 2");
    const markers = container.querySelectorAll("[data-chart-markers] polygon");
    expect([...markers].map((marker) => marker.getAttribute("data-marker-shape"))).toEqual(["up", "down"]);
    expect(markers[1]!.querySelector("title")).toHaveTextContent("rule exited on 2024-01-05: stop");
  });

  it("places markers by their own index whatever points the line keeps", () => {
    const sparse = { ...line, points: [{ index: 0, value: 1 }, { index: 4, value: 5 }] };
    const { container } = render(
      <TimeSeriesChart accessibleData="shown-in-page" labels={labels} series={[sparse]} markers={[{ id: "m", index: 2, value: 3, shape: "up", color: "red", title: "t" }]} />
    );
    // jsdom has no layout, so the fallback 960-wide canvas applies: plot from 64 to 948, five days.
    const first = container.querySelector("[data-chart-markers] polygon")!.getAttribute("points")!.split(" ")[0]!;
    expect(Number(first.split(",")[0])).toBeCloseTo(64 + 2 * ((948 - 64) / 4), 5);
  });

  it("reports a clicked marker by id only when asked to, and keeps markers hidden from assistive technology", () => {
    const onMarkerActivate = vi.fn();
    const marker = { id: "m", index: 2, value: 3, shape: "up" as const, color: "red", title: "t" };
    const { container, rerender } = render(<TimeSeriesChart accessibleData="shown-in-page" labels={labels} series={[line]} markers={[marker]} />);
    fireEvent.click(container.querySelector("[data-chart-markers] polygon")!);
    expect(container.querySelector("[data-chart-markers] polygon")!.getAttribute("style")).toBeNull();

    rerender(<TimeSeriesChart accessibleData="shown-in-page" labels={labels} series={[line]} markers={[marker]} onMarkerActivate={onMarkerActivate} />);
    fireEvent.click(container.querySelector("[data-chart-markers] polygon")!);

    expect(onMarkerActivate).toHaveBeenCalledExactlyOnceWith("m");
    expect(container.querySelector("[data-chart-markers]")).toHaveAttribute("aria-hidden", "true");
  });

  it("reports crosshair moves from the keyboard and draws the crosshair it is given", () => {
    const onCrosshairChange = vi.fn();
    const { container } = render(<TimeSeriesChart accessibleData="shown-in-page" labels={labels} series={[line]} crosshairIndex={2} onCrosshairChange={onCrosshairChange} />);
    fireEvent.keyDown(screen.getByRole("slider"), { key: "ArrowRight" });
    expect(onCrosshairChange).toHaveBeenCalledWith(3);
    expect(container.querySelector("[data-chart-crosshair]")).not.toBeNull();
  });

  it("renders an empty plot without series", () => {
    render(<TimeSeriesChart accessibleData="shown-in-page" labels={[]} series={[]} />);
    expect(screen.getByRole("img", { name: "Time series chart" })).toBeInTheDocument();
    expect(screen.queryByRole("slider")).not.toBeInTheDocument();
  });
});

describe("DivergingBars", () => {
  it("draws gains and losses either side of zero with their printed figures", () => {
    const { container } = render(
      <DivergingBars accessibleData="shown-in-page" ariaLabel="P&L by exit reason" rows={[
        { id: "a", label: "z_reverted", values: [2607.06], valueLabels: ["+2,607.06"] },
        { id: "b", label: "stop_loss", values: [-415.38], valueLabels: ["-415.38"] },
        { id: "c", label: "none", values: [null], valueLabels: ["Not available"] }
      ]} />
    );
    expect(screen.getByRole("img", { name: "P&L by exit reason" })).toBeInTheDocument();
    const gain = container.querySelector("[data-bar-row='a'] rect")!;
    const loss = container.querySelector("[data-bar-row='b'] rect")!;
    expect(gain.getAttribute("data-bar-sign")).toBe("positive");
    expect(loss.getAttribute("data-bar-sign")).toBe("negative");
    // The loss ends where the gain starts: at zero.
    expect(Number(loss.getAttribute("x")) + Number(loss.getAttribute("width"))).toBeCloseTo(Number(gain.getAttribute("x")), 5);
    expect(container.querySelector("[data-bar-row='c'] rect")).toBeNull();
    expect(screen.getByText("-415.38")).toBeInTheDocument();
  });

  it("draws one bar per series with a legend, and sizes itself by rows", () => {
    const { container } = render(
      <DivergingBars accessibleData="shown-in-page" series={[{ label: "Training", color: "grey" }, { label: "Test", color: "black" }]}
        rows={[{ id: "w1", label: "Window 1", values: [1000, -100], valueLabels: ["+1,000.00", "-100.00"] }]} />
    );
    expect(container.querySelectorAll("[data-bar-row='w1'] rect")).toHaveLength(2);
    expect(screen.getByText("Training")).toBeInTheDocument();
    expect(divergingBarsHeight(3, 2)).toBeGreaterThan(divergingBarsHeight(3, 1));
  });
});

describe("CoverageStrip", () => {
  it("grades a cell by how much of it is covered", () => {
    expect([coverageLevel(21, 21), coverageLevel(19, 21), coverageLevel(10, 21), coverageLevel(0, 21), coverageLevel(0, 0)])
      .toEqual(["full", "most", "some", "none", "empty"]);
    expect(coverageStripHeight(2)).toBeGreaterThan(coverageStripHeight(1));
  });

  it("draws a cell per period with hover text and lists only the levels present", () => {
    const { container } = render(
      <CoverageStrip accessibleData="shown-in-page" ariaLabel="Days with a bar" legend={{ full: "A bar every day", none: "No bars" }} ticks={[{ index: 0, label: "2024" }]}
        rows={[{ id: "A", label: "A · AAA", cells: [{ label: "Jan 2024", covered: 21, total: 21 }, { label: "Feb 2024", covered: 0, total: 20 }] }]} />
    );
    expect(screen.getByRole("img", { name: "Days with a bar" })).toBeInTheDocument();
    const cells = container.querySelectorAll("[data-coverage-row='A'] rect");
    expect([...cells].map((cell) => cell.getAttribute("data-coverage-level"))).toEqual(["full", "none"]);
    expect(cells[1]!.querySelector("title")).toHaveTextContent("A · AAA, Feb 2024: 0 of 20 days");
    expect([...container.querySelectorAll("[data-coverage-legend]")].map((entry) => entry.textContent)).toEqual(["A bar every day", "No bars"]);
    expect(screen.getByText("2024")).toBeInTheDocument();
  });
});

describe("ValueHeatmap", () => {
  const cells = [
    [{ value: 4200, text: "+4,200.00", emphasis: true, note: "best" }, { value: -2100, text: "-2,100.00" }],
    [{ value: null, text: "Failed", problem: true }, null]
  ];

  it("shades around zero when diverging and from the lowest value when sequential", () => {
    const domain = heatmapDomain(cells);
    expect(domain).toEqual({ min: -2100, max: 4200 });
    expect(heatmapShade(4200, domain, "diverging")).toEqual({ tone: "positive", strength: 1 });
    expect(heatmapShade(-2100, domain, "diverging")).toEqual({ tone: "negative", strength: 0.5 });
    expect(heatmapShade(0, domain, "diverging")).toEqual({ tone: "none", strength: 0 });
    expect(heatmapShade(null, domain, "diverging").tone).toBe("none");
    expect(heatmapShade(-2100, domain, "sequential")).toEqual({ tone: "positive", strength: 0 });
    expect(heatmapShade(4200, domain, "sequential").strength).toBe(1);
    expect(heatmapDomain([[null]])).toBeNull();
  });

  it("is a table that prints every figure, marks the best cell and carries a legend", () => {
    const { container } = render(
      <ValueHeatmap ariaLabel="Net P&L by window and threshold" rowTitle="window" columnTitle="threshold" rowLabels={["10", "20"]}
        columnLabels={["1", "1.5"]} cells={cells} scale="diverging" valueFmt={(value) => String(value)} emptyText="No run" />
    );
    const table = within(screen.getByRole("table", { name: "Net P&L by window and threshold" }));
    expect(table.getAllByRole("columnheader").map((header) => header.textContent)).toEqual(["window \\ threshold", "1", "1.5"]);
    expect(table.getByText("+4,200.00").closest("td")).toHaveAttribute("data-heatmap-tone", "positive");
    expect(table.getByText("+4,200.00").closest("td")).toHaveTextContent("+4,200.00(best)");
    expect(table.getByText("-2,100.00").closest("td")).toHaveAttribute("data-heatmap-strength", "0.50");
    expect(table.getByText("Failed")).toHaveClass("text-danger");
    expect(table.getByText("No run")).toBeInTheDocument();
    expect(container.querySelector("[data-heatmap-legend]")).toHaveTextContent("-4200");
    expect(container.querySelector("[data-heatmap-legend]")).toHaveTextContent("4200");
  });
});

describe("CategoryBars", () => {
  it("colours a row when asked and keeps the default otherwise", () => {
    const { container } = render(<CategoryBars label="Signals" rows={[
      { id: "a", label: "Entered", value: 3, valueLabel: "3", color: "green" },
      { id: "b", label: "Blocked", value: 1, valueLabel: "1" }
    ]} />);
    const fills = [...container.querySelectorAll("rect")].map((rect) => rect.getAttribute("fill"));
    expect(fills).toContain("green");
    expect(fills).toContain("var(--chart-primary, #29323A)");
  });
});
