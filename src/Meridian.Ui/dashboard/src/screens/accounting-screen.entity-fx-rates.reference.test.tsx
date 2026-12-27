import { fireEvent, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { renderWithRouter } from "@/test/render";
import { postEntityOperation } from "@/lib/api/entity-operations.api";
import { listReferenceRateSources, resolveReferenceFxRate } from "@/lib/api/reference-rates.api";
import type { LedgerBook } from "@/types";
import type { EntityOperationScope } from "@/types/entity-operations";
import type { ReferenceFxResolution, ReferenceRateSource } from "@/types/reference-rates.types";
import { FxRateSetEditor } from "./accounting-screen.entity-fx-rates";

vi.mock("@/lib/api/entity-operations.api", async () => ({
  ...await vi.importActual<typeof import("@/lib/api/entity-operations.api")>("@/lib/api/entity-operations.api"),
  getEntityOperation: vi.fn(), postEntityOperation: vi.fn()
}));
vi.mock("@/lib/api/reference-rates.api", () => ({ listReferenceRateSources: vi.fn(), resolveReferenceFxRate: vi.fn() }));

const book: LedgerBook = { ledgerBookId: "book-a", fundProfileId: "group", fundStructureNodeId: "entity-a", fundStructureNodeKind: "Entity",
  displayName: "Entity A primary", baseCurrency: "USD", createdAt: "2026-01-01", updatedAt: "2026-01-01", accountingBasis: "Primary", accountingPolicyId: "operating", accountingPolicyVersion: "v1" };
const scope: EntityOperationScope = { book, books: [book], capabilities: { canManageAgreements: true, canManageLedger: true, canManageLifecycle: true, canViewLedger: true },
  graph: { organizations: [], entities: [], ownershipLinks: [] } };

const base: ReferenceFxResolution = {
  publisher: "ecb", fromCurrency: "GBP", toCurrency: "USD", requestedDate: "2026-11-30", status: "Resolved", method: "Cross",
  rate: 1.3048269254, rateText: "1.3048269254", roundedToDecimals: 10, fixingDate: "2026-11-30", legs: [],
  evidence: "1 GBP = 1.3048269254 USD, the ratio of ECB reference rate of 2026-11-30: 1 EUR = 1.0894 USD (EXR.D.USD.EUR.SP00.A).",
  message: "A cross rate through EUR from two fixings of the same date, rounded to 10 decimal places.",
  nearestEarlierFixingDate: null, retrievedAt: "2026-12-07T15:00:00Z", responseSha256: "a".repeat(64)
};

function enterQuote(date: string) {
  fireEvent.change(screen.getByLabelText("Quote 1 source currency"), { target: { value: "gbp" } });
  fireEvent.change(screen.getByLabelText("Quote 1 date"), { target: { value: date } });
}

beforeEach(() => {
  vi.mocked(listReferenceRateSources).mockReset().mockRejectedValue(new Error("offline"));
  vi.mocked(resolveReferenceFxRate).mockReset();
  vi.mocked(postEntityOperation).mockReset();
});

describe("FX rate set filled from the ECB reference rate", () => {
  it("is unavailable until both currencies and the date are entered", () => {
    renderWithRouter(<FxRateSetEditor scope={scope} previous={null} onSaved={vi.fn()} onCancel={vi.fn()} />);
    expect(screen.getByRole("button", { name: "Fill quote 1 from the ECB reference rate" })).toBeDisabled();
  });

  it("fills the exact rate text and its evidence for that date, and still requires approval", async () => {
    vi.mocked(resolveReferenceFxRate).mockResolvedValue(base);
    renderWithRouter(<FxRateSetEditor scope={scope} previous={null} onSaved={vi.fn()} onCancel={vi.fn()} />);
    enterQuote("2026-11-30");
    fireEvent.click(screen.getByRole("button", { name: "Fill quote 1 from the ECB reference rate" }));

    await waitFor(() => expect(screen.getByLabelText("Quote 1 exact rate")).toHaveValue("1.3048269254"));
    expect(resolveReferenceFxRate).toHaveBeenCalledWith({ source: "ecb", from: "GBP", to: "USD", date: "2026-11-30" });
    expect(screen.getByLabelText("Quote 1 evidence")).toHaveValue(base.evidence);
    expect(screen.getByLabelText("Quote 1 date")).toHaveValue("2026-11-30");
    expect(postEntityOperation).not.toHaveBeenCalled();
  });

  it("asks a configured publisher when the operator chooses it, and shows that publisher's own terms", async () => {
    const source = (name: string, displayName: string, notes: string): ReferenceRateSource =>
      ({ name, displayName, kind: "ExchangeRateFixings", requiresCredential: false, baseCurrency: "EUR", series: [], notes });
    vi.mocked(listReferenceRateSources).mockResolvedValue([
      source("acme-bank", "Bank of Acme (acme-bank)", "Daily average, noon local time."),
      source("ecb", "European Central Bank euro reference rates", "Euro fixings."),
      { ...source("nyfed", "New York Fed", "SOFR."), kind: "InterestRateFixings" }
    ]);
    vi.mocked(resolveReferenceFxRate).mockResolvedValue({ ...base, publisher: "acme-bank" });
    renderWithRouter(<FxRateSetEditor scope={scope} previous={null} onSaved={vi.fn()} onCancel={vi.fn()} />);
    enterQuote("2026-11-30");

    const choice = await screen.findByLabelText("Reference rate publisher");
    expect(choice).toHaveValue("ecb");
    expect(screen.queryByRole("option", { name: "New York Fed" })).toBeNull();
    fireEvent.change(choice, { target: { value: "acme-bank" } });
    expect(screen.getByText("Daily average, noon local time.")).toBeVisible();
    fireEvent.click(screen.getByRole("button", { name: "Fill quote 1 from the Bank of Acme (acme-bank) reference rate" }));

    await waitFor(() => expect(resolveReferenceFxRate).toHaveBeenCalledWith({ source: "acme-bank", from: "GBP", to: "USD", date: "2026-11-30" }));
    expect(postEntityOperation).not.toHaveBeenCalled();
  });

  it("leaves the quote untouched on a day without a fixing and names the earlier date instead of using it", async () => {
    vi.mocked(resolveReferenceFxRate).mockResolvedValue({ ...base, status: "NoFixingOnDate", method: null, rate: null, rateText: null, evidence: null, fixingDate: null,
      nearestEarlierFixingDate: "2026-11-27", message: "The publisher fixed no rate on 2026-11-29. Its last earlier fixing is dated 2026-11-27; request that date to use it." });
    renderWithRouter(<FxRateSetEditor scope={scope} previous={null} onSaved={vi.fn()} onCancel={vi.fn()} />);
    enterQuote("2026-11-29");
    fireEvent.change(screen.getByLabelText("Quote 1 exact rate"), { target: { value: "1.3" } });
    fireEvent.click(screen.getByRole("button", { name: "Fill quote 1 from the ECB reference rate" }));

    expect(await screen.findByText(/last earlier fixing is dated 2026-11-27.*The quote was not changed\./)).toBeVisible();
    expect(screen.getByLabelText("Quote 1 exact rate")).toHaveValue("1.3");
    expect(screen.getByLabelText("Quote 1 date")).toHaveValue("2026-11-29");
  });

  it("reports a publisher failure without changing the quote", async () => {
    vi.mocked(resolveReferenceFxRate).mockRejectedValue(new Error("The exchange-rate publisher could not be read."));
    renderWithRouter(<FxRateSetEditor scope={scope} previous={null} onSaved={vi.fn()} onCancel={vi.fn()} />);
    enterQuote("2026-11-30");
    fireEvent.click(screen.getByRole("button", { name: "Fill quote 1 from the ECB reference rate" }));

    expect(await screen.findByText(/could not be read\. The quote was not changed\./)).toBeVisible();
    expect(screen.getByLabelText("Quote 1 exact rate")).toHaveValue("");
  });
});
