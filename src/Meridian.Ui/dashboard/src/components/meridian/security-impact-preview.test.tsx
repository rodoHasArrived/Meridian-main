import { act, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { afterEach, describe, expect, it, vi } from "vitest";
import { formatTimestamp } from "@/lib/format";
import { decodeImpactReceipt } from "@/lib/security-impact-evidence";
import { getImpactReportReferences, getSecurityImpactPreview, type SecurityImpactPreviewReceipt } from "@/lib/api/security-impact-preview.api";
import { SecurityImpactPreview } from "./security-impact-preview";
// The cash-flow comparison loads on its own; it stays pending here so this case covers the receipt.
vi.mock("@/lib/api/security-impact-preview.api", () => ({ getImpactReportReferences: vi.fn(() => new Promise(() => {})), getSecurityImpactPreview: vi.fn(), getSecurityCashFlowDiff: () => new Promise(() => {}) }));

afterEach(() => vi.unstubAllGlobals());

const correction: SecurityImpactPreviewReceipt = {
  contentSha256: "a".repeat(64), dependencyFingerprint: "b".repeat(64),
  capturedAt: "2026-11-14T00:00:00Z", asOf: "2026-11-01T00:00:00Z", fundProfileId: "fund-a",
  securityId: "security", revisionId: "revision", canonicalVersion: 3,
  previousTerms: {
    currency: "CAD", effectiveFrom: "2026-02-01T00:00:00Z",
    assetSpecificTerms: { couponRateUnit: "Fraction", preferredTerms: { dividendRate: "0.02500000000000001" }, floor: 0, cap: null }
  },
  proposedTerms: {
    currency: "CAD", effectiveFrom: "2026-03-01T00:00:00Z",
    assetSpecificTerms: { couponRateUnit: "Fraction", preferredTerms: { dividendRate: "0.02500000000000002" }, cap: 0, callable: false }
  },
  books: { completeness: "Partial", bookIds: ["book-x", "book-y"], basis: "Candidate fund books", issues: [] },
  periods: ["Open", "SoftClosed", "HardClosed", "Unresolved"].map((status, index) => ({
    bookId: "book-x", periodId: `period-${index}`, version: index + 1, status,
    startDate: `2026-0${index + 1}-01`, endDate: `2026-0${index + 1}-28`
  })),
  reports: { completeness: "Partial", runIds: ["released-1"], issues: [] },
  before: null, after: { modelVersion: "v5", projection: { schedule: [{ amount: 3 }] } }, issues: []
};

describe("impact evidence inspection", () => {
  it.each([
    { fundProfileId: "other-fund", expected: "fund", bound: true, readable: false, ready: false },
    { fundProfileId: null, expected: null, bound: true, readable: true, ready: false },
    { fundProfileId: null, expected: null, bound: false, readable: true, ready: false },
    { fundProfileId: null, expected: "fund", bound: false, readable: true, ready: false },
    { fundProfileId: null, expected: "fund", bound: true, readable: true, ready: true }
  ])("checks the fund and retained binding before inspection ($fundProfileId, expected=$expected, bound=$bound)", async ({ fundProfileId, expected, bound, readable, ready }) => {
    const digest = "e".repeat(64);
    const inspected = vi.fn();
    vi.mocked(getSecurityImpactPreview).mockResolvedValueOnce({
      contentSha256: digest, dependencyFingerprint: "b".repeat(64), capturedAt: "2026-11-14T00:00:00Z",
      asOf: "2026-11-01T00:00:00Z", securityId: "security", revisionId: "revision", canonicalVersion: 3,
      fundProfileId, books: { completeness: "Complete", bookIds: [], basis: "Fund books", issues: [] },
      periods: [], reports: { completeness: "Complete", runIds: [], issues: [] }, before: null, after: null, issues: []
    });
    render(<SecurityImpactPreview receiptId={digest} expectedSecurityId="security" expectedRevisionId="revision"
      expectedFundProfileId={expected} boundReceiptId={bound ? digest : "another-receipt"} onInspected={inspected} />);
    if (readable) {
      expect(await screen.findByRole("region", { name: "Retained edit impact" })).toBeVisible();
      expect(screen.getByText(ready ? /linked to the retained revision/ : /receipt is read-only/)).toBeVisible();
    } else {
      expect(await screen.findByRole("alert")).toHaveTextContent("does not match");
      expect(screen.queryByRole("region", { name: "Retained edit impact" })).not.toBeInTheDocument();
    }
    // onInspected runs in a passive effect that React may flush after the region is committed.
    await waitFor(() => expect(inspected).toHaveBeenCalledTimes(ready ? 1 : 0));
  });

  it("shows unavailable prior calculation and incomplete coverage without a zero delta", async () => {
    const receipt: SecurityImpactPreviewReceipt = {
      contentSha256: "a".repeat(64), dependencyFingerprint: "b".repeat(64), capturedAt: "2026-11-14T00:00:00Z",
      asOf: "2026-11-01T00:00:00Z", securityId: "security", revisionId: "revision", canonicalVersion: 3,
      books: { completeness: "Partial", bookIds: ["book"], basis: "All fund books", issues: [] },
      periods: [{ bookId: "book", periodId: "period", version: 4, startDate: "2026-10-01", endDate: "2026-10-31", status: "HardClosed" }],
      reports: { completeness: "Unavailable", runIds: [], issues: [] },
      before: { modelVersion: "v5", projection: { schedule: [], blockedReason: "Missing rate unit" } },
      after: { modelVersion: "v5", projection: { schedule: [{ amount: 5 }] } }, issues: []
    };
    vi.mocked(getSecurityImpactPreview).mockResolvedValue(receipt);
    const inspected = vi.fn();
    const view = render(<SecurityImpactPreview receiptId={receipt.contentSha256} onInspected={inspected} />);
    expect(await screen.findByText("Missing rate unit")).toBeInTheDocument();
    expect(screen.getByText("Hard closed")).toBeInTheDocument();
    expect(screen.getByText(/1 candidate book\./)).toBeVisible();
    expect(screen.getByText(/zero-impact conclusion is unavailable/)).toBeInTheDocument();
    await waitFor(() => expect(inspected).toHaveBeenCalledWith(receipt));
    expect(screen.getByText(/Accounting owns restatement decisions/)).toBeVisible();
    expect(screen.getByRole("region", { name: "Unknown impact" })).toHaveTextContent("Contractual cash-flow differences");
    expect(screen.queryByText(/No matching released runs/)).not.toBeInTheDocument();

    const partial = { ...receipt, fundProfileId: "fund", contentSha256: "c".repeat(64),
      before: { modelVersion: "v5", projection: { schedule: [], blocker: { code: "Rate", reason: "Unresolved index" } } },
      after: { modelVersion: "v5", projection: { schedule: [] } },
      reports: { completeness: "Partial", runIds: ["released-17", "released-17", "released-23"],
        issues: [{ code: "Gap", reason: "Missing provenance" }] } };
    vi.mocked(getImpactReportReferences).mockResolvedValueOnce({ receiptId: partial.contentSha256,
      lines: [{ reportId: "pack-1", version: 2, period: "2026-12", lineKey: "income", evidenceId: "ev-1" }],
      unknownImpact: ["Period coverage incomplete"] });
    vi.mocked(getSecurityImpactPreview).mockResolvedValueOnce(partial);
    view.rerender(<SecurityImpactPreview receiptId={partial.contentSha256} />);
    const known = within(await screen.findByRole("region", { name: "Known affected report references" }));
    expect(screen.getByText("Unresolved index")).toBeVisible();
    expect(screen.getByText(/No retained payments available/)).toBeVisible();
    expect(await known.findByText("pack-1")).toBeVisible();
    expect(known.getByText("ev-1")).toBeVisible();
    expect(screen.getByText("Period coverage incomplete")).toBeVisible();
    expect(known.getByText("released-17")).toBeVisible();
    expect(known.getByText("released-23")).toBeVisible();
    expect(screen.getByRole("region", { name: "Unknown impact" })).toHaveTextContent("Missing provenance");

    const complete = { ...receipt, contentSha256: "d".repeat(64),
      reports: { completeness: "Complete", runIds: [], issues: [] } };
    vi.mocked(getSecurityImpactPreview).mockResolvedValueOnce(complete);
    view.rerender(<SecurityImpactPreview receiptId={complete.contentSha256} />);
    expect(await screen.findByText(/No matching released runs in the checked scope/)).toBeVisible();
    expect(screen.queryByText("released-17")).not.toBeInTheDocument();
  });
  it("compares retained and proposed terms without inferring rates or confusing absent, null, zero and false", async () => {
    vi.mocked(getSecurityImpactPreview).mockResolvedValue(decodeImpactReceipt(JSON.stringify(correction)));
    const { container } = render(<SecurityImpactPreview receiptId={correction.contentSha256} />);
    const terms = within(await screen.findByRole("table", { name: "Retained and proposed terms" }));
    for (const instant of [correction.asOf, correction.capturedAt]) {
      expect(screen.getByText(formatTimestamp(instant, { precision: "second" }))).toHaveAttribute("datetime", instant);
    }
    expect(terms.getByRole("row", { name: /Dividend rate/ })).toHaveTextContent(/0.02500000000000001.*0.02500000000000002/);
    expect(terms.getByRole("row", { name: /Coupon rate unit/ })).toHaveTextContent(/Basis.*Fraction/);
    expect(terms.getByRole("row", { name: /Currency/ })).toHaveTextContent("CAD");
    expect(terms.getByRole("row", { name: /Effective from/ })).toHaveTextContent(/2026-02-01.*2026-03-01/);
    expect(terms.getByRole("row", { name: /Floor/ })).toHaveTextContent(/Removed.*0.*Field absent/);
    expect(terms.getByRole("row", { name: /Cap/ })).toHaveTextContent(/Explicit null.*0/);
    expect(terms.getByRole("row", { name: /Callable/ })).toHaveTextContent(/Field absent.*false/);
    expect(screen.getByText(/Actual receipts, settlement/)).toBeVisible();
    expect((await axe(container)).violations).toHaveLength(0);
  });

  it("retains two different numeric wire tokens even when they round to the same JavaScript number", async () => {
    const original = await vi.importActual<typeof import("@/lib/api/security-impact-preview.api")>("@/lib/api/security-impact-preview.api");
    vi.mocked(getSecurityImpactPreview).mockImplementationOnce(original.getSecurityImpactPreview);
    const body = JSON.stringify(correction)
      .replace('"0.02500000000000001"', "0.050000000000000001")
      .replace('"0.02500000000000002"', "0.050000000000000002");
    const fetch = vi.fn().mockResolvedValueOnce(new Response(body, { status: 200 }));
    vi.stubGlobal("fetch", fetch);
    const inspected = vi.fn();
    render(<SecurityImpactPreview receiptId={correction.contentSha256} onInspected={inspected} />);
    const rate = await screen.findByRole("row", { name: /Dividend rate/ });
    expect(rate).toHaveTextContent(/Changed.*0.050000000000000001.*0.050000000000000002/);
    expect(screen.getByLabelText("Proposed terms")).toHaveTextContent(/"dividendRate": 0.050000000000000002/);
    // onInspected runs in a passive effect, which React may flush after the row is committed.
    await waitFor(() => expect(inspected).toHaveBeenCalledOnce());
    expect(inspected.mock.calls[0][0].proposedTerms.assetSpecificTerms.preferredTerms.dividendRate).toBe(0.05);
    expect(fetch).toHaveBeenCalledExactlyOnceWith(`/api/security-master/impact-previews/${correction.contentSha256}`, expect.objectContaining({ cache: "no-store" }));
  });

  it("withholds unsupported numeric comparisons and reserialized values instead of implying equality", async () => {
    const terms = { currency: "CAD", assetSpecificTerms: { couponRate: 0.05, rateUnit: "Fraction" } };
    vi.mocked(getSecurityImpactPreview).mockResolvedValue({ ...correction, previousTerms: terms, proposedTerms: terms });
    render(<SecurityImpactPreview receiptId={correction.contentSha256} />);
    expect(await screen.findByText(/could not preserve all original numbers/)).toBeVisible();
    const rate = screen.getByRole("row", { name: /Coupon rate/ });
    expect(rate).toHaveTextContent("Unverified");
    expect(rate).not.toHaveTextContent("0.05");
    expect(screen.getByLabelText("Proposed terms")).not.toHaveTextContent("0.05");
  });

  it.each([{ status: 206 }, { headers: { "x-meridian-dev-fixture": "true" } }])("refuses incomplete or fixture evidence before decoding %#", async init => {
    const original = await vi.importActual<typeof import("@/lib/api/security-impact-preview.api")>("@/lib/api/security-impact-preview.api");
    vi.mocked(getSecurityImpactPreview).mockImplementationOnce(original.getSecurityImpactPreview);
    vi.stubGlobal("fetch", vi.fn().mockResolvedValueOnce(Response.json(correction, init)));
    const inspected = vi.fn();
    render(<SecurityImpactPreview receiptId={correction.contentSha256} onInspected={inspected} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("could not be loaded");
    expect(inspected).not.toHaveBeenCalled();
  });

  it("keeps unavailable book evidence visible while withholding inspection eligibility", async () => {
    vi.mocked(getSecurityImpactPreview).mockResolvedValue({ ...correction, books: { ...correction.books, completeness: "Unavailable" } });
    const inspected = vi.fn();
    render(<SecurityImpactPreview receiptId={correction.contentSha256} onInspected={inspected} />);
    expect(await screen.findByRole("alert")).toHaveTextContent(/Approval requires ledger book coverage/);
    expect(screen.getByText("Retained correction impact")).toBeVisible();
    expect(inspected).not.toHaveBeenCalled();
  });

  it("filters historically closed and unknown periods without discarding partial report and book coverage", async () => {
    const user = userEvent.setup();
    vi.mocked(getSecurityImpactPreview).mockResolvedValue(correction);
    render(<SecurityImpactPreview receiptId={correction.contentSha256} />);
    const filter = await screen.findByRole("combobox", { name: "Filter retained periods" });
    const periods = within(screen.getByRole("table", { name: "Potentially affected retained periods" }));
    await user.selectOptions(filter, "closed");
    expect(periods.getByText("Hard closed")).toBeVisible();
    expect(periods.getByText("Soft closed")).toBeVisible();
    expect(periods.queryByText("Open")).toBeNull();
    await user.selectOptions(filter, "unknown");
    expect(periods.getByText("Unknown")).toBeVisible();
    expect(screen.getByText(/1 of 4 periods shown/)).toHaveTextContent("2 closed");
    expect(screen.getByText(/coverage is unknown for Book 2/)).toBeVisible();
    expect(screen.getByText(/1 matched run/)).toHaveTextContent(/zero-impact conclusion is unavailable/);
    await user.click(screen.getByText("Book, period and report references"));
    expect(screen.getByText(/Released report run released-1/)).toBeVisible();
    expect(screen.getByText("Unresolved")).toBeVisible();
    expect(getSecurityImpactPreview).toHaveBeenCalledWith(correction.contentSha256, expect.any(AbortSignal));
  });

  it("shows missing term and period evidence without inferring an unlocked period", async () => {
    vi.mocked(getSecurityImpactPreview).mockResolvedValue({ ...correction, proposedTerms: undefined, periods: [] });
    render(<SecurityImpactPreview receiptId={correction.contentSha256} />);
    expect(await screen.findByText(/Lock status and posting impact remain unknown/)).toBeVisible();
    expect(screen.getByText(/Both term snapshots/)).toBeVisible();
    expect(screen.queryByRole("table", { name: "Retained and proposed terms" })).toBeNull();
    expect(screen.queryByRole("combobox")).toBeNull();
  });

  it.each([
    { expectedFundProfileId: "another-fund" }, { expectedSecurityId: "another-security" },
    { expectedRevisionId: "another-revision" }, { expectedCanonicalVersion: 4 }, { receiptId: "c".repeat(64) },
    { expectedAsOf: "2026-11-02T00:00:00Z" }
  ])("withholds financial details and inspection on a mismatched %o", async expected => {
    vi.mocked(getSecurityImpactPreview).mockResolvedValue(correction);
    const inspected = vi.fn();
    const scope = { receiptId: correction.contentSha256, ...expected };
    render(<SecurityImpactPreview {...scope} onInspected={inspected} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("does not match this correction");
    expect(screen.queryByRole("table")).toBeNull();
    expect(inspected).not.toHaveBeenCalled();
  });

  it("aborts outstanding evidence when the selected scope changes and ignores a late response", async () => {
    let finish: (value: SecurityImpactPreviewReceipt) => void;
    vi.mocked(getSecurityImpactPreview).mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }))
      .mockRejectedValueOnce(new Error("denied"));
    const inspected = vi.fn();
    const review = (fund: string) => <SecurityImpactPreview receiptId={correction.contentSha256} expectedFundProfileId={fund} onInspected={inspected} />;
    const { rerender } = render(review("fund-a"));
    const signal = vi.mocked(getSecurityImpactPreview).mock.calls.at(-1)?.[1];
    rerender(review("fund-b"));
    expect(signal?.aborted).toBe(true);
    expect(await screen.findByRole("alert")).toHaveTextContent("could not be loaded");
    await act(async () => finish(correction));
    expect(inspected).not.toHaveBeenCalled();
    expect(screen.queryByRole("table")).toBeNull();
  });
});
