import { fireEvent, render, screen, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiPostJson } from "@/lib/api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { parseUnitMovementsCsv } from "@/lib/api/fund-capital.api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { InvestorUnitStatementPanel } from "./accounting-screen.investor-unit-statement";

vi.mock("@/lib/api", () => ({ apiPostJson: vi.fn() }));

const csv = [
  "movementId,investorId,dealingDate,kind,navPerUnit,cashAmount,units",
  "m1,investor-a,2026-01-02,Subscription,10,1000000,100000",
  "m2,investor-b,2026-07-01,Subscription,10,200000,20000",
  "m3,investor-a,2026-10-01,Redemption,11,110000,10000"
].join("\n");

function statement(status: "Complete" | "Blocked") {
  const complete = status === "Complete";
  return {
    fundId: "synthetic-fund", shareClassId: "class-a", currency: "USD", periodStart: "2026-06-30", periodEnd: "2026-12-31",
    method: "unit-register-capital-rollforward-v1", status,
    openingUnitsOutstanding: 100000, closingUnitsOutstanding: 110000,
    classOpeningValue: complete ? 1000000 : null, classClosingValue: complete ? 1199000 : null,
    totalSubscriptions: 200000, totalRedemptions: 110000, totalDistributions: 11000,
    totalInvestmentResult: complete ? 120000 : null, openingValuationResidual: complete ? 0 : null, closingValuationResidual: complete ? 0 : null,
    lines: [{
      investorId: "investor-a", openingUnits: 100000, unitsIssued: 0, unitsCancelled: 10000, closingUnits: 90000,
      openingOwnership: 1, closingOwnership: 0.8181818182, openingValue: complete ? 1000000 : null, subscriptions: 0,
      redemptions: 110000, distributions: 9000, closingValue: complete ? 981000 : null,
      investmentResult: complete ? 100000 : null, modifiedDietzReturn: complete ? 0.1029 : null
    }],
    diagnostics: complete ? [] : [{ code: "fund.statement.closing-nav-unavailable", message: "No closing NAV per unit was supplied." }],
    inputDigest: "a".repeat(64)
  };
}

const allocation = {
  distributionId: "dist-1", currency: "USD", recordDate: "2026-12-15", paymentDate: "2026-12-22",
  method: "record-date-units-largest-remainder-v1", status: "Allocated", declaredAmount: 11000, eligibleUnits: 110000,
  distributionPerUnit: 0.1, allocatedTotal: 11000, navPerUnitBefore: null, navPerUnitAfter: null,
  lines: [
    { investorId: "investor-a", eligibleUnits: 90000, unitsAtPaymentDate: 90000, ownership: 0.8181818182, amount: 9000, residualUnits: 0 },
    { investorId: "investor-b", eligibleUnits: 20000, unitsAtPaymentDate: 20000, ownership: 0.1818181818, amount: 2000, residualUnits: 0 }
  ],
  diagnostics: [], inputDigest: "b".repeat(64)
};

function fill(label: string, value: string) {
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
}

