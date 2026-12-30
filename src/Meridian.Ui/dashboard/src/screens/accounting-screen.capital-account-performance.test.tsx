import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { buildCapitalAccountPerformance } from "@/screens/accounting-screen.capital-accounts.view-model";
import { CapitalAccountPerformanceSummary } from "@/screens/accounting-screen.capital-account-workbench-panel";
import type { PrivateCapitalPerformance } from "@/types";

const certified: PrivateCapitalPerformance = {
  scope: "Investor",
  capitalAccountId: "CA-1",
  investorId: "LP-1",
  currency: "USD",
  inceptionDate: "2025-01-01",
  asOf: "2027-01-01",
  paidIn: 1_000_000,
  distributed: 300_000,
  residualValue: 900_000,
  residualValueSource: "certified-partners-capital:run-1",
  dpi: 0.3,
  rvpi: 0.9,
  tvpi: 1.2,
  netReturn: {
    convention: "MoneyWeighted", status: "Reported", currency: "USD", periodStart: "2025-01-01", periodEnd: "2027-01-01",
    value: 0.2331405907, annualizedValue: 0.1104686356, subPeriodCount: 1, candidateRates: [0.1104686356],
    source: "private-capital-subledger+certified-partners-capital", reasons: []
  },
  status: "Reported",
  reasons: [],
  flows: [],
  excludedEntries: []
};

describe("capital-account performance", () => {
  it.each(["MultipleRoots", "Unresolved", "NoRoot"])("withholds stale %s rates from display and export", xirrStatus => {
    const view = buildCapitalAccountPerformance({
      ...certified, netReturn: { ...certified.netReturn!, xirrStatus }
    })!;
    expect(view.netIrrLabel).toBe("Review required");
    expect(view.exportValue).not.toContain("+11.05%");
  });

  it("shows server-computed multiples and net IRR without recomputing them", () => {
    const view = buildCapitalAccountPerformance(certified)!;

    expect(view.statusLabel).toBe("Reported");
    expect(view.dpiLabel).toBe("0.30x");
    expect(view.rvpiLabel).toBe("0.90x");
    expect(view.tvpiLabel).toBe("1.20x");
    expect(view.netIrrLabel).toBe("+11.05% a year");
    expect(view.periodLabel).toBe("2025-01-01 to 2027-01-01");
    expect(view.exportValue).toContain("TVPI 1.20x");
  });

  it("reads a missing certified residual as not certified rather than zero", () => {
    const view = buildCapitalAccountPerformance({
      ...certified, residualValue: null, residualValueSource: null, rvpi: null, tvpi: null, netReturn: null,
      reasons: ["No released certified closing capital: residual value, RVPI, TVPI, and the net return are missing, not zero."]
    })!;

    expect(view.dpiLabel).toBe("0.30x");
    expect(view.residualLabel).toBe("Not certified");
    expect(view.tvpiLabel).toBe("Not certified");
    expect(view.netIrrLabel).toBe("Not certified");
    expect(view.exportValue).not.toMatch(/TVPI 0/);

    render(<CapitalAccountPerformanceSummary performance={view} />);
    expect(screen.getAllByText("Not certified").length).toBeGreaterThanOrEqual(3);
    expect(screen.getByText("Why (1)")).toBeInTheDocument();
  });

  it("labels pro-forma and review-required figures and returns null when the server sent none", () => {
    expect(buildCapitalAccountPerformance({ ...certified, status: "ProForma" })!.statusTone).toBe("warning");
    expect(buildCapitalAccountPerformance({ ...certified, status: "ReviewRequired" })!.statusLabel).toBe("Review required");
    expect(buildCapitalAccountPerformance(null)).toBeNull();
  });
});
