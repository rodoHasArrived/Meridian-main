import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { StatStrip } from "./stat-strip";
import { KpiProvider } from "@/lib/kpi-context";
import { resolveDevFixture } from "@/lib/dev-fixtures";
import type { PortfolioWorkspaceResponse, SystemOverviewResponse } from "@/types";

const fixture = resolveDevFixture<PortfolioWorkspaceResponse>("/api/workstation/portfolio")!;
const portfolio: PortfolioWorkspaceResponse = {
  ...fixture,
  positions: [
    { ...fixture.positions[0], symbol: "AAPL", exposure: "$7,159", unrealizedPnl: "+$159" },
    { ...fixture.positions[0], symbol: "MSFT", exposure: "$18,428", unrealizedPnl: "-$28" }
  ],
  metrics: [{
    id: "portfolio-total-exposure", label: "Total exposure", value: "$25.59K", delta: "", tone: "default",
    financialValue: {
      exactValue: "25587.45", currency: "USD", basis: "GrossExposure", availability: "Complete",
      observedAtUtc: "2026-06-30T12:15:00Z", coveredCount: 2, totalCount: 2
    }
  }]
};

describe("registry headline strips", () => {
  it("uses the owning holdings projection on every route, even when overview disagrees", () => {
    const { rerender, container } = render(
      <KpiProvider models={{ portfolio, overview: { openPositions: 5 } as SystemOverviewResponse }}>
        <StatStrip ids={["portfolio.total-exposure", "portfolio.open-positions"]} label="Portfolio" />
        <StatStrip ids={["portfolio.open-positions"]} label="Settings" />
      </KpiProvider>
    );
    expect(screen.getByLabelText("Portfolio")).toHaveTextContent("$25,587.45");
    for (const node of container.querySelectorAll('[data-kpi-id="portfolio.open-positions"]')) {
      expect(node.querySelector("[data-kpi-rendered-value]")).toHaveTextContent("2");
    }
    const original = container.querySelector('[data-kpi-id="portfolio.open-positions"]')!;
    const scope = original.getAttribute("data-kpi-scope");
    rerender(
      <KpiProvider models={{ portfolio }}>
        <KpiProvider models={{ overview: { openPositions: 99 } as SystemOverviewResponse }}>
          <StatStrip ids={["portfolio.open-positions"]} label="Today" />
        </KpiProvider>
      </KpiProvider>
    );
    const current = container.querySelector('[data-kpi-id="portfolio.open-positions"]')!;
    expect(current.getAttribute("data-kpi-scope")).toBe(scope);
    expect(current.querySelector("[data-kpi-rendered-value]")).toHaveTextContent("2");
  });

  it("keeps legacy holdings accessible without reconstructing a monetary amount", () => {
    render(
      <KpiProvider models={{ portfolio: { ...portfolio, metrics: [] } }}>
        <StatStrip ids={["portfolio.total-exposure", "portfolio.open-positions"]} label="Portfolio" />
      </KpiProvider>
    );
    const strip = screen.getByLabelText("Portfolio");
    expect(strip.querySelector('[data-kpi-id="portfolio.total-exposure"]')).toHaveAttribute("data-kpi-display", "Unavailable");
    expect(strip.querySelector('[data-kpi-id="portfolio.open-positions"]')).toHaveAttribute("data-kpi-display", "2");
  });

  it("does not replace missing holdings with a system-summary count", () => {
    render(
      <KpiProvider models={{ portfolio: null, overview: { openPositions: 5 } as SystemOverviewResponse }}>
        <StatStrip ids={["portfolio.open-positions"]} label="Settings" />
      </KpiProvider>
    );
    expect(screen.getByLabelText("Settings")).toHaveTextContent("Unavailable");
  });
});
