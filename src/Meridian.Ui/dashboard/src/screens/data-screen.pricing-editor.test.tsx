import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { getJson, postJson } from "@/lib/api/http-client";
import { PricingEditor } from "./data-screen.pricing-editor";

vi.mock("@/lib/api/http-client", () => ({ getJson: vi.fn(), postJson: vi.fn() }));

it("keeps blank prices unknown and preserves the draft across a conflicting save", async () => {
  vi.mocked(getJson).mockResolvedValueOnce({ revision: "first", periods: [] })
    .mockResolvedValueOnce({ revision: "second", periods: [] });
  const cost = { currency: "USD", isComplete: true, incrementalCharge: 4, modeledPeriodTotal: 14 };
  const comparison = { current: null, proposed: cost };
  vi.mocked(postJson).mockResolvedValueOnce({
    current: null, proposed: { isComplete: false }, incompleteReason: "Enter overage price"
  }).mockResolvedValueOnce(comparison)
    .mockRejectedValueOnce(new ApiError({ path: "", status: 409, detail: "Another editor saved terms" }))
    .mockResolvedValueOnce(comparison).mockResolvedValueOnce(comparison);
  render(<PricingEditor provider="sample" requests={3} />);
  fireEvent.click(screen.getByText("Manage pricing terms"));
  fireEvent.click(await screen.findByText("Add period"));
  const enter = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });
  enter("Plan name", "Sample");
  enter("Effective from", "2026-12-01");
  enter("Effective through", "2026-12-31");
  enter("Sample date", "2026-12-07");
  enter("Included units", "10");
  enter("Units used this period", "9");
  enter("Fixed fee per period", "10");
  enter("Usage timestamp (UTC)", "2026-12-07T10:00");
  expect(screen.getByLabelText("Currency")).toHaveValue("");
  fireEvent.click(screen.getByText("Preview estimate"));
  expect(postJson).not.toHaveBeenCalled();
  enter("Currency", "USD");
  fireEvent.click(screen.getByText("Preview estimate"));
  await screen.findByText("Enter overage price");
  expect(postJson).toHaveBeenLastCalledWith("/api/backfill/pricing/preview?provider=sample",
    expect.objectContaining({ terms: expect.objectContaining({ currency: "USD", overageUnitPrice: null }) }));
  expect(screen.getByRole("button", { name: "Save revision" })).toBeDisabled();
  enter("Overage price per unit", "2");
  fireEvent.click(screen.getByText("Preview estimate"));
  await screen.findByText(/Proposed estimate · USD \$4.00/);
  fireEvent.click(screen.getByText("Save revision"));
  await screen.findByText("Another editor saved terms");
  fireEvent.click(screen.getByText("Reload periods"));
  await waitFor(() => expect(screen.getByRole("button", { name: "Reload periods" })).toBeEnabled());
  expect(screen.getByLabelText("Overage price per unit")).toHaveValue(2);
  fireEvent.click(screen.getByText("Preview estimate"));
  fireEvent.click(await screen.findByText("Save revision"));
  await screen.findByText(/Revision saved/);
  expect(postJson).toHaveBeenLastCalledWith("/api/backfill/pricing?provider=sample",
    expect.objectContaining({ revision: "second", sampleRequests: 3 }));
});

it("preserves the recorded currency and pricing options when editing a period", async () => {
  const plan = {
    planName: "Recorded plan", currency: "EUR", billingPeriod: "daily", usageUnit: "credits",
    verification: "vendor-documented", overageAllowed: false, unitsPerHistoricalRequest: 2,
    effectiveFrom: "2026-12-01", effectiveTo: "2026-12-31", usageAsOf: "2026-12-07T10:00:00Z",
    fixedFeePerPeriod: 10, includedUnitsPerPeriod: 100, unitsUsedThisPeriod: 42,
    overageUnitPrice: null, sourceUrl: null
  };
  vi.mocked(getJson).mockResolvedValueOnce({ revision: "recorded", periods: [plan] });
  vi.mocked(postJson).mockResolvedValueOnce({ current: null, proposed: { isComplete: false } });
  render(<PricingEditor provider="sample" requests={3} />);
  fireEvent.click(screen.getByText("Manage pricing terms"));
  fireEvent.click(await screen.findByText("Edit period"));

  expect(screen.getByLabelText("Currency")).toHaveValue("EUR");
  fireEvent.click(screen.getByText("Preview estimate"));

  expect(postJson).toHaveBeenLastCalledWith("/api/backfill/pricing/preview?provider=sample",
    expect.objectContaining({ editIndex: 0, terms: expect.objectContaining({
      currency: "EUR", billingPeriod: "daily", usageUnit: "credits", verification: "vendor-documented", overageAllowed: false
    }) }));
  await screen.findByText("Proposed estimate · Incomplete");
});
