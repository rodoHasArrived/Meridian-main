import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

import * as api from "@/lib/api/loan-servicing.api";
import { ApiError } from "@/lib/api-errors";
import { LoanFacilitySetup, percentToFraction } from "@/screens/loan-facility-setup";
import type { LoanContractDetail } from "@/types/loan-servicing.types";

vi.mock("@/lib/api/loan-servicing.api");
const servicing = vi.mocked(api);
const loan = { loanId: "l1", facilityName: "Senior Facility" } as LoanContractDetail;
/** Reads back whatever was submitted, as the host would after a lost response. */
const readBack = (changes: Partial<LoanContractDetail["currentTerms"]> = {}) => servicing.getLoan.mockImplementation(async () => {
  const request = servicing.createLoan.mock.calls[0]![0];
  return { ...request, status: 0, activationDate: null, currentTermsVersion: 1, currentTerms: { ...request.terms, ...changes } } as LoanContractDetail;
});

async function fill(user: ReturnType<typeof userEvent.setup>) {
  await user.type(screen.getByLabelText("Facility name"), "Senior Facility");
  await user.type(screen.getByLabelText("Borrower"), "Synthetic Borrower");
  await user.type(screen.getByLabelText("Commitment"), "1000000");
  fireEvent.change(screen.getByLabelText("Origination date"), { target: { value: "2026-03-22" } });
  fireEvent.change(screen.getByLabelText("Maturity date"), { target: { value: "2029-03-22" } });
}

beforeEach(() => {
  vi.resetAllMocks();
  servicing.getLoan.mockRejectedValue(new Error("not found"));
});

describe("LoanFacilitySetup", () => {
  it("sends rates as fractions and creates a draft", async () => {
    const user = userEvent.setup();
    const onCreated = vi.fn();
    servicing.createLoan.mockResolvedValue(loan);
    render(<LoanFacilitySetup onCreated={onCreated} />);
    await fill(user);
    await user.type(screen.getByLabelText("Fixed annual rate (%)"), "8.25");
    await user.click(screen.getByRole("button", { name: "Create draft facility" }));
    await waitFor(() => expect(onCreated).toHaveBeenCalledWith(loan));
    expect(servicing.createLoan.mock.calls[0]![0]).toMatchObject({
      facilityName: "Senior Facility", effectiveDate: "2026-03-22",
      terms: { commitmentAmount: 1_000_000, rateTypeKind: 0, fixedAnnualRate: 0.0825, interestIndexName: null, commitmentFeeRate: null, securityMasterReference: null }
    });
  });

  it("keeps the entered terms and the facility id when the server refuses them", async () => {
    const user = userEvent.setup();
    servicing.createLoan.mockRejectedValue(new ApiError({ path: "/api/loans", status: 400, detail: "Maturity date cannot be earlier than origination date." }));
    render(<LoanFacilitySetup onCreated={vi.fn()} />);
    await fill(user);
    await user.type(screen.getByLabelText("Fixed annual rate (%)"), "8");
    await user.click(screen.getByRole("button", { name: "Create draft facility" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Maturity date cannot be earlier than origination date.");
    expect(screen.getByLabelText("Facility name")).toHaveValue("Senior Facility");
  });

  it("opens the facility that was created when only the response was lost", async () => {
    const user = userEvent.setup();
    const onCreated = vi.fn();
    servicing.createLoan.mockRejectedValue(new TypeError("Failed to fetch"));
    readBack();
    render(<LoanFacilitySetup onCreated={onCreated} />);
    await fill(user);
    await user.type(screen.getByLabelText("Fixed annual rate (%)"), "8");
    await user.click(screen.getByRole("button", { name: "Create draft facility" }));
    await waitFor(() => expect(onCreated).toHaveBeenCalledWith(expect.objectContaining({ facilityName: "Senior Facility" })));
  });

  it("does not report edited values as saved when an earlier attempt created the facility", async () => {
    const user = userEvent.setup();
    const onCreated = vi.fn();
    servicing.createLoan.mockRejectedValue(new ApiError({ path: "/api/loans", status: 400, detail: "Loan already exists." }));
    readBack({ commitmentAmount: 500_000 });
    render(<LoanFacilitySetup onCreated={onCreated} />);
    await fill(user);
    await user.type(screen.getByLabelText("Fixed annual rate (%)"), "8");
    await user.click(screen.getByRole("button", { name: "Create draft facility" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The values now in this form were not saved.");
    expect(onCreated).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: "Open the facility already created" }));
    expect(onCreated).toHaveBeenCalledOnce();
  });

  it("converts percentages without inventing a zero rate", () => {
    expect(percentToFraction("7.1")).toBe(0.071);
    expect(percentToFraction(" ")).toBeNull();
    expect(percentToFraction("0")).toBe(0);
  });
});
