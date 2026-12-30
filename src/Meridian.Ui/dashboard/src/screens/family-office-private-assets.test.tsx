import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { FamilyOfficePrivateAssets } from "@/screens/family-office-private-assets";
import type { PrivateAsset, PrivateAssetRegister, PrivateAssetValuation } from "@/types/private-assets.types";

const fetchMock = vi.fn<typeof fetch>();
const HOUSEHOLD = "11111111-1111-4111-8111-111111111111";
const ASSETS = `/api/workstation/family-office/${HOUSEHOLD}/private-assets`;

const valuation = (change: Partial<PrivateAssetValuation> = {}): PrivateAssetValuation => ({
  valuationId: "v-1", privateAssetId: "p-1", valuationDate: "2026-06-30", currency: "USD", value: "721034985779000.115",
  method: "Independent appraisal", documentName: "appraisal.pdf", documentContentType: "application/pdf", documentBytes: 12,
  recordedBy: "owner", recordedAtUtc: "2026-07-05T10:00:00Z", ...change
});
const asset = (change: Partial<PrivateAsset> = {}): PrivateAsset => ({
  privateAssetId: "p-1", displayName: "Synthetic building", ownerId: "o-1", ownerName: "Synthetic holding company",
  state: "Stale", isInTotal: true, ageDays: 182, current: valuation(), history: [valuation()], ...change
});
const unvalued = asset({ privateAssetId: "p-2", displayName: "Synthetic company", state: "NoValuation", isInTotal: false, ageDays: null, current: null, history: [] });
const register = (change: Partial<PrivateAssetRegister> = {}): PrivateAssetRegister => ({
  familyOfficeId: HOUSEHOLD, baseCurrency: "USD", asOfDate: "2026-12-29", staleAfterDays: 100, maxDocumentBytes: 1024,
  assets: [asset(), unvalued], owners: [{ ownerId: "o-1", displayName: "Synthetic holding company" }],
  withheldCount: 0, canRecord: true, canAddAsset: true, attestation: "Self-attested.", ...change
});
const response = (body: unknown, status = 200) =>
  new Response(status === 204 ? null : JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
const bodyOf = (call: number) => JSON.parse(String(fetchMock.mock.calls[call][1]?.body));
const file = (size = 9) => new File(["a".repeat(size)], "statement.txt", { type: "text/plain" });

beforeEach(() => { fetchMock.mockReset(); vi.stubGlobal("fetch", fetchMock); });
afterEach(() => vi.unstubAllGlobals());

async function open(first = register(), onRecorded = vi.fn()) {
  fetchMock.mockResolvedValueOnce(response(first));
  const view = render(<FamilyOfficePrivateAssets familyOfficeId={HOUSEHOLD} onRecorded={onRecorded} />);
  await screen.findByRole("table", { name: "Private assets" });
  return { ...view, onRecorded };
}

async function fill(name: string, value = "250,000.50") {
  const form = await screen.findByRole("form", { name });
  await userEvent.type(within(form).getByLabelText("Valuation date"), "2026-12-01");
  await userEvent.type(within(form).getByLabelText("Value"), value);
  await userEvent.type(within(form).getByLabelText("Method"), "Cost");
  return form;
}

describe("FamilyOfficePrivateAssets", () => {
  it("shows exact values, their age and that an unvalued asset is unknown rather than zero", async () => {
    const { container } = await open();

    const rows = within(screen.getByRole("table", { name: "Private assets" })).getAllByRole("row");
    expect(rows[1]).toHaveTextContent("721,034,985,779,000.115 USD");
    expect(rows[1]).toHaveTextContent("2026-06-30 (182 days ago)");
    expect(rows[1]).toHaveTextContent("Included, out of date");
    expect(rows[2]).toHaveTextContent("No valuation");
    expect(rows[2]).not.toHaveTextContent(/\b0\b/);
    expect(fetchMock.mock.calls[0][0]).toBe(ASSETS);
    await userEvent.click(screen.getByRole("button", { name: "Valuations of Synthetic building" }));
    expect((await axe(container)).violations).toEqual([]);
  });

  it("records nothing until a document is attached, then sends the exact value once per attempt", async () => {
    const { onRecorded } = await open();
    await userEvent.click(screen.getByRole("button", { name: "Valuations of Synthetic company" }));
    const form = await fill("Add a valuation");

    const record = within(form).getByRole("button", { name: "Record valuation" });
    expect(record).toBeDisabled();
    expect(within(form).getByText("Attach the document behind the value.")).toBeInTheDocument();
    await userEvent.upload(within(form).getByLabelText("Document"), file(2000));
    expect(record).toBeDisabled();
    await userEvent.upload(within(form).getByLabelText("Document"), file());

    fetchMock.mockRejectedValueOnce(new TypeError("connection lost"));
    await userEvent.click(record);
    expect(await screen.findByRole("alert")).toBeInTheDocument();
    const first = bodyOf(1);
    expect(first).toMatchObject({ valuationDate: "2026-12-01", value: "250000.50", currency: "USD", method: "Cost",
      documentName: "statement.txt", documentBase64: btoa("aaaaaaaaa"), supersedesValuationId: null });
    expect(onRecorded).not.toHaveBeenCalled();

    fetchMock.mockResolvedValueOnce(response(valuation({ valuationId: first.valuationId, privateAssetId: "p-2", value: "250000.5" }), 201))
      .mockResolvedValueOnce(response(register()));
    await userEvent.click(record);
    await waitFor(() => expect(onRecorded).toHaveBeenCalledOnce());
    expect(fetchMock.mock.calls[2][0]).toBe(`${ASSETS}/p-2/valuations`);
    expect(bodyOf(2).valuationId).toBe(first.valuationId);
  });

  it("asks what was wrong before a correction and names the row it replaces", async () => {
    await open();
    await userEvent.click(screen.getByRole("button", { name: "Valuations of Synthetic building" }));
    await userEvent.click(screen.getByRole("button", { name: "Correct the 2026-06-30 valuation" }));
    const form = await screen.findByRole("form", { name: "Correct a valuation" });
    expect(within(form).getByLabelText("Value")).toHaveValue("721034985779000.115");
    await userEvent.upload(within(form).getByLabelText("Document"), file());
    expect(within(form).getByRole("button", { name: "Record correction" })).toBeDisabled();
    await userEvent.type(within(form).getByLabelText("What was wrong"), "Typo");
    fetchMock.mockResolvedValueOnce(response({ title: "Conflict", detail: "That valuation has already been corrected." }, 409));
    await userEvent.click(within(form).getByRole("button", { name: "Record correction" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("already been corrected");
    expect(bodyOf(1)).toMatchObject({ note: "Typo", supersedesValuationId: "v-1" });
  });

  it("adds an asset and opens it for its first value", async () => {
    await open(register({ assets: [] }));
    await userEvent.type(screen.getByLabelText("New private asset"), "Synthetic company");
    fetchMock.mockResolvedValueOnce(response(null, 204));
    fetchMock.mockImplementationOnce(async () => response(register({ assets: [{ ...unvalued, privateAssetId: bodyOf(1).privateAssetId }] })));
    await userEvent.click(screen.getByRole("button", { name: "Add asset" }));

    expect(await screen.findByRole("form", { name: "Add a valuation" })).toBeInTheDocument();
    expect(bodyOf(1)).toMatchObject({ ownerId: "o-1", displayName: "Synthetic company" });
  });

  it("offers a reader no way to record, and says when a document no longer matches", async () => {
    await open(register({ canRecord: false, canAddAsset: false, withheldCount: 2, assets: [asset({ state: "DocumentUnavailable", isInTotal: false })] }));
    expect(screen.getByText(/2 more not shown/)).toBeInTheDocument();
    expect(screen.getByText("Document unavailable, not counted")).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Valuations of Synthetic building" }));
    expect(screen.getByText("The latest value is not counted")).toBeInTheDocument();
    expect(screen.queryByRole("form")).not.toBeInTheDocument();
    fetchMock.mockResolvedValueOnce(response({ detail: "The document behind this valuation is missing or has changed since it was recorded." }, 409));
    await userEvent.click(screen.getByRole("button", { name: "Download appraisal.pdf for 2026-06-30" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("has changed since it was recorded");
  });

  it("refuses a list for another household", async () => {
    fetchMock.mockResolvedValueOnce(response(register({ familyOfficeId: "other" })));
    render(<FamilyOfficePrivateAssets familyOfficeId={HOUSEHOLD} onRecorded={vi.fn()} />);
    expect(await screen.findByText("Private assets could not be loaded. Try again.")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });
});