describe("Investor unit statement", () => {
  beforeEach(() => vi.resetAllMocks());

  it("parses pasted movements exactly and refuses malformed rows", () => {
    expect(() => parseUnitMovementsCsv(csv.split("\n")[0])).toThrow(/one dealt movement/);
    expect(parseUnitMovementsCsv(csv)[2]).toEqual({
      movementId: "m3", investorId: "investor-a", dealingDate: "2026-10-01", kind: "Redemption", navPerUnit: 11, cashAmount: 110000, units: 10000
    });
    expect(() => parseUnitMovementsCsv("id,investor\nm1,a")).toThrow(/first row must be/);
    expect(() => parseUnitMovementsCsv(csv.replace("Redemption", "Transfer"))).toThrow(/Row 4 kind/);
    expect(() => parseUnitMovementsCsv(csv.replace("110000,10000", "-110000,10000"))).toThrow(/Row 4 cashAmount/);
    expect(() => parseUnitMovementsCsv(csv.replace("1000000,100000", "1000000.1234567890123,100000"))).toThrow(/15 significant digits/);
  });

  it("allocates a distribution to holders of record and adds the entitlements to the statement", async () => {
    vi.mocked(apiPostJson).mockResolvedValueOnce(allocation).mockResolvedValueOnce(statement("Complete"));
    render(<InvestorUnitStatementPanel />);
    fireEvent.click(screen.getByRole("button", { name: "Build investor statement" }));
    fill("Fund ID", "synthetic-fund");
    fill("Share class ID", "class-a");
    fill("Dealt unit movements (CSV)", csv);
    fill("Distribution ID", "dist-1");
    fill("Record date", "2026-12-15");
    fill("Payment date", "2026-12-22");
    fill("Declared amount", "11000");
    fireEvent.click(screen.getByRole("button", { name: "Allocate distribution" }));
    await screen.findByText("Distribution allocated to holders of record (payable, not paid)");
    expect(vi.mocked(apiPostJson).mock.calls[0][0]).toBe(UI_API_ROUTES.FundCapitalDistributionPreview);
    expect(vi.mocked(apiPostJson).mock.calls[0][1]).toMatchObject({ declaredAmount: 11000, netAssetsAtRecordDate: null, previouslyDeclaredDistributionIds: [] });

    fill("Period start (opening close)", "2026-06-30");
    fill("Period end (closing close)", "2026-12-31");
    fill("Opening NAV per unit (blank if unavailable)", "10");
    fill("Closing NAV per unit (blank if unavailable)", "10.9");
    fireEvent.click(screen.getByRole("button", { name: "Preview investor statement" }));
    await screen.findByText("Investor statement complete");

    const [route, body] = vi.mocked(apiPostJson).mock.calls[1];
    expect(route).toBe(UI_API_ROUTES.FundCapitalInvestorStatementPreview);
    expect(body).toMatchObject({
      openingNavPerUnit: 10, closingNavPerUnit: 10.9,
      distributions: [
        { distributionId: "dist-1", investorId: "investor-a", recordDate: "2026-12-15", amount: 9000 },
        { distributionId: "dist-1", investorId: "investor-b", recordDate: "2026-12-15", amount: 2000 }
      ]
    });
    const row = within(screen.getByRole("table", { name: "Investor capital rollforward" })).getByText("investor-a").closest("tr")!;
    expect(within(row).getByText("100,000")).toBeInTheDocument();
    expect(within(row).getByText("10.2900%")).toBeInTheDocument();

    vi.mocked(apiPostJson).mockResolvedValueOnce(statement("Complete"));
    fill("Currency", "EUR");
    expect(screen.queryByText("Distribution allocated to holders of record (payable, not paid)")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Preview investor statement" }));
    await screen.findByText("Investor statement complete");
    expect(vi.mocked(apiPostJson).mock.calls[2][1]).toMatchObject({ currency: "EUR", distributions: [] });
  });

  it("shows a blocked statement as unavailable rather than zero", async () => {
    vi.mocked(apiPostJson).mockResolvedValueOnce(statement("Blocked"));
    render(<InvestorUnitStatementPanel />);
    fireEvent.click(screen.getByRole("button", { name: "Build investor statement" }));
    fill("Fund ID", "synthetic-fund");
    fill("Share class ID", "class-a");
    fill("Dealt unit movements (CSV)", csv);
    fill("Period start (opening close)", "2026-06-30");
    fill("Period end (closing close)", "2026-12-31");
    fill("Opening NAV per unit (blank if unavailable)", "10");
    fireEvent.click(screen.getByRole("button", { name: "Preview investor statement" }));

    await screen.findByText("Investor statement blocked: values unavailable");
    expect(vi.mocked(apiPostJson).mock.calls[0][1]).toMatchObject({ closingNavPerUnit: null });
    expect(screen.getByText("No closing NAV per unit was supplied.")).toBeInTheDocument();
    const row = within(screen.getByRole("table", { name: "Investor capital rollforward" })).getByText("investor-a").closest("tr")!;
    expect(within(row).getAllByText(VALUE_STATE_LABELS.unavailable).length).toBeGreaterThanOrEqual(3);
  });

  it("reports a malformed register before calling the host", async () => {
    render(<InvestorUnitStatementPanel />);
    fireEvent.click(screen.getByRole("button", { name: "Build investor statement" }));
    fill("Fund ID", "synthetic-fund");
    fill("Share class ID", "class-a");
    fill("Dealt unit movements (CSV)", "movementId,investorId\nm1,a");
    fill("Period start (opening close)", "2026-06-30");
    fill("Period end (closing close)", "2026-12-31");
    fireEvent.click(screen.getByRole("button", { name: "Preview investor statement" }));

    expect(await screen.findByRole("alert")).toHaveTextContent(/first row must be/);
    expect(apiPostJson).not.toHaveBeenCalled();
  });
});
