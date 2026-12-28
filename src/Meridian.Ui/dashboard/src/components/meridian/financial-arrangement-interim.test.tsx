import { act, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import type { FinancialArrangementDefinition } from "@/types/financial-arrangement.types";
import { ArrangementInterim } from "./financial-arrangement-interim";

const apiPostJson = vi.hoisted(() => vi.fn());
vi.mock("@/lib/api", () => ({ apiPostJson }));
afterEach(() => vi.resetAllMocks());

const note: FinancialArrangementDefinition = {
  templateId: "fixed-rate-bullet", name: "Note", currency: "USD", startDate: "2026-01-01", maturityDate: "2028-01-01",
  principal: "100000", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate: "6"
};
const halfYear = {
  isCalculated: true, diagnostics: [], perspective: "Lender", date: "2026-07-01", currency: "USD",
  accruedCashInterest: "3000", cashInterestDue: "0", principalDue: "0", feesDue: "0", methodology: "30/360"
};

describe("Interim contractual cash interest", () => {
  it("measures on the entered date and keeps accrued interest separate from cash due", async () => {
    apiPostJson.mockResolvedValue(halfYear);
    const { container } = render(<ArrangementInterim definition={note} />);
    const calculate = screen.getByRole("button", { name: "Calculate accrued interest" });
    expect(calculate).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Accrual date"), { target: { value: "2026-07-01" } });
    fireEvent.click(calculate);
    expect(await screen.findByText(/Accrued interest 3,000/)).toBeVisible();
    expect(screen.getByText(/Interest 0 · Principal 0 · Fees 0/)).toBeVisible();
    expect(apiPostJson).toHaveBeenCalledWith("/api/financial-arrangements/interim",
      { request: { definition: note, asOfDate: "2026-07-01" }, date: "2026-07-01" },
      expect.objectContaining({ allowDevelopmentFallback: false }));
    expect((await axe(container)).violations).toEqual([]);
    fireEvent.change(screen.getByLabelText("Accrual date"), { target: { value: "2029-01-01" } });
    expect(calculate).toBeDisabled();
    expect(screen.queryByText(/Accrued interest 3,000/)).toBeNull();
  });

  it("discards a pending result after the terms change", async () => {
    let resolve!: (result: typeof halfYear) => void;
    apiPostJson.mockReturnValue(new Promise<typeof halfYear>((done) => { resolve = done; }));
    const { rerender } = render(<ArrangementInterim definition={note} />);
    fireEvent.change(screen.getByLabelText("Accrual date"), { target: { value: "2026-07-01" } });
    fireEvent.click(screen.getByRole("button", { name: "Calculate accrued interest" }));
    rerender(<ArrangementInterim definition={{ ...note, fixedRate: "4" }} />);
    await act(async () => resolve(halfYear));
    expect(screen.queryByText(/Accrued interest 3,000/)).toBeNull();
    expect(screen.getByLabelText("Accrual date")).toHaveValue("");
  });
});
