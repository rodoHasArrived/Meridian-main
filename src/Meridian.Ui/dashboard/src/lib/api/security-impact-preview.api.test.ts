import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { getImpactReportReferences, createSecurityImpactPreview, getSecurityCashFlowDiff, getSecurityImpactPreview } from "./security-impact-preview.api";

vi.mock("@/lib/api", () => ({ apiGetJson: vi.fn(), apiPostJson: vi.fn() }));
const receipt = () => ({ contentSha256: "a".repeat(64), dependencyFingerprint: "b".repeat(64),
  securityId: "security-1", revisionId: "revision-1", canonicalVersion: 12,
  asOf: "2026-11-01T00:00:00Z", capturedAt: "2026-11-02T00:00:00Z",
  books: { completeness: "Unavailable", bookIds: [], basis: "Book coverage is unavailable.", issues: [] },
  reports: { completeness: "Unavailable", runIds: [], issues: [] }, periods: [], issues: [] });
beforeEach(() => vi.resetAllMocks());
describe("retained impact evidence", () => {
  it("reads authoritative evidence with development fallback disabled", async () => {
    vi.mocked(apiGetJson).mockResolvedValue(receipt());
    await getSecurityImpactPreview("a".repeat(64));
    expect(apiGetJson).toHaveBeenCalledWith(`/api/security-master/impact-previews/${"a".repeat(64)}`,
      expect.objectContaining({ allowDevelopmentFallback: false, requireCompleteResponse: true }));
  });
  it("rejects an invalid digest without issuing a read", async () => {
    await expect(getSecurityImpactPreview("..")).rejects.toThrow("identity");
    expect(apiGetJson).not.toHaveBeenCalled();
  });
  it.each([
    { previousTerms: { securityId: "unrelated" } },
    { proposedTerms: { version: 13 } },
    { before: { security: { securityId: "unrelated" }, projection: { schedule: [] } } },
    { periods: [{ bookId: "foreign", periodId: "period", version: 4, startDate: "2026-01-01", endDate: "2026-01-31" }] },
    { books: { completeness: "Complete", bookIds: null } },
    { after: { projection: {} } }
  ])("refuses mismatched or incomplete retained review data %#", async (fields) => {
    vi.mocked(apiGetJson).mockResolvedValue({ ...receipt(), ...fields });
    await expect(getSecurityImpactPreview(receipt().contentSha256)).rejects.toThrow(/retained/);
  });
  it("rejects another receipt identity", async () => {
    vi.mocked(apiGetJson).mockResolvedValue(receipt());
    await expect(getSecurityImpactPreview("c".repeat(64))).rejects.toThrow("identity");
  });
  it("rejects a created preview belonging to another revision", async () => {
    vi.mocked(apiPostJson).mockResolvedValue(receipt());
    await expect(createSecurityImpactPreview("security-1", "revision-2", "2026-11-01T00:00:00Z")).rejects.toThrow("another proposal");
  });
  it("checks the exact economic instant, including sub-millisecond ticks, without requiring identical offsets", async () => {
    vi.mocked(apiPostJson).mockResolvedValue({ ...receipt(), asOf: "2026-10-31T20:00:00.0000000-04:00" });
    await expect(createSecurityImpactPreview("security-1", "revision-1", receipt().asOf)).resolves.toMatchObject({ securityId: "security-1" });
    vi.mocked(apiPostJson).mockResolvedValue({ ...receipt(), asOf: "2026-11-01T00:00:00.0000001Z" });
    await expect(createSecurityImpactPreview("security-1", "revision-1", receipt().asOf)).rejects.toThrow("economic date");
  });
  it("requires a new editor preview to retain the frozen draft fund", async () => {
    vi.mocked(apiPostJson).mockResolvedValue({ ...receipt(), fundProfileId: "another-fund" });
    await expect(createSecurityImpactPreview("security-1", "revision-1", "2026-11-01T00:00:00Z", "reviewed-fund")).rejects.toThrow("retained fund profile");
    vi.mocked(apiPostJson).mockResolvedValue({ ...receipt(), fundProfileId: "reviewed-fund" });
    await expect(createSecurityImpactPreview("security-1", "revision-1", "2026-11-01T00:00:00Z", "reviewed-fund")).resolves.toMatchObject({ fundProfileId: "reviewed-fund" });
  });
});
describe("retained cash-flow comparison", () => {
  it("reads the comparison for the receipt with development fallback disabled", async () => {
    vi.mocked(apiGetJson).mockResolvedValue({ receiptId: "a".repeat(64), status: "Available", periods: [] });
    await getSecurityCashFlowDiff("a".repeat(64));
    expect(apiGetJson).toHaveBeenCalledWith(`/api/security-master/impact-previews/${"a".repeat(64)}/cash-flow-diff`,
      expect.objectContaining({ allowDevelopmentFallback: false, requireCompleteResponse: true }));
  });
  it("rejects a comparison for another receipt", async () => {
    vi.mocked(apiGetJson).mockResolvedValue({ receiptId: "c".repeat(64), status: "Available", periods: [] });
    await expect(getSecurityCashFlowDiff("a".repeat(64))).rejects.toThrow("does not match");
  });
});

describe("current report references", () => {
  it("binds visible report evidence to this receipt without fixture fallback", async () => {
    const controller = new AbortController();
    const id = "a".repeat(64);
    vi.mocked(apiGetJson).mockResolvedValue({ receiptId: "b".repeat(64), lines: [], unknownImpact: [] });
    await expect(getImpactReportReferences(id, controller.signal)).rejects.toThrow("Invalid report reference");
    expect(apiGetJson).toHaveBeenCalledWith(`/api/security-master/impact-previews/${id}/report-references`,
      { allowDevelopmentFallback: false, signal: controller.signal });
    vi.mocked(apiGetJson).mockResolvedValue({ receiptId: id, lines: [{ reportId: "unverified" }], unknownImpact: [] });
    await expect(getImpactReportReferences(id, controller.signal)).rejects.toThrow("Invalid report reference");
  });
});
