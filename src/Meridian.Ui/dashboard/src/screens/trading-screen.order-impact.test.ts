import { describe, expect, it } from "vitest";
import type { OrderImpact } from "@/lib/api/execution-workflows.api";
import type { OrderSubmitRequest, TradingRiskState } from "@/types";
import { accountA, accountB, integrityPortfolio } from "@/test/financial-integrity-fixtures";
import { ticketPreview } from "@/test/order-ticket";
import { buildOrderPreview, emptyOrderTicketForm } from "./trading-screen.view-model";

const sell = { symbol: "AAPL", side: "Sell", type: "Market", quantity: "10", fundAccountId: accountA } as const;
const book = { positions: integrityPortfolio().positions, positionsAvailable: true, fundAccountId: accountA };
const healthyRisk: TradingRiskState = {
  state: "Healthy", summary: "All clear.", netExposure: "$0", grossExposure: "$0",
  var95: "$0", maxDrawdown: "0%", buyingPowerUsed: "12%", activeGuardrails: []
};

function previewFor(form: OrderSubmitRequest, impact: Partial<OrderImpact>) {
  return buildOrderPreview({ ...book, form, risk: healthyRisk, serverPreview: ticketPreview(form, impact) });
}

describe("order impact evidence", () => {
  it("withholds preview figures while the draft lacks a symbol or quantity", () => {
    const preview = buildOrderPreview({ ...book, form: emptyOrderTicketForm, risk: null });
    expect(preview).toMatchObject({ available: false, notional: null, notionalLabel: "Not available", priceSource: "none", warnings: [] });
    expect(preview.summaryLine).toMatch(/symbol and quantity/i);
  });

  it("does not use a symbol match, an empty book or a legacy numeric preview to infer a flat position or money", () => {
    const form = { ...sell, type: "Limit", limitPrice: "125" } as const;
    const legacy = { ...ticketPreview(form), impact: undefined, estimatedNotional: 1250 };
    for (const rows of [{}, { positions: [] }, { positions: null }, { ...book, positionsAvailable: false }, book,
      { positions: [], positionsAvailable: true }]) {
      const preview = buildOrderPreview({ ...rows, form, fundAccountId: accountA, risk: healthyRisk, serverPreview: legacy });
      expect(preview).toMatchObject({
        available: false, existing: null, effect: null, notional: null, resultingSignedQuantity: null,
        referencePrice: null, resultingPositionLabel: "Not available"
      });
      expect(preview.ariaSummary).toMatch(/impact is unavailable/i);
      expect(preview.effectDetail).not.toMatch(/flat|short|long/i);
      expect(preview.ariaSummary).not.toMatch(/1,250|10,000/);
    }
    expect(previewFor(form, { unavailableReason: "Position unavailable" }).effect).toBeNull();
  });

  it.each([
    { fundAccountId: accountB }, { symbol: "MSFT" }, { side: "Buy" }, { orderType: "Limit" },
    { quantity: "12" }, { revision: "" }
  ] as const)("ignores evidence belonging to a different or unverified ticket %o", mismatch => {
    const preview = previewFor(sell, {
      currentQuantity: "5", projectedQuantity: "-5", estimatedNotional: "1250",
      price: "125", priceBasis: "Bid", observedAt: "2026-11-30T21:00:00Z", ...mismatch
    });
    expect(preview.effect).toBeNull();
    expect(preview.resultingSignedQuantity).toBeNull();
    expect(preview.notional).toBeNull();
    expect(preview.ariaSummary).not.toContain("1,250");
  });

  it("shows a verified flat position independently of the displayed AAPL rows", () => {
    const flat = previewFor(sell, { currentQuantity: "0.00", projectedQuantity: "-10" });
    expect(flat).toMatchObject({ available: true, effect: "open-short", resultingSignedQuantity: "-10" });
    expect(flat.effectLabel).toMatch(/opens.*short/i);
    expect(flat.priceSource).toBe("none");
    expect(flat.notionalLabel).toBe("Not available");
    expect(flat.warnings.find(warning => warning.id === "no-reference-price")).toBeDefined();
  });

  it("shows the server's limit price, currency and contract exposure for fractional units", () => {
    const form = { ...sell, type: "Limit", side: "Buy", quantity: "10.125", limitPrice: "4.25" } as const;
    const preview = previewFor(form, {
      currentQuantity: "0", projectedQuantity: "10.125", price: "4.25", priceBasis: "Limit",
      unit: "contracts", contractMultiplier: "100", currency: "EUR", estimatedNotional: "4303.125"
    });
    expect(preview.priceSource).toBe("limit");
    expect(preview.referencePrice).toBe("4.25");
    expect(preview.notional).toBe("4303.125");
    expect(preview.notionalLabel).toBe("4,303.125 EUR");
    expect(preview.effect).toBe("open-long");
    expect(preview.effectLabel).toMatch(/opens.*long/i);
    expect(preview.resultingPositionLabel).toContain("10.125");
    expect(preview.ariaSummary).toContain("4,303.125 EUR");
    expect(preview.ariaSummary).toContain("contracts");
    expect(preview.ariaSummary).not.toContain("$");
  });

  it.each([
    { contractMultiplier: undefined }, { contractMultiplier: "0" }, { unit: "" },
    { currency: null }, { observedAt: null }, { priceBasis: null }, { price: null }
  ])("withholds an estimate with missing or unsupported inputs %o", incomplete => {
    const preview = previewFor(sell, {
      currentQuantity: "10", projectedQuantity: "0", price: "125.01", priceBasis: "Bid",
      observedAt: "2026-11-30T21:00:00Z", estimatedNotional: "1250.10", ...incomplete
    });
    expect(preview.notional).toBeNull();
    expect(preview.ariaSummary).not.toContain("1,250.10");
  });

  it("keeps sub-unit changes beyond JavaScript safe precision", () => {
    const preview = previewFor({ ...sell, quantity: "0.00000001" }, {
      currentQuantity: "9007199254740993.00000002", projectedQuantity: "9007199254740993.00000001"
    });
    expect(preview.effect).toBe("reduce-long");
    expect(preview.resultingSignedQuantity).toBe("9007199254740993.00000001");
    expect(preview.resultingPositionLabel).toContain("9,007,199,254,740,993.00000001");
  });

  it("distinguishes a reduction, closure and reversal from exact signed quantities", () => {
    const reduce = previewFor({ ...sell, quantity: "25" }, {
      currentQuantity: "100", projectedQuantity: "75", price: "189", priceBasis: "Bid",
      estimatedNotional: "4725", observedAt: "2026-11-30T21:00:00Z"
    });
    expect(reduce.effect).toBe("reduce-long");
    expect(reduce.resultingPositionLabel).toMatch(/Long 75.*AAPL/i);
    expect(reduce.referencePrice).toBe("189");
    expect(reduce.notionalLabel).toBe("$4,725.00");
    const close = previewFor({ ...sell, quantity: "100" }, { currentQuantity: "100", projectedQuantity: "0" });
    expect(close.effect).toBe("close-long");
    expect(close.resultingPositionLabel).toMatch(/Flat.*AAPL/i);
    const flip = previewFor({ ...sell, quantity: "150" }, { currentQuantity: "100", projectedQuantity: "-50" });
    expect(flip.effect).toBe("flip-to-short");
    expect(flip.resultingPositionLabel).toMatch(/Short 50.*AAPL/i);
    expect(flip.warnings.find(warning => warning.id === "position-flip")?.level).toBe("danger");
  });

  it("retains the risk warning when the book becomes constrained", () => {
    const preview = buildOrderPreview({
      ...book, form: sell, serverPreview: ticketPreview(sell, { currentQuantity: "20", projectedQuantity: "10" }),
      risk: { ...healthyRisk, state: "Constrained", summary: "Drawdown breach" }
    });
    const warning = preview.warnings.find(warning => warning.id === "risk-constrained");
    expect(warning?.level).toBe("danger");
    expect(warning?.message).toMatch(/Drawdown breach/);
  });
});
