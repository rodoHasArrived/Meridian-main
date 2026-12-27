import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { assertFrozenRateRepairUnchanged, commandRateRepairBatch, createRateRepairBatch, discoverRateRepairs, getRateRepairBatch, listRateRepairBatches } from "./security-rate-repair.api";
import { createInput, discovery, repairBatchId, retainedBatch } from "@/screens/security-rate-repair.test-fixtures";

vi.mock("@/lib/api/http-client", () => ({ apiGetJson: vi.fn(), apiPostJson: vi.fn() }));
describe("authoritative rate-repair API", () => {
  beforeEach(() => vi.clearAllMocks());
  it("uses real reads with development fallback disabled", async () => {
    vi.mocked(apiGetJson).mockResolvedValueOnce(discovery()).mockResolvedValueOnce([]).mockResolvedValueOnce(retainedBatch());
    await discoverRateRepairs(); await listRateRepairBatches(); await getRateRepairBatch(repairBatchId);
    expect(apiGetJson).toHaveBeenNthCalledWith(1, "/api/security-master/rate-repairs/candidates?skip=0&pageSize=200", { allowDevelopmentFallback: false });
    expect(apiGetJson).toHaveBeenNthCalledWith(2, "/api/security-master/rate-repairs?summary=true", { allowDevelopmentFallback: false });
    expect(apiGetJson).toHaveBeenNthCalledWith(3, `/api/security-master/rate-repairs/${repairBatchId}`, { allowDevelopmentFallback: false });
  });
  it("reports incomplete picker rows instead of presenting an empty list", async () => {
    vi.mocked(apiGetJson).mockResolvedValue([retainedBatch()]);
    await expect(listRateRepairBatches()).rejects.toThrow(/summaries are incomplete/);
  });
  it("submits only the frozen declaration and exact record versions", async () => {
    vi.mocked(apiPostJson).mockResolvedValue(retainedBatch());
    const input = createInput(); await createRateRepairBatch(input);
    expect(apiPostJson).toHaveBeenCalledWith("/api/security-master/rate-repairs", input, { allowDevelopmentFallback: false });
    expect(input).not.toHaveProperty("rawValue"); expect(input).not.toHaveProperty("actor");
  });
  it("refuses a discovery response without declared completeness or exact scalar text", async () => {
    const page = discovery();
    vi.mocked(apiGetJson).mockResolvedValue({ ...page, scannedCount: undefined });
    await expect(discoverRateRepairs()).rejects.toThrow(/completeness or exact record authority/);
    page.candidates[0].rawValue = 0.5 as unknown as string;
    vi.mocked(apiGetJson).mockResolvedValue(page);
    await expect(discoverRateRepairs()).rejects.toThrow(/completeness or exact record authority/);
  });
  it.each(["scope", "unit", "roster", "request identity"])("refuses a mismatched retained %s", async field => {
    const batch = retainedBatch();
    if (field === "scope") batch.scope.periodId = "2026-10";
    if (field === "unit") batch.unit = "Fraction";
    if (field === "roster") batch.items[0].baseVersion = 8;
    if (field === "request identity") batch.batchId = "other-batch";
    vi.mocked(apiPostJson).mockResolvedValue(batch);
    await expect(createRateRepairBatch(createInput())).rejects.toThrow(/does not match the reviewed/);
  });
  it("refuses scalar rescaling in a later command response", () => {
    const before = retainedBatch(); const after = retainedBatch({ version: 2 });
    after.items[0].rawValue = "0.005000000000";
    expect(() => assertFrozenRateRepairUnchanged(before, after)).toThrow(/changed the frozen source scalar/);
  });
  it("refuses numeric source scalars and duplicate retained records", async () => {
    const batch = retainedBatch();
    batch.items[0].rawValue = 0.5 as unknown as string;
    vi.mocked(apiGetJson).mockResolvedValue(batch);
    await expect(getRateRepairBatch(repairBatchId)).rejects.toThrow(/inconsistent retained authority/);
    batch.items[0].rawValue = "0.5"; batch.items.push({ ...batch.items[0] });
    await expect(getRateRepairBatch(repairBatchId)).rejects.toThrow(/inconsistent retained authority/);
  });
  it("fences each explicit command by retained version and rejects another batch's response", async () => {
    vi.mocked(apiPostJson).mockResolvedValue(retainedBatch());
    await commandRateRepairBatch(repairBatchId, "publish", { expectedVersion: 4 });
    expect(apiPostJson).toHaveBeenCalledWith(`/api/security-master/rate-repairs/${repairBatchId}/publish`, { expectedVersion: 4 }, { allowDevelopmentFallback: false });
    vi.mocked(apiPostJson).mockResolvedValue(retainedBatch({ batchId: "different-batch" }));
    await expect(commandRateRepairBatch(repairBatchId, "stage", { expectedVersion: 1 })).rejects.toThrow(/inconsistent retained authority/);
  });
  it("matches a reordered 500-record command by identity with bounded row reads", () => {
    const before = retainedBatch();
    before.items = Array.from({ length: 500 }, (_, i) => ({
      ...before.items[0], securityId: "abcdef01-abcd-4000-8000-" + i.toString(16).padStart(12, "0"),
      baseVersion: i + 1, rawValue: i ? i + ".000000000000000001" : null
    }));
    let reads = 0;
    const after = retainedBatch({ version: 2, items: before.items.map(item => ({
      ...item, get securityId() { reads++; return item.securityId.toUpperCase(); }
    })).reverse() });
    expect(assertFrozenRateRepairUnchanged(before, after)).toBe(after);
    expect(reads).toBeLessThanOrEqual(3 * before.items.length);

    after.items[499].rawValue = "0";
    expect(() => assertFrozenRateRepairUnchanged(before, after)).toThrow(/frozen source scalar/);
    after.items[499].rawValue = null;
    after.items[0].baseVersion--;
    expect(() => assertFrozenRateRepairUnchanged(before, after)).toThrow(/record versions/);
    after.items[0].baseVersion++;
    after.items[0] = { ...after.items[0], securityId: "unreviewed" };
    expect(() => assertFrozenRateRepairUnchanged(before, after)).toThrow(/record versions/);
  });
});
