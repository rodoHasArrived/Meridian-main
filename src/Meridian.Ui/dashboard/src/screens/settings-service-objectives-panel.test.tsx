import { render, screen, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getServiceObjectives } from "@/lib/api/live-limits.api";
import { formatObjectiveValue, ServiceObjectivesPanel } from "@/screens/settings-service-objectives-panel";
import type { ServiceObjective } from "@/types/service-objectives";

vi.mock("@/lib/api/live-limits.api", () => ({ getServiceObjectives: vi.fn() }));

const objective = (overrides: Partial<ServiceObjective>): ServiceObjective => ({
  id: "SLO-ING-002", name: "Event Drop Rate", description: "Events dropped.", state: "healthy", value: 0, targetValue: 0.1, criticalThreshold: 1,
  unit: "percent", reason: null, violatedSince: null, alertRaised: false, alertAfterSeconds: 300, runbookSection: "docs/operators/operator-runbook.md#high-drop-rate",
  immediateActions: ["Check the pipeline backlog."], ...overrides
});

describe("ServiceObjectivesPanel", () => {
  beforeEach(() => { vi.mocked(getServiceObjectives).mockReset(); });

  it("puts broken objectives first with the first steps, and never calls an unmeasured one healthy", async () => {
    vi.mocked(getServiceObjectives).mockResolvedValue({ evaluatedAt: "2026-12-22T15:00:00Z", objectives: [
      objective({ id: "up", name: "Service Uptime", state: "not-measured", value: null, unit: "ratio", targetValue: 0.999, reason: "A stopped service cannot report its own downtime." }),
      objective({ state: "violation", value: 2.5, violatedSince: "2026-12-22T14:50:00Z", alertRaised: true })
    ] });
    const { container } = render(<ServiceObjectivesPanel />);
    const rows = within(await screen.findByRole("table", { name: "Service objectives" })).getAllByRole("row").slice(1);
    expect(rows[0]).toHaveTextContent("Past limit");
    expect(rows[0]).toHaveTextContent("Check the pipeline backlog.");
    expect(rows[1]).toHaveTextContent("Not measured");
    expect(rows[1]).toHaveTextContent("cannot report its own downtime");
    expect(rows[1]).not.toHaveTextContent("On target");
    expect(screen.getByRole("status")).toHaveTextContent("not the same as healthy");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("reports a failed read without a table", async () => {
    vi.mocked(getServiceObjectives).mockRejectedValue(new Error("offline"));
    render(<ServiceObjectivesPanel />);
    expect(await screen.findByText("Service objectives could not be read.")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("shows durations in readable units", () => {
    expect(formatObjectiveValue(5000, "microseconds")).toBe("5 ms");
    expect(formatObjectiveValue(300_000, "milliseconds")).toBe("300 s");
    expect(formatObjectiveValue(0.999, "ratio")).toBe("99.9%");
  });
});
