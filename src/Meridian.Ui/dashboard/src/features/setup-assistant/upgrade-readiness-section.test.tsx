import { screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { renderWithRouter } from "@/test/render";
import type { SetupUpgradeReadinessDto } from "@/types";
import { UpgradeReadinessSection } from "./upgrade-readiness-section";
import { buildUpgradeReadinessViewModel } from "./upgrade-readiness.view-model";

function readiness(overrides: Partial<SetupUpgradeReadinessDto> = {}): SetupUpgradeReadinessDto {
  return {
    evaluatedAtUtc: "2026-12-07T12:00:00Z",
    applicationVersion: "1.4.0",
    status: "NeedsAttention",
    summary: "No blockers, but 1 item needs attention before upgrading.",
    checks: [
      {
        id: "database-backup",
        category: "recovery",
        label: "Database backup",
        status: "Unverified",
        detail: "Meridian does not take or record PostgreSQL backups.",
        items: ["Ledger"],
        remediation: null
      },
      {
        id: "schema-ledger",
        category: "database",
        label: "Ledger database schema",
        status: "Attention",
        detail: "1 bundled Ledger migration is not applied.",
        items: ["042_add_close_lock.sql"],
        remediation: {
          summary: "Back up the Ledger database, then restart the host.",
          actionLabel: null,
          route: null,
          configurationKeys: ["MERIDIAN_LEDGER_CONNECTION_STRING"],
          requiresHostRestart: true,
          documentationPath: "docs/reference/environment-variables.md"
        }
      },
      {
        id: "schema-fund-accounts",
        category: "database",
        label: "Fund accounts database schema",
        status: "NotApplicable",
        detail: "No Fund accounts database is configured.",
        items: [],
        remediation: null
      }
    ],
    notices: ["This assessment only reads."],
    ...overrides
  };
}

describe("UpgradeReadinessSection", () => {
  it("assesses only when asked, then lists pending migrations most severe first", async () => {
    const assess = vi.fn().mockResolvedValue(readiness());
    renderWithRouter(<UpgradeReadinessSection assess={assess} />);

    expect(assess).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole("button", { name: "Assess upgrade readiness" }));

    expect(assess).toHaveBeenCalledTimes(1);
    const list = await screen.findByRole("list", { name: "Upgrade readiness checks" });
    const rows = within(list).getAllByRole("heading", { level: 4 }).map((heading) => heading.textContent);
    expect(rows).toEqual(["Ledger database schema", "Database backup", "Fund accounts database schema"]);
    expect(screen.getByText("042_add_close_lock.sql")).toBeInTheDocument();
    expect(screen.getByText("Attention before upgrading")).toBeInTheDocument();
    expect(screen.getByText("Not established")).toBeInTheDocument();
  });

  it("never labels an assessment without blockers as ready, because backups are not established", () => {
    const vm = buildUpgradeReadinessViewModel(readiness({ status: "TechnicallyPossibleRecoveryUnverified" }));
    expect(vm.overall.label).toBe("No blockers · recovery unconfirmed");
    expect(vm.overall.severity).not.toBe("ready");
  });

  it("clears an earlier result when a later assessment fails", async () => {
    const assess = vi.fn()
      .mockResolvedValueOnce(readiness({ status: "Blocked", summary: "Do not upgrade yet." }))
      .mockRejectedValueOnce(new Error("Request failed with 503"));
    renderWithRouter(<UpgradeReadinessSection assess={assess} />);

    await userEvent.click(screen.getByRole("button", { name: "Assess upgrade readiness" }));
    expect(await screen.findByText("Do not upgrade yet.")).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Assess again" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Upgrade readiness is unknown");
    expect(screen.queryByText("Do not upgrade yet.")).not.toBeInTheDocument();
  });
});
