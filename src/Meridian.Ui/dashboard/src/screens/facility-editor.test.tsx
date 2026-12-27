import { fireEvent, render, screen } from "@testing-library/react";
import { expect, it, vi } from "vitest";
import { previewFacility } from "@/lib/api/direct-lending.api";
import { FacilityEditor } from "./facility-editor";

vi.mock("@/lib/api/direct-lending.api", () => ({ previewFacility: vi.fn() }));

it("loads on demand, invalidates stale results and pins the draft to the recorded terms", async () => {
  const reference = {
    loanId: "loan", borrower: { borrowerName: "Northwind" }, currency: "USD",
    version: 2, termsHash: "abc", feeDayBasis: 360, annualUnusedFeeRate: 0.01,
    committedLimit: 1000, availableFrom: "2026-01-01", availableThrough: "2026-12-31"
  };
  const result = {
    reference, asOf: "2026-06-01", knownAt: "2026-06-01T12:00:00Z", sourceEventIds: ["draw"],
    cancelled: 0, fundedPrincipal: 400, unusedCommitment: 600, availableToDraw: 600, dailyCommitmentFee: 0.02
  };
  vi.mocked(previewFacility).mockResolvedValueOnce(result).mockResolvedValueOnce({
    ...result, draftReason: "Reduce limit", unusedCommitment: 500, availableToDraw: 500
  });
  render(<FacilityEditor loanId="loan" />);
  expect(previewFacility).not.toHaveBeenCalled();
  fireEvent.change(screen.getByLabelText("As of"), { target: { value: result.asOf } });
  fireEvent.click(screen.getByText("Load facility"));
  expect(await screen.findByText("Funded principal")).toBeInTheDocument();
  expect(screen.getByText(/Recorded terms · Jun 1, 2026/)).toBeInTheDocument();
  fireEvent.change(screen.getByLabelText("Committed limit"), { target: { value: "900" } });
  expect(screen.queryByText("Funded principal")).toBeNull();
  fireEvent.change(screen.getByLabelText("Edit reason"), { target: { value: "Reduce limit" } });
  fireEvent.click(screen.getByText("Preview draft"));
  expect(await screen.findByText(/Draft · Reduce limit/)).toBeInTheDocument();
  expect(previewFacility).toHaveBeenLastCalledWith("loan", result.asOf, {
    expectedVersion: 2, expectedTermsHash: "abc", committedLimit: 900,
    availableFrom: reference.availableFrom, availableThrough: reference.availableThrough,
    annualUnusedFeeRate: 0.01, reason: "Reduce limit"
  });
});
