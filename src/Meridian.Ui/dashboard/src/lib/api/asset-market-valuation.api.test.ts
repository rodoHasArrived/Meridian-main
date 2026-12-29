// @vitest-environment node
import { afterEach, describe, expect, it, vi } from "vitest";
import { getAssetMarketValuation, getRetainedAssetMarketValuation, listRetainedAssetMarketValuations, retainAssetMarketValuation } from "./asset-market-valuation.api";
import { bondValuationFixture, bondValuationQuery, retainedBondValuationFixture, marketValuationFixture, marketValuationQuery } from "@/test/asset-market-valuation-fixture";
afterEach(() => vi.unstubAllGlobals());
const respond = (changes = {}) =>
  vi.stubGlobal(
    "fetch",
    vi.fn().mockResolvedValue(new Response(JSON.stringify({ ...marketValuationFixture, ...changes }), { status: 200 }))
  );
describe("market valuation read adapter", () => {
  it("sends only retained identities and preserves exact server decimal text", async () => {
    respond({ marketValue: "12345678901234567890.12345678", unrealizedPnl: "0.0000000000000000000000000001" });
    const controller = new AbortController();
    const result = await getAssetMarketValuation("sec-aapl", marketValuationQuery, "USD", {
      signal: controller.signal
    });
    expect(result.marketValue).toBe("12345678901234567890.12345678");
    const [url, options] = vi.mocked(fetch).mock.calls[0]!;
    const query = new URL(String(url), "https://test.invalid").searchParams;
    expect(query.get("economicStateId")).toBe("state-1");
    expect(query.get("economicStateVersion")).toBe("2");
    expect(query.get("accountId")).toBe("account-1");
    expect(query.has("price")).toBe(false);
    expect(query.has("quantity")).toBe(false);
    expect(options?.signal).toBe(controller.signal);
  });
  it.each([
    "securityId",
    "positionId",
    "ledgerBookId",
    "accountId",
    "economicStateId",
    "valuationDate",
    "economicStateVersion"
  ])("rejects a foreign %s", async (field) => {
    respond({ [field]: field === "economicStateVersion" ? 99 : "foreign" });
    await expect(getAssetMarketValuation("sec-aapl", marketValuationQuery, "USD")).rejects.toThrow("does not match");
  });
  it.each([
    { marketValue: 1406 },
    { unrealizedPnl: "1e-28" },
    { currency: "EUR" },
    { isStaleFallback: true },
    { status: "Blocked" }
  ])("withholds incompatible or precision-losing values %j", async (changes) => {
    respond(changes);
    await expect(getAssetMarketValuation("sec-aapl", marketValuationQuery, "USD")).rejects.toThrow();
  });
  it("retains a partial market value and explicit P/L blocker", async () => {
    respond({
      status: "Partial",
      unrealizedPnl: null,
      blockers: [
        { metric: "UnrealizedPnl", code: "CarryingBasisUnknown", reason: "Accrued-interest basis is not supplied." }
      ]
    });
    expect((await getAssetMarketValuation("sec-aapl", marketValuationQuery, "USD")).marketValue).toBe("1406.00");
  });
  it("propagates service failures and rejects incomplete input before a request", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response("{}", { status: 503 })));
    await expect(getAssetMarketValuation("sec-aapl", marketValuationQuery, "USD")).rejects.toMatchObject({
      status: 503
    });
    await expect(
      getAssetMarketValuation("sec-aapl", { ...marketValuationQuery, accountId: "" }, "USD")
    ).rejects.toThrow("required");
    expect(fetch).toHaveBeenCalledTimes(1);
  });
  it.each([{ selectedSource: {} }, { observedAsOf: "not a timestamp" }, { isStaleFallback: "false" }, { inputs: [] }])("withholds malformed source metadata %j", async (changes) => {
    respond(changes);
    await expect(getAssetMarketValuation("sec-aapl", marketValuationQuery, "USD")).rejects.toThrow();
  });

});

