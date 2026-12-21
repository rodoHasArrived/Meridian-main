import { fireEvent, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { RunComparisonOverlayCharts } from "./strategy-screen.comparison";
import { buildRunComparisonOverlay } from "./strategy-screen.comparison.view-model";

describe("shared-window comparison", () => {
  it("renders a nearly flat series without generating sub-precision axis ticks", () => {
    const overlay = buildRunComparisonOverlay(["A", "B"].map((label) => ({
      runId: label, label, error: null,
      points: [1, 1 + Number.EPSILON, 1].map((totalEquity, i) => ({
        date: `2025-01-0${i + 1}`, totalEquity, cash: 0, dailyReturn: 0, drawdownFromPeak: 0, drawdownFromPeakPercent: 0
      }))
    })));
    render(<RunComparisonOverlayCharts overlay={overlay} loading={false} />);
    expect(screen.getByRole("table", { name: "Worst drawdowns in the shared window" })).toHaveTextContent("Less than 0.01% decline");
    for (const image of screen.getAllByRole("img")) {
      expect(image.querySelectorAll("text").length).toBeLessThan(25);
    }
  });

  it("links both charts and the observation table with keyboard navigation and exposes dates between samples", async () => {
    const user = userEvent.setup();
    const days = Array.from({ length: 239 }, (_, i) => new Date(Date.UTC(2025, 0, 1 + i)).toISOString().slice(0, 10));
    const overlay = buildRunComparisonOverlay(["A", "B"].map((id) => ({
      runId: id, label: id, error: null,
      points: days.map((date, i) => ({
        date, totalEquity: id === "A" && (i === 1 || i === 5) ? 200 : 100,
        cash: 0, dailyReturn: 0, drawdownFromPeak: 0, drawdownFromPeakPercent: 0
      })).filter((_, i) => id === "A" || i !== 1)
    })));
    render(<RunComparisonOverlayCharts overlay={overlay} loading={false} />);
    await user.click(screen.getByRole("button", { name: "Inspect A peak on 2025-01-02" }));
    expect(screen.getByRole("table", { name: "Run evidence on 2025-01-02" })).toHaveTextContent("Carried from 2025-01-01");
    const equity = screen.getByRole("slider", { name: /Move crosshair: Equity/ });
    const loss = screen.getByRole("slider", { name: /Move crosshair: Drawdown/ });
    equity.focus();
    await user.keyboard("{ArrowRight}");
    expect(loss).toHaveAttribute("aria-valuetext", "2025-01-03");
    await user.keyboard("{Enter}");
    expect(screen.getByRole("table", { name: "Run evidence on 2025-01-03" })).toHaveTextContent("-50.00%");
    await user.click(screen.getByRole("button", { name: "Inspect A recovery on 2025-01-06" }));
    const all = screen.getByRole("slider", { name: "Inspect all comparison dates" });
    expect(all).toHaveAttribute("aria-valuetext", "2025-01-06");
    all.focus();
    // JSDOM does not implement native range keyboard stepping.
    fireEvent.change(all, { target: { value: "3" } });
    expect(all).toHaveAttribute("aria-valuetext", "2025-01-04");
    expect(screen.getByRole("table", { name: "Run evidence on 2025-01-04" })).toHaveTextContent("-50.00%");
    expect(screen.getByText(/between plotted dates/)).toBeVisible();
  });
});

it("switches baseline and keeps carry provenance and signed units in the plotted alternative", async () => {
  const user = userEvent.setup();
  const overlay = buildRunComparisonOverlay(["Alpha", "Beta"].map(label => ({
    runId: label, label, error: null,
    points: (label === "Alpha" ? [100, 200, 75] : [100, 100, 100]).map((totalEquity, i) => ({
      date: `2025-03-0${i + 1}`, totalEquity, cash: 0, dailyReturn: 0, drawdownFromPeak: 0, drawdownFromPeakPercent: 0
    })).filter((_, i) => label === "Alpha" || i !== 1)
  })));
  render(<RunComparisonOverlayCharts overlay={overlay} loading={false} />);
  await user.click(screen.getByRole("button", { name: "Difference from baseline" }));
  expect(screen.getByRole("table", { name: /Index points relative to Alpha/ })).toHaveTextContent("-100 · run carried from 2025-03-01");
  await user.selectOptions(screen.getByRole("combobox", { name: "Baseline" }), "Beta");
  expect(screen.getByRole("table", { name: /Index points relative to Beta/ })).toHaveTextContent("100 · baseline carried from 2025-03-01");
  expect(screen.getByRole("table", { name: /Drawdown percentage points relative to Beta/ })).toHaveTextContent("-62.5");
  // The larger separation on March 2 uses carried equity and must not win.
  await user.click(screen.getByRole("button", { name: "Inspect Alpha widest index gap on 2025-03-03" }));
  expect(screen.getByRole("table", { name: /Run evidence on 2025-03-03/ })).toHaveTextContent("-25.00");
});
