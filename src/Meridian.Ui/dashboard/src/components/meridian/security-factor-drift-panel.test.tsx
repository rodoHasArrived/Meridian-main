import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getSecurityFactorDrift } from "@/lib/api/security-factor-drift.api";
import { SecurityFactorDriftPanel } from "./security-factor-drift-panel";

vi.mock("@/lib/api/security-factor-drift.api", () => ({ getSecurityFactorDrift: vi.fn() }));
beforeEach(() => vi.resetAllMocks());
const renderPanel = () => render(<MemoryRouter><SecurityFactorDriftPanel /></MemoryRouter>);

describe("SecurityFactorDriftPanel", () => {
  it("loads only when opened, then lists each drifting date with a passport link", async () => {
    vi.mocked(getSecurityFactorDrift).mockResolvedValue({
      generatedAt: "2026-12-01T00:00:00Z", assetClass: "StructuredCredit", securitiesScanned: 4, securitiesWithDrift: 1, datesWithDrift: 1, truncated: false,
      rows: [{ securityId: "sec-1", displayName: "Pool 2026-A", dates: [{ asOfDate: "2026-02-25", scheduleFactor: 0.9, paydownFactor: 0.89, maxDifference: 0.01 }] }]
    });
    renderPanel();
    expect(getSecurityFactorDrift).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole("button", { name: "Open factor drift report" }));
    const table = await screen.findByRole("table", { name: "Factor drift by date" });
    expect(screen.getByText(/1 of 4 structured credit records drift on 1 factor dates/)).toBeInTheDocument();
    expect(within(table).getByRole("link", { name: "Pool 2026-A" })).toHaveAttribute("href", "/portfolio/asset-detail?securityId=sec-1&tab=passport");
    expect(within(table).getByText("0.8900")).toBeInTheDocument();
    expect(within(table).getByText("0.0100")).toBeInTheDocument();
  });

  it("says when the scan was truncated", async () => {
    vi.mocked(getSecurityFactorDrift).mockResolvedValue({
      generatedAt: "2026-12-01T00:00:00Z", assetClass: "StructuredCredit", securitiesScanned: 500, securitiesWithDrift: 0, datesWithDrift: 0, truncated: true, rows: []
    });
    renderPanel();
    await userEvent.click(screen.getByRole("button", { name: "Open factor drift report" }));
    expect(await screen.findByText(/stopped at its limit/)).toBeInTheDocument();
  });

  it("reports a load failure without implying no drift", async () => {
    vi.mocked(getSecurityFactorDrift).mockRejectedValue(new Error("boom"));
    renderPanel();
    await userEvent.click(screen.getByRole("button", { name: "Open factor drift report" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("no drift-free result is implied");
  });
});
