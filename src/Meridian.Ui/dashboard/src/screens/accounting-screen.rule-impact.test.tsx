import { fireEvent, render, screen, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { RuleChangeImpactPanel } from "./accounting-screen.rule-impact";
import type { AccountingConfigurationImpact, AccountingScenarioImpact } from "@/types/posting-rule-evidence";

vi.mock("@/lib/api", async (original) => ({ ...await original<typeof import("@/lib/api")>(), apiGetJson: vi.fn(), apiPostJson: vi.fn() }));

const scope = { fundProfileId: "fund-alpha", ledgerBookId: "book-1" };
const scenario = (overrides: Partial<AccountingScenarioImpact>): AccountingScenarioImpact => ({
  scenarioId: "loan", displayName: "Loan payment 1,200", impact: "Unchanged",
  baselineSelectedRuleId: "loan", baselineSelectedRuleVersion: "v1", baselineBlockingIssueCodes: [],
  candidateSelectedRuleId: "loan", candidateSelectedRuleVersion: "v1", candidateBlockingIssueCodes: [],
  lineDifferences: [], affectedAccountMappings: [], ...overrides
});
const impact: AccountingConfigurationImpact = {
  baseline: { configurationVersion: "v-b", activatedAtUtc: "2026-11-01T09:00:00Z" }, candidateMatchesBaseline: false, ruleChanges: [], issues: [],
  scenarios: [
    scenario({
      impact: "JournalChanged", candidateSelectedRuleVersion: "v2",
      lineDifferences: [{ accountPath: "income/loan-interest", side: "Credit", currency: "USD", baselineAmount: null, candidateAmount: 200 }]
    }),
    scenario({ scenarioId: "coupon", displayName: "Coupon 500" })
  ]
};

describe("RuleChangeImpactPanel", () => {
  beforeEach(() => {
    vi.mocked(apiGetJson).mockReset().mockResolvedValue([
      { configurationVersion: "v-a", activatedAtUtc: "2026-10-01T09:00:00Z" },
      { configurationVersion: "v-b", activatedAtUtc: "2026-11-01T09:00:00Z" }
    ]);
    vi.mocked(apiPostJson).mockReset().mockResolvedValue(impact);
  });

  it("compares only on request and keeps an absent line distinct from zero", async () => {
    render(<RuleChangeImpactPanel scope={scope} configurationUpdatedAt="t1" />);
    expect(apiPostJson).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole("button", { name: "Compare journals" }));

    expect(await screen.findByText(/1 of 2 test cases would change/)).toBeInTheDocument();
    const table = screen.getByLabelText("Test case results under both configurations");
    expect(within(table).getByText("Rule: loan v1 → loan v2")).toBeInTheDocument();
    expect(within(table).getByText(/Credit income\/loan-interest: no line → .*200\.00/)).toBeInTheDocument();
    expect(within(table).getByText("No change")).toBeInTheDocument();
    expect(apiPostJson).toHaveBeenCalledWith("/api/ledger/accounting-configuration/impact",
      expect.objectContaining({ fundProfileId: "fund-alpha", ledgerBookId: "book-1", baselineConfigurationVersion: null }),
      expect.objectContaining({ allowDevelopmentFallback: false }));
    expect(vi.mocked(apiPostJson).mock.lastCall?.[1]).not.toHaveProperty("actor");
  });

  it("compares with an earlier activation when chosen", async () => {
    render(<RuleChangeImpactPanel scope={scope} configurationUpdatedAt="t1" />);
    fireEvent.click(screen.getByRole("button", { name: "Compare journals" }));

    fireEvent.change(await screen.findByLabelText("Compare with"), { target: { value: "v-a" } });

    await screen.findByText(/1 of 2 test cases would change/);
    expect(vi.mocked(apiPostJson).mock.lastCall?.[1]).toMatchObject({ baselineConfigurationVersion: "v-a" });
  });

  it("drops the result once the configuration is saved again", async () => {
    const { rerender } = render(<RuleChangeImpactPanel scope={scope} configurationUpdatedAt="t1" />);
    fireEvent.click(screen.getByRole("button", { name: "Compare journals" }));
    await screen.findByText(/1 of 2 test cases would change/);

    rerender(<RuleChangeImpactPanel scope={{ ...scope }} configurationUpdatedAt="t2" />);

    expect(screen.queryByText(/test cases would change/)).not.toBeInTheDocument();
  });

  it("reports a failure instead of an empty result", async () => {
    vi.mocked(apiPostJson).mockRejectedValue(new Error("down"));
    render(<RuleChangeImpactPanel scope={scope} configurationUpdatedAt="t1" />);

    fireEvent.click(screen.getByRole("button", { name: "Compare journals" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Comparison failed");
  });
});
