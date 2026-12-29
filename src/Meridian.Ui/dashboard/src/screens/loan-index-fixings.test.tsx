import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import { LoanIndexFixingSection, defaultFixingSelection } from "./loan-index-fixings";
import {
  getPublishedIndexFixingReview,
  listReferenceRateSources,
  recordPublishedIndexFixings
} from "@/lib/api/reference-rates.api";
import type { PublishedIndexFixingReview } from "@/types/reference-rates.types";

vi.mock("@/lib/api/reference-rates.api", () => ({
  listReferenceRateSources: vi.fn(),
  getPublishedIndexFixingReview: vi.fn(),
  recordPublishedIndexFixings: vi.fn(),
  resolveReferenceFxRate: vi.fn()
}));

const review: PublishedIndexFixingReview = {
  indexName: "SOFR", provider: "nyfed", seriesId: "SOFR", seriesDiffersFromIndexName: false,
  from: "2026-01-12", to: "2026-01-16",
  rows: [
    { observationDate: "2026-01-12", status: "Agrees", publishedOriginalValue: "4.31", publishedUnit: "Percent", publishedRateFraction: 0.0431, publishedNote: null,
      recordedRateFraction: 0.0431, recordedRevision: 1, recordedSourceRef: "nyfed:SOFR:2026-01-12", recordedBy: "ops", differenceBasisPoints: 0 },
    { observationDate: "2026-01-13", status: "Differs", publishedOriginalValue: "4.30", publishedUnit: "Percent", publishedRateFraction: 0.043, publishedNote: null,
      recordedRateFraction: 0.0435, recordedRevision: 1, recordedSourceRef: "operator entry", recordedBy: "ops", differenceBasisPoints: 5 },
    { observationDate: "2026-01-14", status: "NotRecorded", publishedOriginalValue: "4.29", publishedUnit: "Percent", publishedRateFraction: 0.0429, publishedNote: null,
      recordedRateFraction: null, recordedRevision: null, recordedSourceRef: null, recordedBy: null, differenceBasisPoints: null },
    { observationDate: "2026-01-16", status: "RecordedNotPublished", publishedOriginalValue: null, publishedUnit: null, publishedRateFraction: null, publishedNote: null,
      recordedRateFraction: 0.042, recordedRevision: 1, recordedSourceRef: "operator entry", recordedBy: "ops", differenceBasisPoints: null }
  ],
  notRecordedCount: 1, agreesCount: 1, differsCount: 1, recordedNotPublishedCount: 1, publishedAmbiguousCount: 0,
  retrievedAt: "2026-01-20T12:00:00Z", notes: ["Recording a fixing does not change a reset that was already applied."]
};

beforeEach(() => {
  vi.mocked(listReferenceRateSources).mockResolvedValue([
    { name: "fred", displayName: "fred", kind: "InterestRateFixings", requiresCredential: true, baseCurrency: null, series: [], notes: "" },
    { name: "nyfed", displayName: "New York Fed", kind: "InterestRateFixings", requiresCredential: false, baseCurrency: null,
      series: [{ seriesId: "SOFR", description: "Secured Overnight Financing Rate", unit: "Percent", currency: "USD" }], notes: "" },
    { name: "ecb", displayName: "ECB", kind: "ExchangeRateFixings", requiresCredential: false, baseCurrency: "EUR", series: [], notes: "" }
  ]);
  vi.mocked(getPublishedIndexFixingReview).mockResolvedValue(review);
  vi.mocked(recordPublishedIndexFixings).mockResolvedValue({
    indexName: "SOFR", provider: "nyfed", seriesId: "SOFR", writtenCount: 1, unchangedCount: 0,
    outcomes: [{ observationDate: "2026-01-14", outcome: "Recorded", message: "The published fixing was recorded." }]
  });
});

describe("loan index fixings against the publisher", () => {
  it("preselects only unrecorded dates; a differing fixing needs its own tick", () => {
    expect([...defaultFixingSelection(review)]).toEqual(["2026-01-14"]);
    expect(defaultFixingSelection(null).size).toBe(0);
  });

  it("shows unknown values as not recorded or not published, never as zero, and offers only actionable rows", async () => {
    const { container } = render(<LoanIndexFixingSection />);
    await waitFor(() => expect(screen.getByLabelText("Publisher")).toHaveValue("nyfed"));
    fireEvent.click(screen.getByRole("button", { name: "Compare with publisher" }));
    const table = await screen.findByRole("table", { name: "Published and recorded fixings" });

    const notRecorded = within(table).getByText("2026-01-14").closest("tr")!;
    expect(within(notRecorded).getByText("Published, not yet recorded")).toBeVisible();
    expect(within(notRecorded).getByText("Nothing recorded")).toBeVisible();
    expect(within(notRecorded).queryByText(/0\.0000%/)).toBeNull();
    const notPublished = within(table).getByText("2026-01-16").closest("tr")!;
    expect(within(notPublished).getByText("Not published")).toBeVisible();
    expect(within(table).getByText("5.00 bp")).toBeVisible();
    expect(within(table).queryByRole("checkbox", { name: /2026-01-12/ })).toBeNull();
    expect(within(table).queryByRole("checkbox", { name: /2026-01-16/ })).toBeNull();
    expect(screen.getByLabelText("Record 2026-01-14")).toBeChecked();
    expect(screen.getByLabelText("Replace the recorded fixing for 2026-01-13")).not.toBeChecked();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("records the ticked dates, sending replacements separately, and rereads the comparison", async () => {
    render(<LoanIndexFixingSection />);
    await waitFor(() => expect(screen.getByLabelText("Publisher")).toHaveValue("nyfed"));
    fireEvent.click(screen.getByRole("button", { name: "Compare with publisher" }));
    fireEvent.click(await screen.findByLabelText("Replace the recorded fixing for 2026-01-13"));
    fireEvent.click(screen.getByRole("button", { name: "Record 2 selected fixings from the publisher" }));

    await screen.findByText("1 fixing recorded");
    expect(recordPublishedIndexFixings).toHaveBeenCalledWith({
      indexName: "SOFR", provider: "nyfed", seriesId: null, dates: ["2026-01-14"], supersedeDates: ["2026-01-13"]
    });
    expect(getPublishedIndexFixingReview).toHaveBeenCalledTimes(2);
  });

  it("reports a publisher that could not be read instead of an empty window", async () => {
    vi.mocked(getPublishedIndexFixingReview).mockRejectedValueOnce(new Error("The rate publisher could not be read."));
    render(<LoanIndexFixingSection />);
    await waitFor(() => expect(screen.getByLabelText("Publisher")).toHaveValue("nyfed"));
    fireEvent.click(screen.getByRole("button", { name: "Compare with publisher" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Nothing was recorded.");
    expect(screen.queryByRole("table")).toBeNull();
    expect(recordPublishedIndexFixings).not.toHaveBeenCalled();
  });
});