describe("bond valuation explanation and retained evidence", () => {
  it("sends explicit settlement and preserves all independently worked acceptance amounts", async () => {
    respond(bondValuationFixture);
    const result = await getAssetMarketValuation("sec-aapl", { ...bondValuationQuery, selectionReceiptId: "receipt-1" }, "USD");
    expect(result.bondExplanation).toMatchObject({ cleanMarketValue: "980000.00", settlementAccruedInterest: "15000.00", dirtyMarketValue: "995000.00",
      principalCarryingAmount: "970000.00", accruedInterestCarryingAmount: "15000.00", comparableCarryingValue: "985000.00", marketOverBookDifference: "10000.00" });
    expect(result.bondExplanation?.observationRevision).toBeNull();
    const query = new URL(String(vi.mocked(fetch).mock.calls[0]![0]), "https://test.invalid").searchParams;
    expect(query.get("settlementDate")).toBe("2026-04-01");
    expect(query.get("selectionReceiptId")).toBe("receipt-1");
  });

  it.each([
    { cleanMarketValue: 980000 }, { settlementDate: "2026-04-02" }, { marketOverBookDifference: "25000.00" },
    { accountingContributions: [{ ...bondValuationFixture.bondExplanation!.accountingContributions[0], debit: 970000 }] }
  ])("refuses precision-losing or incompatible explanation fields %j", async changes => {
    respond({ ...bondValuationFixture, bondExplanation: { ...bondValuationFixture.bondExplanation, ...changes } });
    await expect(getAssetMarketValuation("sec-aapl", bondValuationQuery, "USD")).rejects.toThrow();
  });

  it("retains the server calculation identity and receipt without sending amounts", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(JSON.stringify(retainedBondValuationFixture), { status: 200 })));
    const query = { ...bondValuationQuery, selectionReceiptId: "receipt-1" };
    const result = await retainAssetMarketValuation("sec-aapl", query, "a".repeat(64));
    expect(result.result.bondExplanation?.marketOverBookDifference).toBe("10000.00");
    const [url, request] = vi.mocked(fetch).mock.calls[0]!;
    expect(url).toContain("/market-valuation/retained");
    const body = JSON.parse(String(request!.body));
    expect(body).toEqual({ valuation: { securityId: "sec-aapl", ...query }, expectedCalculationId: "a".repeat(64) });
    expect(body.valuation).not.toHaveProperty("price");
    expect(body.valuation).not.toHaveProperty("carryingAmount");
  });

  it("reopens historical scope without reselecting the current economic state or price", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(JSON.stringify(retainedBondValuationFixture), { status: 200 })));
    const currentScope = { ...bondValuationQuery, economicStateId: "later-state" };
    const result = await getRetainedAssetMarketValuation("sec-aapl", currentScope, "a".repeat(64));
    expect(result.result.economicStateId).toBe("state-1");
    expect(result.result.price).toBe("98.00");
    expect(result.result.unrealizedPnl).toBe("10000.00");
    const url = new URL(String(vi.mocked(fetch).mock.calls[0]![0]), "https://test.invalid");
    expect(url.searchParams.get("accountId")).toBe(bondValuationQuery.accountId);
    expect(url.searchParams.has("economicStateId")).toBe(false);
  });

  it.each(["ledgerBookId", "accountId", "positionId", "securityId"])("rejects a retained result from another %s", async field => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(JSON.stringify({ ...retainedBondValuationFixture,
      result: { ...bondValuationFixture, [field]: "foreign" } }), { status: 200 })));
    await expect(getRetainedAssetMarketValuation("sec-aapl", bondValuationQuery, "a".repeat(64))).rejects.toThrow("does not match");
  });

  it("refuses a mismatched retained identity and unavailable history rather than returning an empty list", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(JSON.stringify({ ...retainedBondValuationFixture, calculationId: "f".repeat(64) }), { status: 200 })));
    await expect(getRetainedAssetMarketValuation("sec-aapl", bondValuationQuery, "a".repeat(64))).rejects.toThrow();
    vi.mocked(fetch).mockResolvedValue(new Response("{}", { status: 503 }));
    await expect(listRetainedAssetMarketValuations("sec-aapl", bondValuationQuery)).rejects.toMatchObject({ status: 503 });
  });
});
