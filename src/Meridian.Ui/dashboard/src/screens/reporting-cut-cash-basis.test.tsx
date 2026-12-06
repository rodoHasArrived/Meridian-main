import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import {
  buildReportingCutCashBasisRows,
  describeReportingCutTotalCoverage,
  ReportingCutCashBasis
} from "@/screens/reporting-cut-cash-basis";
import type { PortfolioReportingCut, TreasuryCashPosition } from "@/types";

function position(overrides: Partial<TreasuryCashPosition>): TreasuryCashPosition {
  return {
    currency: "USD",
    isReportingCurrency: true,
    reportedCash: 100,
    reportedPendingSettlement: null,
    accountCount: 1,
    accountsWithoutObservation: 0,
    accountsWithoutPendingSettlement: 1,
    oldestObservationDate: "2026-12-01",
    latestObservationDate: "2026-12-01",
    ...overrides
  };
}

function cut(overrides: Partial<PortfolioReportingCut>): PortfolioReportingCut {
  return {
    cutId: "fund:consolidated",
    label: "Consolidated fund",
    kind: "Fund",
    currency: "USD",
    grossExposure: 0,
    netExposure: 0,
    longMarketValue: 0,
    shortMarketValue: 0,
    totalCash: 100,
    pendingSettlement: 0,
    realizedPnl: 0,
    unrealizedPnl: 0,
    totalPnl: 0,
    shadowNav: 0,
    shadowNavVariance: 0,
    sourceCount: 2,
    tags: [],
    asOf: "2026-12-06T00:00:00Z",
    evidenceRoute: null,
    shadowNavNote: null,
    versionStamp: null,
    ...overrides
  };
}

describe("reporting cut cash basis", () => {
  it("lists a second currency separately with its own reported pending settlement", () => {
    const rows = buildReportingCutCashBasisRows(
      cut({
        cashPositions: [
          position({}),
          position({
            currency: "EUR",
            isReportingCurrency: false,
            reportedCash: 50,
            reportedPendingSettlement: 12,
            accountsWithoutPendingSettlement: 0,
            latestObservationDate: "2026-12-03"
          })
        ]
      })
    );

    expect(rows).toEqual([
      { currency: "EUR", cash: "€50.00", pendingSettlement: "€12.00", coverage: "1 of 1 account observed, latest 2026-12-03" }
    ]);
  });

  it("shows an unobserved currency as unavailable instead of a zero balance", () => {
    const rows = buildReportingCutCashBasisRows(
      cut({
        cashPositions: [
          position({}),
          position({
            currency: "GBP",
            isReportingCurrency: false,
            reportedCash: null,
            reportedPendingSettlement: null,
            accountsWithoutObservation: 1,
            accountsWithoutPendingSettlement: 0,
            oldestObservationDate: null,
            latestObservationDate: null
          })
        ]
      })
    );

    expect(rows).toHaveLength(1);
    expect(rows[0].cash).not.toContain("0.00");
    expect(rows[0].cash).toBe(rows[0].pendingSettlement);
    expect(rows[0].coverage).toBe("0 of 1 account observed");
  });

  it("states coverage of the total without listing its observed cash as excluded", () => {
    const partial = cut({ cashPositions: [position({ accountCount: 2, accountsWithoutObservation: 1 })] });

    expect(buildReportingCutCashBasisRows(partial)).toEqual([]);
    expect(describeReportingCutTotalCoverage(partial)).toBe(
      "The USD total covers 1 of 2 accounts observed, latest 2026-12-01."
    );

    render(<ReportingCutCashBasis cut={partial} />);
    const group = screen.getByRole("group", { name: "Consolidated fund cash basis" });
    expect(group).toHaveTextContent("The USD total covers 1 of 2 accounts observed");
    expect(group).not.toHaveTextContent("Cash not in the USD total");
    expect(group).not.toHaveTextContent("$100.00");
  });

  it("renders nothing for a cut whose cash is complete in its own currency", () => {
    const { container } = render(<ReportingCutCashBasis cut={cut({ cashPositions: [position({})], cashBasisNote: null })} />);

    expect(container).toBeEmptyDOMElement();
  });

  it("renders nothing for a cut from an older payload without cash positions", () => {
    const { container } = render(<ReportingCutCashBasis cut={cut({})} />);

    expect(container).toBeEmptyDOMElement();
  });

  it("renders the excluded currency and the server note beside the cut", () => {
    render(
      <ReportingCutCashBasis
        cut={cut({
          cashPositions: [position({}), position({ currency: "EUR", isReportingCurrency: false, reportedCash: 50 })],
          cashBasisNote: "Cash reported in other currencies (50.00 EUR) is shown separately and is not converted into USD."
        })}
      />
    );

    const group = screen.getByRole("group", { name: "Consolidated fund cash basis" });
    expect(group).toHaveTextContent("Cash not in the USD total");
    expect(group).toHaveTextContent("EUR €50.00");
    expect(group).toHaveTextContent("is not converted into USD");
  });
});
