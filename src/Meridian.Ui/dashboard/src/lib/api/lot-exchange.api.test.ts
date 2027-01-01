import { afterEach, expect, it, vi } from "vitest";
import { compareLots, downloadLotStage, getLotStage, stageLotFile, tieOutLots } from "./lot-exchange.api";

const stageId = "a".repeat(32);
const source = "/api/portfolio/lot-exchange/stages/" + stageId;
const workbook = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

afterEach(() => vi.unstubAllGlobals());

it("preserves decimal tokens from a staged file on both upload and reload, leaving row counts numeric", async () => {
  const body = '{"rows":[{"rowNumber":2,"quantity":12345678.1234567890,"costPerUnit":null,"costTotal":1.000000000000000001}],' +
    '"controlTotals":{"lots":1,"currencies":[{"knownLongCost":1.000000000000000001,"knownShortCost":0.0}]}}';
  vi.stubGlobal("fetch", vi.fn(async () => new Response(body, { headers: { "Content-Type": "application/json" } })));
  for (const file of [await stageLotFile("test", new File(["synthetic"], "lots.csv")), await getLotStage(stageId)]) {
    expect(file.rows[0]).toEqual({ rowNumber: 2, quantity: "12345678.1234567890", costPerUnit: null, costTotal: "1.000000000000000001" });
    expect(file.controlTotals.lots).toBe(1);
    expect(file.controlTotals.currencies[0]).toEqual({ knownLongCost: "1.000000000000000001", knownShortCost: "0.0" });
  }
});

it("retains distinct source and destination amounts and sub-cent breaks across comparison and tie-out", async () => {
  const body = '{"lines":[{"sourceCost":700.0000000000000002,"destinationCost":700.0000000000000003,"costDifference":0.0000000000000001,' +
    '"lotQuantity":12345678.1234567890,"holdingQuantity":12345678.1234567891,"quantityDifference":-0.0000000001}]}';
  vi.stubGlobal("fetch", vi.fn(async () => new Response(body, { headers: { "Content-Type": "application/json" } })));
  const other = "b".repeat(32);
  const comparison = await compareLots({ sourceStageId: stageId, destinationStageId: other, matchBasis: "LotId", identityBasis: "SourceIdentifiers" });
  expect(comparison.lines[0]).toMatchObject({ sourceCost: "700.0000000000000002", destinationCost: "700.0000000000000003", costDifference: "0.0000000000000001" });
  const tie = await tieOutLots({ lotStageId: stageId, holdingsStageId: other, identityBasis: "SourceIdentifiers" });
  expect(tie.lines[0]).toMatchObject({ lotQuantity: "12345678.1234567890", holdingQuantity: "12345678.1234567891", quantityDifference: "-0.0000000001" });
});

it("does not trust a partial upload response as a completed stage or re-send the file", async () => {
  const request = vi.fn(async () => new Response(JSON.stringify({ stageId }), { status: 206, headers: { "Content-Type": "application/json" } }));
  vi.stubGlobal("fetch", request);
  await expect(stageLotFile("test", new File(["synthetic"], "original.csv"))).rejects.toThrow();
  expect(request).toHaveBeenCalledTimes(1);
  expect(request).toHaveBeenCalledWith(expect.any(String), expect.objectContaining({ method: "POST", redirect: "error" }));
});

it.each([
  ["csv", "lots.csv", "text/csv; charset=utf-8"],
  ["rejections", "rejections.csv", "text/csv"],
  ["xlsx", "lots.xlsx", workbook]
] as const)("accepts the complete %s artifact at the exact stage path", async (kind, path, type) => {
  const request = vi.fn(async () => new Response("fixture", { headers: { "Content-Type": type } }));
  vi.stubGlobal("fetch", request);
  const { signal } = new AbortController();
  const blob = await downloadLotStage(stageId, kind, { signal });
  expect(request).toHaveBeenCalledWith(source + "/" + path, expect.objectContaining({ signal, cache: "no-store", redirect: "error" }));
  expect(await blob.text()).toBe("fixture");
});

it.each([
  ["partial", 206, "part", "text/csv"],
  ["empty", 200, "", "text/csv"],
  ["login page", 200, "<html/>", "text/html"],
  ["wrong format", 200, "worksheet", workbook],
  ["forbidden", 403, "permission required", "text/plain"]
] as const)("refuses a %s export", async (_, status, content, type) => {
  vi.stubGlobal("fetch", vi.fn(async () => new Response(content, { status, headers: { "Content-Type": type } })));
  await expect(downloadLotStage(stageId, "csv")).rejects.toThrow();
});

it.each([["content-range", "bytes 0-5/10"], ["x-meridian-dev-fixture", "true"]])(
  "never uses %s as retained lot evidence", async (header, value) => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ stageId }),
      { headers: { [header]: value, "Content-Type": "text/csv" } })));
    await expect(getLotStage(stageId)).rejects.toThrow();
    await expect(downloadLotStage(stageId, "csv")).rejects.toThrow();
  });
